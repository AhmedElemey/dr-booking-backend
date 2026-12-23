using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Patient against patient. Patient A calls every patient route that takes one of patient B's ids (appointment, payment,
// review, record, family member, waiting-list entry). Each body is valid, so 404 is the only acceptable answer, and
// nothing of B's may move or show in A's lists.
public class PatientIsolationTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    private MoonlightApiFactory _factory = null!;
    private TestWorld _world = null!;
    private Clinic _clinic = null!;
    private Doctor _doctor = null!;
    private Slot _slotB = null!;
    private Slot _spareSlot = null!;
    private Session _patientA = null!;
    private Session _patientB = null!;
    private Guid _appointmentB;
    private Guid _paymentB;
    private Guid _recordB;
    private Guid _memberB;
    private Guid _waitingB;
    private Guid _reviewB;
    private Guid _deviceTokenB;

    public async Task InitializeAsync()
    {
        _factory = new MoonlightApiFactory(db.ConnectionString, settings: new Dictionary<string, string?> { ["Payments:ReturnUrlHosts:0"] = "shop.example.test" });
        _world = new TestWorld(_factory);
        var features = _factory.Services.GetRequiredService<FeatureService>();
        var all = features.Current.Features.ToDictionary(f => f.Key, _ => true);
        features.Apply(all, FeatureSources.Console, DateTime.UtcNow);

        _clinic = await _world.NewClinicAsync("Shared");
        _doctor = await _world.NewDoctorAsync(_clinic, "Doc");
        _slotB = await _world.NewSlotAsync(_doctor, TimeSpan.FromHours(5));
        _spareSlot = await _world.NewSlotAsync(_doctor, TimeSpan.FromHours(7));
        _patientA = await _world.NewPatientAsync();
        _patientB = await _world.NewPatientAsync();
        _appointmentB = await _world.BookAsync(_patientB, _slotB);
        var ownerB = _patientB.User!.Id;
        await _world.WithDbAsync(async d =>
        {
            var now = _factory.Clock.UtcNow;
            var member = new FamilyMember { OwnerUserId = ownerB, FullName = "Member B", Relation = FamilyRelation.Child, CreatedAt = now };
            var payment = new Payment
            {
                ClinicId = _clinic.Id,
                AppointmentId = _appointmentB,
                AmountEgp = 300m,
                Status = PaymentStatus.Paid,
                Method = PaymentMethod.Cash,
                Provider = "cash",
                CreatedAt = now,
                PaidAt = now,
            };
            var record = new PatientRecordEntry
            {
                PatientUserId = ownerB,
                ClinicId = _clinic.Id,
                AuthorUserId = _doctor.UserId,
                Kind = RecordKind.Note,
                Title = "Record B",
                CreatedAt = now,
                UpdatedAt = now,
            };
            var review = new Review { ClinicId = _clinic.Id, AppointmentId = _appointmentB, DoctorId = _doctor.Id, PatientUserId = ownerB, Rating = 5, Comment = "great", CreatedAt = now };
            var waiting = new WaitingListEntry { ClinicId = _clinic.Id, PatientUserId = ownerB, DoctorId = _doctor.Id, Date = DateOnly.FromDateTime(now).AddDays(3), CreatedAt = now };
            d.FamilyMembers.Add(member);
            d.Payments.Add(payment);
            d.PatientRecordEntries.Add(record);
            d.Reviews.Add(review);
            var device = new DeviceToken { UserId = ownerB, FcmToken = "fake-device-token-" + Guid.NewGuid().ToString("N"), Platform = DevicePlatform.Android, CreatedAt = now };
            d.WaitingListEntries.Add(waiting);
            d.DeviceTokens.Add(device);
            await d.SaveChangesAsync();
            _deviceTokenB = device.Id;
            _memberB = member.Id;
            _paymentB = payment.Id;
            _recordB = record.Id;
            _reviewB = review.Id;
            _waitingB = waiting.Id;
            return 0;
        });
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private string[] BIds() => new[] { _appointmentB, _paymentB, _recordB, _memberB, _waitingB, _reviewB }.Select(x => x.ToString()).ToArray();

    private Dictionary<string, Func<Task<Resp>>> Cases()
    {
        var appt = $"/api/v1/appointments/{_appointmentB}";
        return new Dictionary<string, Func<Task<Resp>>>
        {
            ["GET /api/v1/appointments/{id}"] = () => _patientA.GetAsync(appt),
            ["POST /api/v1/appointments/{id}/cancel"] = () => _patientA.PostAsync($"{appt}/cancel"),
            ["POST /api/v1/appointments/{id}/reschedule"] = () => _patientA.PostAsync($"{appt}/reschedule", new { slotId = _spareSlot.Id }),
            ["GET /api/v1/appointments/{id}/video"] = () => _patientA.GetAsync($"{appt}/video"),
            ["POST /api/v1/appointments/{id}/review"] = () => _patientA.PostAsync($"{appt}/review", new { rating = 4, comment = "x" }),
            ["POST /api/v1/appointments/{id}/pay"] = () => _patientA.PostAsync($"{appt}/pay", new { returnUrl = "https://shop.example.test/ar/appointments/1" }),
            ["GET /api/v1/payments/{id}"] = () => _patientA.GetAsync($"/api/v1/payments/{_paymentB}"),
            ["GET /api/v1/me/records/{id}/attachment"] = () => _patientA.GetAsync($"/api/v1/me/records/{_recordB}/attachment"),
            ["GET /api/v1/me/records?familyMemberId"] = () => _patientA.GetAsync($"/api/v1/me/records?familyMemberId={_memberB}"),
            ["PUT /api/v1/me/family/{id}"] = () => _patientA.PutAsync($"/api/v1/me/family/{_memberB}", new { fullName = "Hijacked", relation = "Child" }),
            ["DELETE /api/v1/me/family/{id}"] = () => _patientA.DeleteAsync($"/api/v1/me/family/{_memberB}"),
            ["POST /api/v1/appointments (family member of B)"] = () => _patientA.PostAsync("/api/v1/appointments", new { slotId = _spareSlot.Id, familyMemberId = _memberB }),
            ["POST /api/v1/waiting-list (family member of B)"] = () => _patientA.PostAsync("/api/v1/waiting-list", new { doctorId = _doctor.Id, date = DateOnly.FromDateTime(_factory.Clock.UtcNow).AddDays(4).ToString("yyyy-MM-dd"), familyMemberId = _memberB }),
            // A favourite names a doctor, not a patient's row, so there is nothing of B's to reach: an id nobody has
            // is 404, and the snapshot below proves no row of B's changed either way.
            ["POST /api/v1/me/favorites/{doctorId}"] = () => _patientA.PostAsync($"/api/v1/me/favorites/{Guid.NewGuid()}"),
            ["DELETE /api/v1/me/favorites/{doctorId}"] = () => _patientA.DeleteAsync($"/api/v1/me/favorites/{Guid.NewGuid()}"),
            ["DELETE /api/v1/me/device-tokens/{id}"] = () => _patientA.DeleteAsync($"/api/v1/me/device-tokens/{_deviceTokenB}"),
            ["DELETE /api/v1/waiting-list/{id}"] = () => _patientA.DeleteAsync($"/api/v1/waiting-list/{_waitingB}"),
            // A report names a clinic, never a patient: the id in the address is the clinic's, and one that is not on the
            // platform is not found, so nothing of anyone else's can be reported through it.
            ["POST /api/v1/clinics/{idOrSlug}/reports"] = () => _patientA.PostAsync($"/api/v1/clinics/{Guid.NewGuid()}/reports", new { reason = "LongWait" }),
        };
    }

    private Task<string> SnapshotAsync() => _world.WithDbAsync(async d =>
    {
        var ownerB = _patientB.User!.Id;
        var parts = new List<string>
        {
            (await d.Appointments.AsNoTracking().FirstAsync(x => x.Id == _appointmentB)).Status.ToString(),
            (await d.Slots.AsNoTracking().FirstAsync(x => x.Id == _slotB.Id)).Status.ToString(),
            (await d.Slots.AsNoTracking().FirstAsync(x => x.Id == _spareSlot.Id)).Status.ToString(),
            (await d.Payments.AsNoTracking().FirstAsync(x => x.Id == _paymentB)).Status.ToString(),
            (await d.FamilyMembers.AsNoTracking().FirstAsync(x => x.Id == _memberB)).FullName,
            (await d.FamilyMembers.AsNoTracking().FirstAsync(x => x.Id == _memberB)).DeletedAt?.ToString("O") ?? "-",
            (await d.WaitingListEntries.AsNoTracking().FirstAsync(x => x.Id == _waitingB)).Status.ToString(),
            (await d.Reviews.CountAsync(x => x.AppointmentId == _appointmentB)).ToString(),
            (await d.Appointments.CountAsync(x => x.PatientUserId == ownerB)).ToString(),
            (await d.Appointments.CountAsync(x => x.PatientUserId == _patientA.User!.Id)).ToString(),
            (await d.WaitingListEntries.CountAsync()).ToString(),
            (await d.DeviceTokens.CountAsync(x => x.Id == _deviceTokenB)).ToString(),
            (await d.PatientRecordEntries.CountAsync(x => x.PatientUserId == ownerB)).ToString(),
        };
        return string.Join("|", parts);
    });

    [Fact]
    public async Task Patient_A_never_reaches_patient_B_through_a_patient_route()
    {
        var before = await SnapshotAsync();
        var failures = new List<string>();
        foreach (var (key, call) in Cases())
        {
            var response = await call();
            if (key.Contains("/pay", StringComparison.Ordinal) || key.Contains("/payments/", StringComparison.Ordinal))
            {
                // These two are closed for everyone while online payment is off platform-wide, so they are not an isolation
                // case: the route must answer FEATURE_DISABLED and never reach B's row.
                Assert.Equal(403, response.StatusCode);
                Assert.Equal("FEATURE_DISABLED", response.Code);
                continue;
            }
            // A family member that is not the caller's is "does not exist" for them (400 on the familyMemberId field), the same as an unknown id.
            var accepted = key.Contains("family member of B", StringComparison.Ordinal) ? response.StatusCode == 400 && response.Code == "VALIDATION_FAILED" : response.StatusCode == 404;
            if (!accepted)
            {
                failures.Add($"{key} -> {(int)response.StatusCode} {response.Code}");
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.Equal(before, await SnapshotAsync());
    }

    [Fact]
    public async Task Patient_A_lists_never_show_a_row_of_patient_B()
    {
        var lists = new[]
        {
            "/api/v1/appointments",
            "/api/v1/me/records",
            "/api/v1/me/family",
            "/api/v1/waiting-list",
            "/api/v1/me",
        };
        foreach (var url in lists)
        {
            var response = await _patientA.GetAsync(url);
            Assert.Equal(200, response.StatusCode);
            var body = response.Body.ToString();
            foreach (var id in BIds())
            {
                Assert.DoesNotContain(id, body, StringComparison.OrdinalIgnoreCase);
            }
        }
    }

    // A new patient route that takes an id fails here until it has a case above.
    [Fact]
    public void Every_patient_route_with_an_id_has_a_case()
    {
        var source = _factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>();
        var routes = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in source.Endpoints.OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>())
        {
            var pattern = endpoint.RoutePattern.RawText ?? "";
            if (!pattern.StartsWith("api/v1/", StringComparison.Ordinal) || pattern.StartsWith("api/v1/dashboard", StringComparison.Ordinal) || !pattern.Contains('{'))
            {
                continue;
            }

            var roles = endpoint.Metadata.GetOrderedMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>().Select(a => a.Roles).Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
            if (roles.Count == 0 || !roles.All(r => r!.Split(',').Select(x => x.Trim()).Contains(Roles.Patient)))
            {
                continue;
            }

            var path = "/" + System.Text.RegularExpressions.Regex.Replace(pattern, @"\{([^}:]+)(:[^}]*)?\}", "{$1}");
            foreach (var method in endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods ?? [])
            {
                routes.Add($"{method} {path}");
            }
        }

        Assert.NotEmpty(routes);
        var covered = Cases().Keys.Select(k => k.Split(" (")[0].Split('?')[0]).ToHashSet(StringComparer.Ordinal);
        Assert.Empty(routes.Where(r => !covered.Contains(r)));
    }
}
