using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The platform/clinic split of the feature keys (plan point 2) and the two things the whole platform decides on its own:
// online payment stays off whatever any source says, and no booking asks for a deposit while it is off. A clinic switch
// answers for the clinic of the resource, never for the deployment default.
public class PlatformKeyTests(PostgresFixture db) : Phase2TestBase(db)
{
    private static ClinicConfig ConfigWith(Dictionary<string, bool> features) => new(
        "clinic",
        new LocalizedText("عيادة", "Clinic"),
        new LocalizedText("تحت", "Under"),
        new ClinicColors("#123456", "#654321"),
        "logo.png",
        "+201000000000",
        new ClinicWebsite("example.test"),
        new ClinicMobile("com.drbooking.app", "com.drbooking.app"),
        new ClinicConsoleRef("https://console.test", "clinic"),
        features);

    private async Task OverrideAsync(Guid clinicId, string key, bool enabled)
    {
        await SetAsync(async d =>
        {
            var row = await d.ClinicFeatureOverrides.FirstOrDefaultAsync(o => o.ClinicId == clinicId && o.Key == key);
            if (row is null)
            {
                d.ClinicFeatureOverrides.Add(new ClinicFeatureOverride { ClinicId = clinicId, Key = key, Enabled = enabled, UpdatedAt = DateTime.UtcNow });
            }
            else
            {
                row.Enabled = enabled;
            }

            await d.SaveChangesAsync();
        });
        await Factory.Services.GetRequiredService<ClinicFeatureOverrides>().RefreshAsync();
    }

    [Fact]
    public void Online_payments_cannot_be_switched_on_by_a_default_the_console_or_a_clinic()
    {
        var features = new FeatureService(ConfigWith(new Dictionary<string, bool> { [FeatureKeys.OnlinePayments] = true }), TimeProvider.System);

        // The clinic.config.json default says on.
        Assert.False(features.IsEnabled(FeatureKeys.OnlinePayments));

        // The console pull says on.
        features.Apply(new Dictionary<string, bool> { [FeatureKeys.OnlinePayments] = true }, FeatureSources.Console, DateTime.UtcNow);
        Assert.False(features.IsEnabled(FeatureKeys.OnlinePayments));

        // A clinic asks for it directly.
        var clinic = Guid.NewGuid();
        Assert.False(features.IsEnabled(FeatureKeys.OnlinePayments, clinic));
        Assert.False(features.EffectiveFor(clinic)[FeatureKeys.OnlinePayments]);
        Assert.False(features.Merge(new Dictionary<string, bool> { [FeatureKeys.OnlinePayments] = true })[FeatureKeys.OnlinePayments]);
    }

    [Fact]
    public async Task A_clinic_cannot_override_online_payments()
    {
        var admin = await World.LoginAsync(await World.NewAdminAsync());

        var response = await admin.PutAsync($"/api/v1/admin/clinics/{Clinic.Id}/features", new
        {
            features = new Dictionary<string, bool?> { [FeatureKeys.OnlinePayments] = true },
        });

        Assert.Equal(400, response.StatusCode);
    }

    [Fact]
    public async Task No_booking_asks_for_a_deposit_while_online_payment_is_off()
    {
        // The clinic still has an amount in the column from before online payment was switched off platform-wide.
        await SetAsync(async d =>
        {
            var clinic = await d.Clinics.FirstAsync(c => c.Id == Clinic.Id);
            clinic.DepositAmountEgp = 50m;
            await d.SaveChangesAsync();
        });
        Enable(FeatureKeys.PatientSelfService);
        var patient = await World.NewPatientAsync();
        var slot = await SlotAsync(TimeSpan.FromHours(2));

        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = slot.Id });

        Assert.Equal(201, booked.StatusCode);
        Assert.Equal(0m, booked.Body.GetProperty("depositRequiredEgp").GetDecimal());
    }

    [Fact]
    public async Task A_patient_cancel_answers_for_the_appointments_clinic()
    {
        var patient = await World.NewPatientAsync();
        var first = await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(3)));

        // The deployment default is off and the clinic turns the switch on: the clinic's value wins.
        await OverrideAsync(Clinic.Id, FeatureKeys.PatientSelfService, true);
        var cancelled = await patient.PostAsync($"/api/v1/appointments/{first}/cancel", new { });
        Assert.Equal(200, cancelled.StatusCode);

        // The deployment default is on and the clinic turns it off: the clinic's value wins again.
        Enable(FeatureKeys.PatientSelfService);
        var second = await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(5)));
        await OverrideAsync(Clinic.Id, FeatureKeys.PatientSelfService, false);
        var refused = await patient.PostAsync($"/api/v1/appointments/{second}/cancel", new { });

        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("FEATURE_DISABLED", refused.Code);
        Assert.Equal(FeatureKeys.PatientSelfService, refused["feature"].GetString());
    }
}
