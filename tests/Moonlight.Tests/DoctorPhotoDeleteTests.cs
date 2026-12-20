using System.Net.Http.Headers;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;

namespace Moonlight.Tests;

// Deleting a doctor's photo (Ahmed, Dec 20, 2026): the button takes the picture off his page and the file out of the
// bucket, not just the reference. The clinic admin removes any doctor's photo, a doctor his own, reception is refused.
public class DoctorPhotoDeleteTests(PostgresFixture db) : Phase2TestBase(db)
{
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private string PhotoUrl => $"/api/v1/dashboard/doctors/{Doctor.Id}/photo";

    private Task<string?> StoredPhotoAsync() =>
        World.WithDbAsync(d => d.Doctors.AsNoTracking().Where(x => x.Id == Doctor.Id).Select(x => x.PhotoUrl).FirstAsync());

    [Fact]
    public async Task The_admin_deletes_the_photo_and_the_file_goes_with_it()
    {
        var uploaded = await UploadAsync(ClinicAdmin, PhotoUrl, Png);
        Assert.Equal(200, uploaded.StatusCode);
        var publicUrl = uploaded["photoUrl"].GetString()!;
        Assert.Equal(200, (int)(await World.Anonymous().Client.GetAsync(publicUrl)).StatusCode);

        var deleted = await ClinicAdmin.DeleteAsync(PhotoUrl);

        Assert.Equal(200, deleted.StatusCode);
        Assert.Equal(JsonValueKind.Null, deleted["photoUrl"].ValueKind);
        Assert.Null(await StoredPhotoAsync());
        // The file itself is gone, not just the reference on the row.
        Assert.Equal(404, (int)(await World.Anonymous().Client.GetAsync(publicUrl)).StatusCode);
    }

    [Fact]
    public async Task Reception_cannot_delete_a_doctor_photo()
    {
        Assert.Equal(200, (await UploadAsync(ClinicAdmin, PhotoUrl, Png)).StatusCode);
        var before = await StoredPhotoAsync();

        var refused = await Staff.DeleteAsync(PhotoUrl);

        Assert.Equal(403, refused.StatusCode);
        Assert.Equal(before, await StoredPhotoAsync());
    }

    [Fact]
    public async Task A_doctor_deletes_his_own_photo()
    {
        Assert.Equal(200, (await UploadAsync(ClinicAdmin, PhotoUrl, Png)).StatusCode);

        var deleted = await DoctorSession.DeleteAsync(PhotoUrl);

        Assert.Equal(200, deleted.StatusCode);
        Assert.Null(await StoredPhotoAsync());
    }

    // The button is safe to press twice, and on a doctor who never had a photo.
    [Fact]
    public async Task Deleting_a_photo_that_is_not_there_answers_the_same_way()
    {
        var deleted = await ClinicAdmin.DeleteAsync(PhotoUrl);

        Assert.Equal(200, deleted.StatusCode);
        Assert.Equal(JsonValueKind.Null, deleted["photoUrl"].ValueKind);
    }

    private static async Task<Resp> UploadAsync(Session session, string url, byte[] bytes)
    {
        using var form = new MultipartFormDataContent();
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(part, "file", "photo.png");
        using var request = new HttpRequestMessage(HttpMethod.Put, url) { Content = form };
        using var response = await session.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var json = string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
        return new Resp(response.StatusCode, json);
    }
}
