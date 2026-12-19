using System.Net;

using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// Item 6 of the clinic requests: imaging has its own kind, so the patient file can show x-rays apart from ordinary
// paperwork. The files are the ones the upload already takes (jpg, png, pdf, 10 MB); DICOM is out for now (his call).
public class XrayRecordTests(PostgresFixture db) : Phase2TestBase(db)
{
    private static byte[] PngBytes() =>
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4, 0x89,
    ];

    private async Task<Guid> PatientWithVisitAsync()
    {
        Enable(FeatureKeys.PatientRecords);
        var patient = await World.NewPatientAsync();
        await World.BookAsync(patient, await SlotAsync(TimeSpan.FromHours(2)));
        return patient.User!.Id;
    }

    [Fact]
    public async Task An_xray_is_its_own_kind_and_carries_its_image()
    {
        var patientId = await PatientWithVisitAsync();

        var created = await DoctorSession.PostAsync(
            $"/api/v1/dashboard/patients/{patientId}/records",
            new { kind = "Xray", title = "أشعة بانوراما", visibleToPatient = true });
        Assert.Equal(201, created.StatusCode);
        Assert.Equal("Xray", created["kind"].GetString());

        var entryId = created.Id;
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(PngBytes());
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        content.Add(file, "file", "panorama.png");
        var uploaded = await DoctorSession.Client.PutAsync($"/api/v1/dashboard/records/{entryId}/attachment", content);

        Assert.Equal(HttpStatusCode.OK, uploaded.StatusCode);
        var download = await DoctorSession.Client.GetAsync($"/api/v1/dashboard/records/{entryId}/attachment");
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal("image/png", download.Content.Headers.ContentType!.MediaType);
        Assert.Equal("Xray", (await World.WithDbAsync(d => d.PatientRecordEntries.AsNoTracking().SingleAsync(r => r.Id == entryId))).Kind.ToString());
    }

    // Reading an x-ray is logged like any other attachment, so a clinic can still say who looked at imaging.
    [Fact]
    public async Task Opening_an_xray_is_written_to_the_access_log()
    {
        var patientId = await PatientWithVisitAsync();
        var created = await DoctorSession.PostAsync(
            $"/api/v1/dashboard/patients/{patientId}/records",
            new { kind = "Xray", title = "أشعة" });
        using var content = new MultipartFormDataContent();
        var file = new ByteArrayContent(PngBytes());
        file.Headers.ContentType = new System.Net.Http.Headers.MediaTypeHeaderValue("image/png");
        content.Add(file, "file", "x.png");
        Assert.Equal(HttpStatusCode.OK, (await DoctorSession.Client.PutAsync($"/api/v1/dashboard/records/{created.Id}/attachment", content)).StatusCode);

        Assert.Equal(HttpStatusCode.OK, (await DoctorSession.Client.GetAsync($"/api/v1/dashboard/records/{created.Id}/attachment")).StatusCode);

        var logged = await World.WithDbAsync(d => d.MedicalRecordAccesses.AsNoTracking()
            .Where(a => a.ResourceId == created.Id && a.Resource == MedicalRecordResource.Attachment)
            .CountAsync());
        Assert.True(logged >= 1);
    }
}
