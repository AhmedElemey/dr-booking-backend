using System.Net.Http.Headers;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;

namespace Moonlight.Tests;

// What a session is allowed to do is re-checked after sign-in: a membership that is gone, or a clinic that is switched
// off, ends the session, and the clinic-admin flag is read from the membership and nowhere else.
public class MembershipSessionTests(PostgresFixture db) : Phase2TestBase(db)
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public async Task Removing_a_membership_ends_the_sessions_that_answered_for_that_clinic()
    {
        var admin = await World.LoginAsync(await World.NewAdminAsync());
        var session = await World.LoginAsync(Staff.User!);

        var removed = await admin.DeleteAsync($"/api/v1/admin/users/{Staff.User!.Id}/clinics/{Clinic.Id}");

        Assert.Equal(204, removed.StatusCode);
        var refreshed = await session.PostAsync("/api/v1/auth/refresh", new { refreshToken = session.RefreshToken });
        Assert.Equal(401, refreshed.StatusCode);

        // Nothing of that clinic is left to rotate: every refresh token the session could have used is revoked.
        Assert.True(await World.WithDbAsync(d => d.RefreshTokens.AsNoTracking()
            .Where(t => t.UserId == Staff.User!.Id && t.ClinicId == Clinic.Id)
            .AllAsync(t => t.RevokedAt != null)));
    }

    [Fact]
    public async Task A_clinic_that_is_switched_off_cannot_be_signed_in_to_and_its_refresh_ends()
    {
        var admin = await World.LoginAsync(await World.NewAdminAsync());
        var session = await World.LoginAsync(Staff.User!);

        await admin.PatchAsync($"/api/v1/admin/clinics/{Clinic.Id}/active", new { isActive = false });

        var chosen = await session.PostAsync("/api/v1/auth/clinic", new { clinicId = Clinic.Id });
        var refreshed = await session.PostAsync("/api/v1/auth/refresh", new { refreshToken = session.RefreshToken });

        Assert.Equal(404, chosen.StatusCode);
        Assert.Equal(401, refreshed.StatusCode);
    }

    [Fact]
    public async Task The_clinic_admin_flag_comes_from_the_membership()
    {
        // The two copies disagree: only the membership says admin, and the membership is what counts.
        var byMembership = await World.NewStaffAsync(Clinic, isAdmin: false);
        await World.WithDbAsync(async d =>
        {
            var membership = await d.Memberships.FirstAsync(m => m.UserId == byMembership.Id && m.ClinicId == Clinic.Id);
            membership.IsClinicAdmin = true;
            await d.SaveChangesAsync();
            return 0;
        });

        Assert.Equal(200, (await UploadLogoAsync(await World.LoginAsync(byMembership))).StatusCode);

        // And the other way round: the old staff copy says admin, the membership does not, so the action is refused.
        var byOldFlag = await World.NewStaffAsync(Clinic, isAdmin: true);
        await World.WithDbAsync(async d =>
        {
            var membership = await d.Memberships.FirstAsync(m => m.UserId == byOldFlag.Id && m.ClinicId == Clinic.Id);
            membership.IsClinicAdmin = false;
            await d.SaveChangesAsync();
            return 0;
        });

        Assert.Equal(403, (await UploadLogoAsync(await World.LoginAsync(byOldFlag))).StatusCode);
    }

    private static async Task<Resp> UploadLogoAsync(Session session)
    {
        using var form = new MultipartFormDataContent();
        var part = new ByteArrayContent(Png);
        part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(part, "file", "logo.png");
        using var request = new HttpRequestMessage(HttpMethod.Put, "/api/v1/dashboard/clinic/logo") { Content = form };
        using var response = await session.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var json = string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
        return new Resp(response.StatusCode, json);
    }
}
