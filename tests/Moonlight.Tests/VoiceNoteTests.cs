using System.Net.Http.Headers;
using System.Text;

using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Ahmed, Dec 19, 2026: a doctor should be able to leave a voice note on a patient instead of typing. The audio rides
// the same private storage, the same 10 MB cap and the same access log as the pdf and image attachments; the new part
// is the VoiceNote record kind, the audio containers the upload accepts, and serving the file back with the type a
// player needs.
public class VoiceNoteTests(PostgresFixture db) : Phase2TestBase(db)
{
    // The smallest thing that carries each container's signature: the upload sniffs the bytes, never the file name.
    private static byte[] M4a() => [0x00, 0x00, 0x00, 0x20, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'M', (byte)'4', (byte)'A', (byte)' ', 0, 0, 0, 0, 0x21];
    private static byte[] Mp4() => [0x00, 0x00, 0x00, 0x18, (byte)'f', (byte)'t', (byte)'y', (byte)'p', (byte)'i', (byte)'s', (byte)'o', (byte)'m', 0, 0, 0, 0];
    private static byte[] Mp3() => [(byte)'I', (byte)'D', (byte)'3', 0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00];
    private static byte[] Webm() => [0x1A, 0x45, 0xDF, 0xA3, 0x9F, 0x42, 0x86, 0x81, 0x01, 0x42, 0xF7, 0x81];
    private static byte[] Ogg() => [(byte)'O', (byte)'g', (byte)'g', (byte)'S', 0x00, 0x02, 0x00, 0x00, 0x00, 0x00];

