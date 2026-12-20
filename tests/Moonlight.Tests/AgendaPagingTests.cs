using Moonlight.Api.Domain;

namespace Moonlight.Tests;

// totalCount on the dashboard agenda (Ahmed, Dec 20, 2026): a short page ends the list and its total comes from where it
// ends, while a full page and an empty page ask for a real count - an empty page can be a page past the end, where the
// total is not zero.
public sealed class AgendaPagingTests(PostgresFixture db) : AppointmentTestBase(db)
{
    private string Day(int offset)
    {
        var day = ClinicTime.LocalDate(Now, Cairo).AddDays(offset);
        return $"from={day:yyyy-MM-dd}&to={day:yyyy-MM-dd}";
    }

    private async Task BookAsync(int dayOffset, int hour)
    {
        var patient = await World.NewPatientAsync();
        var booked = await patient.PostAsync("/api/v1/appointments", new { slotId = (await LocalSlotAsync(dayOffset, hour)).Id });
        Assert.Equal(201, booked.StatusCode);
    }

    private static (int Items, int Total) Page(Resp response) =>
        (response["items"].EnumerateArray().Count(), response["totalCount"].GetInt32());

    [Fact]
    public async Task A_full_page_asks_for_the_count_and_the_total_is_the_whole_list()
    {
        await BookAsync(1, 10);
        await BookAsync(1, 11);
        await BookAsync(1, 12);

        var first = await Staff.GetAsync($"/api/v1/dashboard/appointments?{Day(1)}&pageSize=2");
        Assert.Equal(200, first.StatusCode);
        Assert.Equal((2, 3), Page(first));
    }

    [Fact]
    public async Task The_last_page_is_short_and_its_total_comes_from_where_it_ends()
    {
        await BookAsync(1, 10);
        await BookAsync(1, 11);
        await BookAsync(1, 12);

        var last = await Staff.GetAsync($"/api/v1/dashboard/appointments?{Day(1)}&pageSize=2&page=2");
        Assert.Equal(200, last.StatusCode);
        Assert.Equal((1, 3), Page(last));
    }

    [Fact]
    public async Task A_page_past_the_end_is_empty_and_still_reports_the_total()
    {
        await BookAsync(1, 10);
        await BookAsync(1, 11);
        await BookAsync(1, 12);

        var past = await Staff.GetAsync($"/api/v1/dashboard/appointments?{Day(1)}&pageSize=2&page=3");
        Assert.Equal(200, past.StatusCode);
        Assert.Equal((0, 3), Page(past));
    }

    [Fact]
    public async Task An_empty_day_reports_zero()
    {
        await BookAsync(1, 10);

        var empty = await Staff.GetAsync($"/api/v1/dashboard/appointments?{Day(2)}&pageSize=2");
        Assert.Equal(200, empty.StatusCode);
        Assert.Equal((0, 0), Page(empty));
    }
}
