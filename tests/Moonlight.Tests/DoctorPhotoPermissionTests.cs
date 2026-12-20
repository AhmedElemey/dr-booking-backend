using System.Net.Http.Headers;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;

namespace Moonlight.Tests;

// A doctor's photo is part of his row, so it follows the rule the rest of the row follows (Ahmed, Dec 20, 2026): the
// clinic admin changes any doctor's photo, a doctor changes his own, and reception is refused by role.
public class DoctorPhotoPermissionTests(PostgresFixture db) : Phase2TestBase(db)
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private string PhotoUrl => $"/api/v1/dashboard/doctors/{Doctor.Id}/photo";

    private Task<string?> StoredPhotoAsync() =>
        World.WithDbAsync(d => d.Doctors.AsNoTracking().Where(x => x.Id == Doctor.Id).Select(x => x.PhotoUrl).FirstAsync());

    [Fact]
    public async Task Reception_cannot_change_a_doctor_photo()
    {
        var refused = await UploadAsync(Staff, PhotoUrl, Png, "photo.png");

        Assert.Equal(403, refused.StatusCode);
        Assert.Null(await StoredPhotoAsync());
    }

    [Fact]
    public async Task The_clinic_admin_changes_a_doctor_photo()
    {
        var uploaded = await UploadAsync(ClinicAdmin, PhotoUrl, Png, "photo.png");

        Assert.Equal(200, uploaded.StatusCode);
        Assert.Contains("/uploads/doctors/", uploaded["photoUrl"].GetString(), StringComparison.Ordinal);
        Assert.NotNull(await StoredPhotoAsync());
    }

    [Fact]
    public async Task A_doctor_changes_his_own_photo()
    {
        var uploaded = await UploadAsync(DoctorSession, PhotoUrl, Png, "photo.png");

        Assert.Equal(200, uploaded.StatusCode);
        Assert.NotNull(await StoredPhotoAsync());
    }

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