    private async Task<(Session Patient, Guid UserId)> PatientAsync()
    {
        Enable(FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromDays(2)));
        return (patient, patient.User!.Id);
    }

    private async Task<Guid> VoiceNoteEntryAsync(Guid userId, bool visible = true)
    {
        var created = await DoctorSession.PostAsync(
            $"/api/v1/dashboard/patients/{userId}/records",
            new { kind = "VoiceNote", title = "ملاحظة صوتية بعد الكشف", visibleToPatient = visible });
        Assert.Equal(201, created.StatusCode);
        Assert.Equal("VoiceNote", created.Body.GetProperty("kind").GetString());
        return created.Id;
    }

    private async Task<HttpResponseMessage> UploadAsync(Guid entry, byte[] bytes, string fileName, Session? session = null)
    {
        using var form = new MultipartFormDataContent();
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        form.Add(part, "file", fileName);
        using var request = new HttpRequestMessage(HttpMethod.Put, $"/api/v1/dashboard/records/{entry}/attachment") { Content = form };
        return await (session ?? DoctorSession).Client.SendAsync(request);
    }

    [Theory]
    [InlineData("m4a", "audio/mp4")]
    [InlineData("mp4", "audio/mp4")]
    [InlineData("mp3", "audio/mpeg")]
    [InlineData("webm", "audio/webm")]
    [InlineData("ogg", "audio/ogg")]
    public async Task The_doctor_uploads_a_voice_note_and_it_plays_back_with_its_own_type(string format, string expectedType)
    {
        var (_, userId) = await PatientAsync();
        var entry = await VoiceNoteEntryAsync(userId);
        var bytes = format switch
        {
            "m4a" => M4a(),
            "mp4" => Mp4(),
            "mp3" => Mp3(),
            "webm" => Webm(),
            _ => Ogg(),
        };

        // The file name lies on purpose: the bytes decide.
        using var uploaded = await UploadAsync(entry, bytes, "note.bin");
        Assert.Equal(200, (int)uploaded.StatusCode);

        var stored = await World.WithDbAsync(d => d.PatientRecordEntries.AsNoTracking().FirstAsync(r => r.Id == entry));
        Assert.Equal(expectedType, stored.AttachmentContentType);
        Assert.NotNull(stored.AttachmentFile);

        using var download = await DoctorSession.Client.GetAsync($"/api/v1/dashboard/records/{entry}/attachment");
        Assert.Equal(200, (int)download.StatusCode);
        Assert.Equal(expectedType, download.Content.Headers.ContentType!.MediaType);
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync());
    }

    // The kind decides what may ride it (Ahmed, Dec 19, 2026): audio belongs on a voice note and nowhere else, and a voice
    // note takes audio only.
    [Fact]
    public async Task Audio_on_any_other_kind_is_refused()
    {
        var (_, userId) = await PatientAsync();
        var created = await DoctorSession.PostAsync(
            $"/api/v1/dashboard/patients/{userId}/records",
            new { kind = "Note", title = "ملاحظة", visibleToPatient = false });
        Assert.Equal(201, created.StatusCode);

        using var refused = await UploadAsync(created.Id, M4a(), "note.m4a");

        Assert.Equal(400, (int)refused.StatusCode);
        Assert.Contains(ErrorCodes.ValidationFailed, await refused.Content.ReadAsStringAsync());
        var stored = await World.WithDbAsync(d => d.PatientRecordEntries.AsNoTracking().FirstAsync(r => r.Id == created.Id));
        Assert.Null(stored.AttachmentFile);
    }

    [Fact]
    public async Task A_document_on_a_voice_note_is_refused()
    {
        var (_, userId) = await PatientAsync();
        var entry = await VoiceNoteEntryAsync(userId);
        var pdf = new byte[] { 0x25, 0x50, 0x44, 0x46, 0x2D, 0x31, 0x2E, 0x37, 0x0A, 0x25, 0xE2, 0xE3, 0xCF, 0xD3, 0x0A, 0x0A };

        using var refused = await UploadAsync(entry, pdf, "note.pdf");

        Assert.Equal(400, (int)refused.StatusCode);
        Assert.Contains(ErrorCodes.ValidationFailed, await refused.Content.ReadAsStringAsync());
        var stored = await World.WithDbAsync(d => d.PatientRecordEntries.AsNoTracking().FirstAsync(r => r.Id == entry));
        Assert.Null(stored.AttachmentFile);
    }

    // A player has to be able to seek inside the note; iOS plays nothing it can not range over.
    [Fact]
    public async Task The_note_is_served_with_range_support()
    {
        var (_, userId) = await PatientAsync();
        var entry = await VoiceNoteEntryAsync(userId);
        using var uploaded = await UploadAsync(entry, M4a(), "note.m4a");
        Assert.Equal(200, (int)uploaded.StatusCode);

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/dashboard/records/{entry}/attachment");
        request.Headers.Range = new RangeHeaderValue(0, 3);
        using var response = await DoctorSession.Client.SendAsync(request);
        Assert.Equal(206, (int)response.StatusCode);
        Assert.Equal("bytes", response.Content.Headers.ContentRange?.Unit);
        Assert.Equal(M4a()[..4], await response.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task A_file_that_is_neither_a_document_nor_audio_is_refused()
    {
        var (_, userId) = await PatientAsync();
        var entry = await VoiceNoteEntryAsync(userId);

        using var refused = await UploadAsync(entry, Encoding.UTF8.GetBytes("just some text, not a note"), "note.m4a");
        Assert.Equal(400, (int)refused.StatusCode);
        var problem = await refused.Content.ReadAsStringAsync();
        Assert.Contains(ErrorCodes.ValidationFailed, problem);

        var stored = await World.WithDbAsync(d => d.PatientRecordEntries.AsNoTracking().FirstAsync(r => r.Id == entry));
        Assert.Null(stored.AttachmentFile);
    }

    [Fact]
    public async Task A_note_over_ten_megabytes_is_refused()
    {
        var (_, userId) = await PatientAsync();
        var entry = await VoiceNoteEntryAsync(userId);

        var tooBig = new byte[(10 * 1024 * 1024) + 1];
        M4a().CopyTo(tooBig, 0);
        using var refused = await UploadAsync(entry, tooBig, "long-note.m4a");
        Assert.Equal(400, (int)refused.StatusCode);

        var stored = await World.WithDbAsync(d => d.PatientRecordEntries.AsNoTracking().FirstAsync(r => r.Id == entry));
        Assert.Null(stored.AttachmentFile);
    }

    // The patient hears the note only when the clinic shared the entry, and the file answers on their own route.
    [Fact]
    public async Task The_patient_plays_the_note_only_when_the_clinic_shared_it()
    {
        var (patient, userId) = await PatientAsync();
        var shared = await VoiceNoteEntryAsync(userId);
        var kept = await VoiceNoteEntryAsync(userId, visible: false);
        Assert.Equal(200, (int)(await UploadAsync(shared, Ogg(), "shared.ogg")).StatusCode);
        Assert.Equal(200, (int)(await UploadAsync(kept, Ogg(), "kept.ogg")).StatusCode);

        using var mine = await patient.Client.GetAsync($"/api/v1/me/records/{shared}/attachment");
        Assert.Equal(200, (int)mine.StatusCode);
        Assert.Equal("audio/ogg", mine.Content.Headers.ContentType!.MediaType);

        using var hidden = await patient.Client.GetAsync($"/api/v1/me/records/{kept}/attachment");
        Assert.Equal(404, (int)hidden.StatusCode);
    }

    // The trail names the file, the same as a pdf or a scan: the note is a medical record file like the rest.
    [Fact]
    public async Task Uploading_a_note_is_written_to_the_access_log()
    {
        var (_, userId) = await PatientAsync();
        var entry = await VoiceNoteEntryAsync(userId);
        Assert.Equal(200, (int)(await UploadAsync(entry, Webm(), "note.webm")).StatusCode);

        var log = (await ClinicAdmin.GetAsync($"/api/v1/dashboard/patients/{userId}/access-log")).Body.EnumerateArray()
            .Select(r => (r.GetProperty("resource").GetString(), r.GetProperty("action").GetString()))
            .ToList();
        Assert.Contains(("Attachment", "Uploaded"), log);
    }
}
