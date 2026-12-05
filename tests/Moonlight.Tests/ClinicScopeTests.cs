using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Tests;

// The second line of defence, tested on its own: with a clinic in the scope, a query that has no Where of its own
// returns only that clinic's rows, and a clinic token that carries no clinic is refused instead of reading them all.
public class ClinicScopeTests(PostgresFixture db) : Phase2TestBase(db)
{
    private MoonlightDbContext ScopedDb(ClinicScope scope) => new(
        new DbContextOptionsBuilder<MoonlightDbContext>()
            .UseNpgsql(ConnectionString)
            .UseSnakeCaseNamingConvention().Options,
        scope);

    [Fact]
    public async Task A_context_scoped_to_one_clinic_reads_no_row_of_another()
    {
        var clinicA = await World.NewClinicAsync("Scope A");
        var clinicB = await World.NewClinicAsync("Scope B");
        var doctor = await World.NewDoctorAsync(clinicB, "Scope Doctor");
        await World.NewServiceAsync(doctor);
        var slot = await World.NewSlotAsync(doctor, TimeSpan.FromHours(4));
        var patient = await World.NewPatientAsync();
        var appointment = await World.BookAsync(patient, slot);
        await World.NewStaffAsync(clinicB);
        await World.WithDbAsync(async d =>
        {
            d.Payments.Add(new Payment
            {
                ClinicId = clinicB.Id,
                AppointmentId = appointment,
                AmountEgp = 300m,
                Status = PaymentStatus.Paid,
                Method = PaymentMethod.Cash,
                Provider = "cash",
                CreatedAt = Now,
                PaidAt = Now,
            });
            d.ClinicFeatureOverrides.Add(new ClinicFeatureOverride
            {
                ClinicId = clinicB.Id,
                Key = FeatureKeys.Reviews,
                Enabled = false,
                UpdatedAt = Now,
            });
            await d.SaveChangesAsync();
            return 0;
        });

        // Clinic A owns nothing here, so every one of these queries has to come back empty without a Where of its own.
        var scopedToA = new ClinicScope();
        scopedToA.Enter(clinicA.Id);
        await using (var scoped = ScopedDb(scopedToA))
        {
            Assert.Empty(await scoped.Doctors.ToListAsync());
            Assert.Empty(await scoped.Services.ToListAsync());
            Assert.Empty(await scoped.Slots.ToListAsync());
            Assert.Empty(await scoped.Appointments.ToListAsync());
            Assert.Empty(await scoped.Payments.ToListAsync());
            Assert.Empty(await scoped.ClinicStaff.ToListAsync());
            Assert.Empty(await scoped.ClinicFeatureOverrides.ToListAsync());
        }

        // The same queries, platform-wide, do see clinic B: the emptiness above is the scope and not an empty database.
        var everything = new ClinicScope();
        everything.CrossClinic();
        await using (var all = ScopedDb(everything))
        {
            Assert.NotEmpty(await all.Doctors.ToListAsync());
            Assert.NotEmpty(await all.Services.ToListAsync());
            Assert.NotEmpty(await all.Slots.ToListAsync());
            Assert.NotEmpty(await all.Appointments.ToListAsync());
            Assert.NotEmpty(await all.Payments.ToListAsync());
            Assert.NotEmpty(await all.ClinicStaff.ToListAsync());
            Assert.NotEmpty(await all.ClinicFeatureOverrides.ToListAsync());
        }
    }

    [Fact]
    public async Task A_clinic_role_token_without_a_clinic_is_refused()
    {
        // A staff user whose profile never landed in a clinic: the token carries no clinicId.
        var user = new User
        {
            Phone = "+201000000777",
            FullName = "Staff without a clinic",
            Role = UserRole.ClinicStaff,
            CreatedAt = Now,
        };
        await World.WithDbAsync(async d =>
        {
            d.Users.Add(user);
            await d.SaveChangesAsync();
            return 0;
        });
        var session = await World.LoginAsync(user);

        var response = await session.GetAsync("/api/v1/dashboard/clinic");

        Assert.Equal(403, response.StatusCode);
        Assert.Equal("FORBIDDEN", response.Code);
    }
}
