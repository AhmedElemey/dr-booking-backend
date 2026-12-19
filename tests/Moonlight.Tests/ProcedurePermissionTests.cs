using Moonlight.Api.Common;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Ahmed, Dec 19, 2026: the price list follows the clinic's own permissions, not a role check in the endpoint. With the
// customPermissions switch off it runs on exactly today's rule (the doctor reads, the owner writes, reception is
// refused); with it on, the owner decides who may change a price.
public class ProcedurePermissionTests(PostgresFixture db) : Phase2TestBase(db)
{
    private const string Procedures = "/api/v1/dashboard/procedures";

    private static Task<Resp> NewPriceAsync(Session session) =>
        session.PostAsync(Procedures, new { nameAr = "حشو", nameEn = "Filling", priceEgp = 350 });

    private Task<Resp> GrantRoleAsync(string role, string key, bool allowed) =>
        ClinicAdmin.PutAsync($"/api/v1/dashboard/permissions/roles/{role}", new { permissions = new Dictionary<string, bool> { [key] = allowed } });

    private Task<Resp> GrantMemberAsync(Guid userId, string key, bool allowed) =>
        ClinicAdmin.PutAsync($"/api/v1/dashboard/permissions/members/{userId}", new { permissions = new Dictionary<string, bool?> { [key] = allowed } });

    [Fact]
    public async Task With_the_switch_off_the_price_list_keeps_todays_rule()
    {
        Assert.Equal(200, (await DoctorSession.GetAsync(Procedures)).StatusCode);
        Assert.Equal(200, (await Staff.GetAsync(Procedures)).StatusCode);

        var doctorWrite = await NewPriceAsync(DoctorSession);
        Assert.Equal(403, doctorWrite.StatusCode);
        Assert.Equal(ErrorCodes.Forbidden, doctorWrite.Code);

        Assert.Equal(403, (await NewPriceAsync(Staff)).StatusCode);
        Assert.Equal(201, (await NewPriceAsync(ClinicAdmin)).StatusCode);
    }

    // The owner hands the price list to a doctor: the role row is enough, and reception is still refused.
    [Fact]
    public async Task With_the_switch_on_the_owner_can_let_a_doctor_change_prices()
    {
        Enable(FeatureKeys.CustomPermissions);
        Assert.Equal(200, (await GrantRoleAsync("Doctor", "procedures.edit", true)).StatusCode);

        Assert.Equal(201, (await NewPriceAsync(DoctorSession)).StatusCode);
        Assert.Equal(403, (await NewPriceAsync(Staff)).StatusCode);
    }

    // One member, not the whole role: the doctor is granted it on his own row.
    [Fact]
    public async Task With_the_switch_on_one_doctor_can_be_granted_it_alone()
    {
        Enable(FeatureKeys.CustomPermissions);
        Assert.Equal(200, (await GrantMemberAsync(DoctorSession.User!.Id, "procedures.edit", true)).StatusCode);

        Assert.Equal(201, (await NewPriceAsync(DoctorSession)).StatusCode);
    }

    // The admin floor holds: a row that denies the owner the edit does not take his own price list away.
    [Fact]
    public async Task The_owner_keeps_the_edit_even_when_a_row_denies_it()
    {
        Enable(FeatureKeys.CustomPermissions);
        Assert.Equal(200, (await GrantRoleAsync("Doctor", "procedures.edit", false)).StatusCode);

        Assert.Equal(201, (await NewPriceAsync(ClinicAdmin)).StatusCode);
    }
}
