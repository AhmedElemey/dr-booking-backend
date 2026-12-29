using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// The dashboard runs on another origin, so a header the browser has to read must be named in
// Access-Control-Expose-Headers: without that the value is on the wire and invisible to the page. The slot calendar
// answers the leave days in X-Leave-Dates for the desk to grey them out (the owner's decision, 29 Dec 2026), so that
// one has to be readable cross-origin the same way the page count already is.
public class CorsExposedHeadersTests(PostgresFixture db) : Phase2TestBase(db, new Dictionary<string, string?>
{
    ["Cors:AllowedOrigins:0"] = "https://dashboard.test",
})
{
    private const string AllowedOrigin = "https://dashboard.test";

    private string Slots(Guid doctorId) => $"/api/v1/dashboard/doctors/{doctorId}/slots";

    private Task<Resp> LeaveAsync(Guid doctorId, DateOnly day) =>
        ClinicAdmin.PostAsync($"/api/v1/dashboard/doctors/{doctorId}/leaves", new
        {
            fromDate = day.ToString("yyyy-MM-dd"),
            toDate = day.ToString("yyyy-MM-dd"),
            reason = "إجازة سنوية",
        });

    [Fact]
    public async Task The_leave_dates_header_is_readable_from_the_dashboard_origin()
    {
        Enable(FeatureKeys.DoctorLeave);
        var day = ClinicTime.LocalDate(Now, Cairo).AddDays(3);
        Assert.Equal(201, (await LeaveAsync(Doctor.Id, day)).StatusCode);

        var request = new HttpRequestMessage(
            HttpMethod.Get,
            $"{Slots(Doctor.Id)}?from={day.AddDays(-1):yyyy-MM-dd}&to={day.AddDays(1):yyyy-MM-dd}");
        request.Headers.Add("Origin", AllowedOrigin);
        var response = await Staff.Client.SendAsync(request);

        Assert.Equal(200, (int)response.StatusCode);
        Assert.True(response.Headers.TryGetValues("Access-Control-Expose-Headers", out var exposed), "no expose header");
        var names = string.Join(",", exposed);
        Assert.Contains("X-Leave-Dates", names, StringComparison.OrdinalIgnoreCase);
        // The two that were already exposed stay, so the change adds a name and takes none away.
        Assert.Contains("X-Total-Count", names, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Retry-After", names, StringComparison.OrdinalIgnoreCase);

        // The value itself still travels, on an answer the browser is allowed to read.
        Assert.True(response.Headers.TryGetValues("X-Leave-Dates", out var dates), "no leave dates");
        Assert.Equal(day.ToString("yyyy-MM-dd"), string.Join(",", dates));
        Assert.True(response.Headers.TryGetValues("Access-Control-Allow-Origin", out var allow));
        Assert.Equal(AllowedOrigin, string.Join(",", allow));
    }
}
