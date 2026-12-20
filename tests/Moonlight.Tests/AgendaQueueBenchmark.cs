using System.Diagnostics;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

using Moonlight.Api.Domain;

using Npgsql;
using Moonlight.Api.Features.Flags;

using Xunit.Abstractions;

namespace Moonlight.Tests;

// Local read of the two dashboard reads that were slow on the free plan (Ahmed, Dec 20, 2026): the agenda list and the
// live queue. Not part of CI: it only runs when AGENDA_BENCH=1, and it is tagged Slow so the default filter skips it.
[Trait("Category", "Benchmark")]
[Trait("Category", "Slow")]
public sealed class AgendaQueueBenchmark(PostgresFixture db, ITestOutputHelper output) : AppointmentTestBase(db)
{
    // 25 concurrent callers plus the seeding connection.
    protected override int? MaxPoolSize => 60;

    private readonly List<string> _commands = [];

    private readonly object _gate = new();

    protected override Action<IServiceCollection>? ConfigureServices => services =>
        services.AddSingleton<ILoggerProvider>(new CapturingProvider(this));

    private void Capture(string message)
    {
        lock (_gate)
        {
            _commands.Add(message);
        }
    }

    private sealed class CapturingProvider(AgendaQueueBenchmark owner) : ILoggerProvider
    {
        public ILogger CreateLogger(string categoryName) => new CapturingLogger(owner, categoryName);

        public void Dispose()
        {
        }
    }

