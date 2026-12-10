using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// A patient token carries no clinic of its own, so the [RequireFeature] attribute on the waiting-list controller can only
// see the deployment-wide switch. The join itself must answer for the clinic of the doctor being joined, otherwise a
// super admin who turned the waiting list off for one clinic still accepts joins there.
public class WaitingListClinicSwitchTests(PostgresFixture db) : Phase2TestBase(db)
{
    private Task<Resp> JoinAsync(Session patient, DateOnly date) =>
        patient.PostAsync("/api/v1/waiting-list", new { doctorId = Doctor.Id, date = date.ToString("yyyy-MM-dd") });

    private ClinicFeatureOverrides Overrides() =>
        Factory.Services.GetRequiredService<ClinicFeatureOverrides>();

    [Fact]
    public async Task The_join_answers_for_the_doctors_clinic_not_only_the_deployment_switch()
    {
        Enable(FeatureKeys.WaitingList);
        var patient = await World.NewPatientAsync();
        var date = Today(Now).AddDays(3);

        // The super admin turns the waiting list off for this doctor's clinic only.
        Overrides().SetLocal(Doctor.ClinicId, new Dictionary<string, bool> { [FeatureKeys.WaitingList] = false });

        var refused = await JoinAsync(patient, date);
        Assert.Equal(403, refused.StatusCode);
        Assert.Equal("FEATURE_DISABLED", refused.Code);

        // Turned back on for the clinic: the same join goes through.
        Overrides().SetLocal(Doctor.ClinicId, new Dictionary<string, bool> { [FeatureKeys.WaitingList] = true });

        var joined = await JoinAsync(patient, date);
        Assert.Equal(201, joined.StatusCode);
        Assert.Equal("Waiting", joined["status"].GetString());
    }

    [Fact]
    public async Task A_clinic_without_an_override_still_follows_the_deployment_switch()
    {
        Enable(FeatureKeys.WaitingList);
        var patient = await World.NewPatientAsync();

        Assert.Equal(201, (await JoinAsync(patient, Today(Now).AddDays(4))).StatusCode);

        // Another clinic's override must not touch this one.
        Overrides().SetLocal(Guid.NewGuid(), new Dictionary<string, bool> { [FeatureKeys.WaitingList] = false });

        Assert.Equal(201, (await JoinAsync(patient, Today(Now).AddDays(5))).StatusCode);
    }
}
