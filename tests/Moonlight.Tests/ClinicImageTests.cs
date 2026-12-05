using System.Net.Http.Headers;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// Point 4: a clinic's logo and cover come from an upload and from nothing else. No link to another host can be set, the
// image is served from the API's own public uploads path, only a clinic admin changes it, and it can be removed again.
public class ClinicImageTests(PostgresFixture db) : Phase2TestBase(db)
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    [Fact]
    public async Task An_admin_uploads_a_logo_and_the_public_path_serves_it()
    {
        var clinic = await World.NewClinicAsync("Image Clinic");
        var admin = await World.LoginAsync(await World.NewStaffAsync(clinic, isAdmin: true));

        var uploaded = await UploadAsync(admin, "/api/v1/dashboard/clinic/logo", Png, "logo.png");

        Assert.Equal(200, uploaded.StatusCode);
        var logoUrl = uploaded["logoUrl"].GetString()!;
        Assert.Contains("/uploads/clinics/", logoUrl);

        // The clinic page shows it from the same public path the doctor photos use, with no token.
        var served = await World.Anonymous().Client.GetAsync(logoUrl);
        Assert.Equal(200, (int)served.StatusCode);
        Assert.Equal("image/png", served.Content.Headers.ContentType!.MediaType);
        Assert.Equal(Png, await served.Content.ReadAsByteArrayAsync());

        var removed = await admin.DeleteAsync("/api/v1/dashboard/clinic/logo");

        Assert.Equal(200, removed.StatusCode);
        Assert.Equal(JsonValueKind.Null, removed["logoUrl"].ValueKind);
        Assert.Equal(404, (int)(await World.Anonymous().Client.GetAsync(logoUrl)).StatusCode);
        var stored = await World.WithDbAsync(d => d.Clinics.AsNoTracking().FirstAsync(c => c.Id == clinic.Id));
        Assert.Null(stored.LogoUrl);
    }

    [Fact]
    public async Task A_file_that_is_not_an_image_is_refused()
    {
        var clinic = await World.NewClinicAsync("Image Clinic");
        var admin = await World.LoginAsync(await World.NewStaffAsync(clinic, isAdmin: true));

        var refused = await UploadAsync(admin, "/api/v1/dashboard/clinic/cover", "%PDF-1.4\n"u8.ToArray(), "cover.pdf");

        Assert.Equal(400, refused.StatusCode);
        var stored = await World.WithDbAsync(d => d.Clinics.AsNoTracking().FirstAsync(c => c.Id == clinic.Id));
        Assert.Null(stored.CoverImageUrl);
    }

    [Fact]
    public async Task A_logo_link_to_another_host_is_refused()
    {
        var clinic = await World.NewClinicAsync("Image Clinic");
        var admin = await World.LoginAsync(await World.NewStaffAsync(clinic, isAdmin: true));

        var response = await admin.PutAsync("/api/v1/dashboard/clinic", ClinicBody("https://cdn.example.com/logo.png"));

        Assert.Equal(400, response.StatusCode);
        Assert.Contains("logoUrl", response.Body.ToString(), StringComparison.Ordinal);
        var stored = await World.WithDbAsync(d => d.Clinics.AsNoTracking().FirstAsync(c => c.Id == clinic.Id));
        Assert.Null(stored.LogoUrl);
    }

    [Fact]
    public async Task The_stored_image_can_be_sent_back_with_the_rest_of_the_clinic()
    {
        // The dashboard loads the clinic, then saves the whole form: the image it already has must not read as a new link.
        var clinic = await World.NewClinicAsync("Image Clinic");
        var admin = await World.LoginAsync(await World.NewStaffAsync(clinic, isAdmin: true));
        var logoUrl = (await UploadAsync(admin, "/api/v1/dashboard/clinic/logo", Png, "logo.png"))["logoUrl"].GetString()!;

        var saved = await admin.PutAsync("/api/v1/dashboard/clinic", ClinicBody(logoUrl));

        Assert.Equal(200, saved.StatusCode);
        Assert.Equal(logoUrl, saved["logoUrl"].GetString());

        // An empty value removes it, which is the admin's call as well.
        var cleared = await admin.PutAsync("/api/v1/dashboard/clinic", ClinicBody(string.Empty));

        Assert.Equal(200, cleared.StatusCode);
        Assert.Equal(JsonValueKind.Null, cleared["logoUrl"].ValueKind);
        Assert.Equal(404, (int)(await World.Anonymous().Client.GetAsync(logoUrl)).StatusCode);
    }

    [Fact]
    public async Task Reception_cannot_change_the_clinic_image()
    {
        var clinic = await World.NewClinicAsync("Image Clinic");
        var reception = await World.LoginAsync(await World.NewStaffAsync(clinic));

        Assert.Equal(403, (await UploadAsync(reception, "/api/v1/dashboard/clinic/logo", Png, "logo.png")).StatusCode);
        Assert.Equal(403, (await reception.DeleteAsync("/api/v1/dashboard/clinic/logo")).StatusCode);

        var stored = await World.WithDbAsync(d => d.Clinics.AsNoTracking().FirstAsync(c => c.Id == clinic.Id));
        Assert.Null(stored.LogoUrl);
    }

    private static Dictionary<string, object?> ClinicBody(string logoUrl) => new()
    {
        ["nameAr"] = "عيادة",
        ["nameEn"] = "Clinic",
        ["addressAr"] = "عنوان",
        ["addressEn"] = "Address",
        ["city"] = "Cairo",
        ["phone"] = "+20221111111",
        ["logoUrl"] = logoUrl,
    };

    private static async Task<Resp> UploadAsync(Session session, string url, byte[] bytes, string fileName)
    {
        using var form = new MultipartFormDataContent();
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(part, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = form };
        using var response = await session.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var json = string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
        return new Resp(response.StatusCode, json);
    }
}