    private sealed class CapturingLogger(AgendaQueueBenchmark owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state)
            where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            if (category.StartsWith("Microsoft.EntityFrameworkCore.Database.Command", StringComparison.Ordinal)
                && eventId.Name == "Microsoft.EntityFrameworkCore.Database.Command.CommandExecuted")
            {
                owner.Capture(formatter(state, exception));
            }
        }
    }

    [Fact]
    public async Task Read_the_agenda_and_the_queue()
    {
        if (Environment.GetEnvironmentVariable("AGENDA_BENCH") != "1")
        {
            output.WriteLine("Skipped: set AGENDA_BENCH=1 to run the benchmark.");
            return;
        }

        var label = Environment.GetEnvironmentVariable("BENCH_LABEL") ?? "run";
        var weeks = int.TryParse(Environment.GetEnvironmentVariable("BENCH_WEEKS"), out var w) ? w : 15;
        var doctors = int.TryParse(Environment.GetEnvironmentVariable("BENCH_DOCTORS"), out var d) ? d : 4;
        var perDay = int.TryParse(Environment.GetEnvironmentVariable("BENCH_SLOTS_PER_DAY"), out var s) ? s : 6;
        var concurrency = int.TryParse(Environment.GetEnvironmentVariable("BENCH_CONCURRENCY"), out var c) ? c : 25;
        var requestsPerWorker = int.TryParse(Environment.GetEnvironmentVariable("BENCH_REQUESTS_PER_WORKER"), out var r) ? r : 8;

        await SeedAsync(weeks, doctors, perDay);

        var today = ClinicTime.LocalDate(Now, Cairo);
        var weekFrom = today.AddDays(-3);
        var weekTo = today.AddDays(3);
        var dayFrom = today;

        var sizes = await World.WithDbAsync(async x => new
        {
            Slots = await x.Slots.CountAsync(),
            Appointments = await x.Appointments.CountAsync(),
            Payments = await x.Payments.CountAsync(),
            Patients = await x.Users.CountAsync(u => u.Role == UserRole.Patient),
        });
        output.WriteLine($"seed: slots {sizes.Slots}, appointments {sizes.Appointments}, payments {sizes.Payments}, patients {sizes.Patients}");

        // Warm the pool and the plan cache so the first measured request is not the first one ever.
        for (var i = 0; i < 5; i++)
        {
            await Staff.GetAsync(List(weekFrom, weekTo));
            await Staff.GetAsync("/api/v1/dashboard/appointments/queue");
        }

        var week = await MeasureAsync("agenda week (7 days, pageSize 100)", List(weekFrom, weekTo), concurrency, requestsPerWorker);
        var day = await MeasureAsync("agenda day (1 day, pageSize 100)", List(dayFrom, dayFrom), concurrency, requestsPerWorker);
        var queue = await MeasureAsync("queue (today)", "/api/v1/dashboard/appointments/queue", concurrency, requestsPerWorker);

        output.WriteLine("");
        output.WriteLine($"concurrency {concurrency}, {requestsPerWorker} requests per worker");
        output.WriteLine($"| read | requests | req/s | p50 ms | p95 ms | p99 ms | max ms | errors |");
        output.WriteLine($"| --- | --- | --- | --- | --- | --- | --- | --- |");
        foreach (var m in new[] { week, day, queue })
        {
            output.WriteLine($"| {m.Name} | {m.Count} | {m.PerSecond:F1} | {m.P50:F0} | {m.P95:F0} | {m.P99:F0} | {m.Max:F0} | {m.Errors} |");
        }

        await ExplainAsync("agenda day: count", today, today);
        await ExplainAsync("agenda day: page", today, today);
        await ExplainAsync("agenda week: count", weekFrom, weekTo);
        await ExplainAsync("agenda week: page", weekFrom, weekTo);

        var sqlPath = $"/tmp/bench-sql-{label}.txt";
        await File.WriteAllLinesAsync(sqlPath, _commands);
        output.WriteLine($"sql statements captured: {_commands.Count} -> {sqlPath}");

        Assert.Equal(0, week.Errors + day.Errors + queue.Errors);
    }

    // The plan of the two statements the agenda runs, on the seeded data, with the values this run used.
    private async Task ExplainAsync(string label, DateOnly from, DateOnly to)
    {
        var (start, end) = ClinicTime.DayRangeUtc(from, to, Cairo);
        var countSql = $"""
            EXPLAIN (ANALYZE, BUFFERS)
            SELECT count(*)::int
            FROM appointments AS a
            INNER JOIN slots AS s ON a.slot_id = s.id
            WHERE s.clinic_id = '{Clinic.Id}'
              AND s.starts_at >= '{start:yyyy-MM-dd HH:mm:ss}'
              AND s.starts_at < '{end:yyyy-MM-dd HH:mm:ss}'
            """;
        var pageSql = $"""
            EXPLAIN (ANALYZE, BUFFERS)
            SELECT a.id, a.status, a.slot_id, s.starts_at, s.ends_at, c.timezone, s.doctor_id,
                   d.name_ar, a.patient_user_id, u.full_name, u.phone, u.is_active, a.service_id,
                   sv.name_ar, sv.duration_minutes, sv.price_egp, a.patient_note, a.cancelled_by,
                   a.cancel_reason, a.mode, a.price_egp, a.discount_egp, d.consultation_fee_egp,
                   a.family_member_id, f.full_name, f.relation, a.insurance_provider_id,
                   i.name_ar, a.insurance_member_number, a.insurance_status, a.insurance_note,
                   r.rating, r.comment, a.checked_in_at, a.started_at, a.no_show_reason, a.no_show_note
            FROM appointments AS a
            INNER JOIN slots AS s ON a.slot_id = s.id
            INNER JOIN doctors AS d ON s.doctor_id = d.id
            INNER JOIN clinics AS c ON d.clinic_id = c.id
            INNER JOIN users AS u ON a.patient_user_id = u.id
            LEFT JOIN services AS sv ON a.service_id = sv.id
            LEFT JOIN family_members AS f ON a.family_member_id = f.id
            LEFT JOIN insurance_providers AS i ON a.insurance_provider_id = i.id
            LEFT JOIN reviews AS r ON r.appointment_id = a.id
            WHERE s.clinic_id = '{Clinic.Id}'
              AND s.starts_at >= '{start:yyyy-MM-dd HH:mm:ss}'
              AND s.starts_at < '{end:yyyy-MM-dd HH:mm:ss}'
            ORDER BY s.starts_at, a.id
            LIMIT 100
            """;
        foreach (var (name, sql) in new[] { ("count", countSql), ("page", pageSql) })
        {
            await using var connection = new NpgsqlConnection(ConnectionString);
            await connection.OpenAsync();
            await using var command = new NpgsqlCommand(sql, connection);
            await using var reader = await command.ExecuteReaderAsync();
            output.WriteLine($"--- {label} ({name}) ---");
            while (await reader.ReadAsync())
            {
                output.WriteLine(reader.GetString(0));
            }
        }
    }

    private static string List(DateOnly from, DateOnly to) =>
        $"/api/v1/dashboard/appointments?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}&pageSize=100";

    private async Task<(string Name, int Count, double PerSecond, double P50, double P95, double P99, double Max, int Errors)> MeasureAsync(
        string name, string url, int concurrency, int requestsPerWorker)
    {
        var latencies = new List<double>(concurrency * requestsPerWorker);
        var errors = 0;
        var gate = new object();
        var started = Stopwatch.StartNew();
        var workers = Enumerable.Range(0, concurrency).Select(async _ =>
        {
            for (var i = 0; i < requestsPerWorker; i++)
            {
                var one = Stopwatch.StartNew();
                var response = await Staff.GetAsync(url);
                one.Stop();
                lock (gate)
                {
                    latencies.Add(one.Elapsed.TotalMilliseconds);
                    if (response.StatusCode != 200)
                    {
                        errors++;
                    }
                }
            }
        });
        await Task.WhenAll(workers);
        started.Stop();

        latencies.Sort();
        double At(double q) => latencies.Count == 0 ? 0 : latencies[Math.Min(latencies.Count - 1, (int)Math.Ceiling(q * latencies.Count) - 1)];
        var result = (name, latencies.Count, latencies.Count / started.Elapsed.TotalSeconds, At(0.50), At(0.95), At(0.99), latencies.Count == 0 ? 0 : latencies[^1], errors);
        output.WriteLine($"{name}: n={result.Item2} p50={result.Item4:F0}ms p95={result.Item5:F0}ms p99={result.Item6:F0}ms max={result.Item7:F0}ms errors={errors}");
        return result;
    }

    // Same shape as the test stack: one clinic, a few doctors, a day of six slots each, a year of visits behind and a
    // fortnight ahead, and a payment on a third of them.
    private async Task SeedAsync(int weeks, int doctorCount, int slotsPerDay)
    {
        var today = ClinicTime.LocalDate(Now, Cairo);
        var patients = new List<User>();
        for (var i = 0; i < 400; i++)
        {
            patients.Add(new User
            {
                Phone = "+2011" + (10_000_000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture),
                FullName = $"مريض {i}",
                Role = UserRole.Patient,
                CreatedAt = Now,
            });
        }

        var moreDoctors = new List<Doctor>();
        for (var i = 1; i < doctorCount; i++)
        {
            var user = new User { Phone = "+2012" + (20_000_000 + i).ToString(System.Globalization.CultureInfo.InvariantCulture), FullName = $"Dr Seed {i}", Role = UserRole.Doctor, CreatedAt = Now };
            var seeded = new Doctor
            {
                UserId = user.Id,
                ClinicId = Clinic.Id,
                SpecialtyId = Moonlight.Api.Infrastructure.ReferenceData.GeneralDentistryId,
                Slug = $"dr-seed-{i}-{Guid.NewGuid().ToString("N")[..6]}",
                NameAr = $"دكتور {i}",
                NameEn = $"Dr Seed {i}",
                IsPublished = true,
                CreatedAt = Now,
            };
            moreDoctors.Add(seeded);
            await World.WithDbAsync(async x =>
            {
                x.Users.Add(user);
                x.Doctors.Add(seeded);
                x.Memberships.Add(new Membership { UserId = user.Id, ClinicId = Clinic.Id, Role = UserRole.Doctor, CreatedAt = Now });
                await x.SaveChangesAsync();
                return 0;
            });
        }

        var allDoctors = new List<Doctor> { Doctor };
        allDoctors.AddRange(moreDoctors);

        var slots = new List<Slot>();
        var appointments = new List<Appointment>();
        var payments = new List<Payment>();
        var random = new Random(20261220);
        var firstDay = today.AddDays(-weeks * 7);
        var lastDay = today.AddDays(14);

        foreach (var doctor in allDoctors)
        {
            for (var date = firstDay; date <= lastDay; date = date.AddDays(1))
            {
                // Friday is the clinic's closed day.
                if (date.DayOfWeek == DayOfWeek.Friday)
                {
                    continue;
                }

                for (var slotIndex = 0; slotIndex < slotsPerDay; slotIndex++)
                {
                    ClinicTime.TryLocalToUtc(date.ToDateTime(new TimeOnly(9 + slotIndex, 0)), Cairo, out var start);
                    var slot = new Slot
                    {
                        DoctorId = doctor.Id,
                        ClinicId = Clinic.Id,
                        StartsAt = start,
                        EndsAt = start.AddMinutes(30),
                        Status = SlotStatus.Reserved,
                        CreatedAt = Now,
                    };
                    slots.Add(slot);

                    var patient = patients[random.Next(patients.Count)];
                    var past = date < today;
                    var status = past
                        ? (random.Next(10) == 0 ? AppointmentStatus.NoShow : AppointmentStatus.Completed)
                        : AppointmentStatus.Confirmed;
                    if (random.Next(20) == 0)
                    {
                        status = AppointmentStatus.Cancelled;
                    }

                    var appointment = new Appointment
                    {
                        ClinicId = Clinic.Id,
                        SlotId = slot.Id,
                        PatientUserId = patient.Id,
                        ServiceId = Service.Id,
                        Status = status,
                        CreatedByUserId = patient.Id,
                        PriceEgp = 300m,
                        CreatedAt = Now.AddDays(-20),
                        UpdatedAt = Now,
                    };
                    appointments.Add(appointment);

                    if (status != AppointmentStatus.Cancelled && random.Next(3) == 0)
                    {
                        payments.Add(new Payment
                        {
                            ClinicId = Clinic.Id,
                            AppointmentId = appointment.Id,
                            PatientUserId = patient.Id,
                            AmountEgp = 300m,
                            Status = PaymentStatus.Paid,
                            Method = PaymentMethod.Cash,
                            Kind = PaymentKind.Full,
                            Provider = "seed",
                            CreatedAt = Now.AddDays(-1),
                            PaidAt = start,
                        });
                    }
                }
            }
        }

        for (var i = 0; i < patients.Count; i += 200)
        {
            await World.WithDbAsync(async x =>
            {
                x.Users.AddRange(patients.Skip(i).Take(200));
                await x.SaveChangesAsync();
                return 0;
            });
        }

        for (var i = 0; i < slots.Count; i += 500)
        {
            await World.WithDbAsync(async x =>
            {
                x.Slots.AddRange(slots.Skip(i).Take(500));
                x.Appointments.AddRange(appointments.Skip(i).Take(500));
                await x.SaveChangesAsync();
                return 0;
            });
        }

        for (var i = 0; i < payments.Count; i += 500)
        {
            await World.WithDbAsync(async x =>
            {
                x.Payments.AddRange(payments.Skip(i).Take(500));
                await x.SaveChangesAsync();
                return 0;
            });
        }

        // The live queue is a clinic switch, and the benchmark measures the read behind it, so the seeded clinic has it on.
        await World.WithDbAsync(async x =>
        {
            x.ClinicFeatureOverrides.Add(new ClinicFeatureOverride { ClinicId = Clinic.Id, Key = FeatureKeys.LiveQueue, Enabled = true, UpdatedAt = Now });
            await x.SaveChangesAsync();
            return 0;
        });
        await Factory.Services.GetRequiredService<ClinicFeatureOverrides>().RefreshAsync();

        // The planner reads fresh statistics, as it would on a database that has been running.
        await World.WithDbAsync(async x =>
        {
            await x.Database.ExecuteSqlRawAsync("ANALYZE");
            return 0;
        });
    }
}
