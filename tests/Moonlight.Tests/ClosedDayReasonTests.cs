using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Catalog;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// A day with no open slots is not one thing: a holiday, a weekday the clinic does not work, a day whose slots are all
// taken, or a schedule nobody has published yet. The public slots answer says which, so the app can tell the patient
// "closed on Fridays" instead of showing the same empty day it shows for an unpublished schedule.
public class ClosedDayReasonTests(PostgresFixture db) : Phase2TestBase(db)
{
    private Task AddTemplateAsync(params DayOfWeek[] days) =>
        World.WithDbAsync(async d =>
        {
            d.WorkingHoursTemplates.Add(new WorkingHoursTemplate
            {
                ClinicId = Clinic.Id,
                Name = "Week",
                SlotMinutes = 30,
                Rules = days.Select(day => new WorkingHoursRule { DayOfWeek = day, Start = "09:00", End = "17:00" }).ToList(),
            });
            await d.SaveChangesAsync();
            return 0;
        });

    private async Task<Dictionary<DateOnly, string>> ClosedDaysAsync(DateOnly from, DateOnly to)
    {
        var response = await World.Anonymous().GetAsync($"/api/v1/doctors/{Doctor.Id}/slots?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        Assert.Equal(200, response.StatusCode);
        return response["closedDays"].EnumerateArray()
            .ToDictionary(d => DateOnly.Parse(d.GetProperty("date").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
                d => d.GetProperty("reason").GetString()!);
    }

    [Fact]
    public async Task A_weekday_the_clinic_does_not_work_is_reported_as_a_weekly_closure()
    {
        // The clinic works Sunday to Thursday; Friday is closed every week, not unpublished.
        await AddTemplateAsync(DayOfWeek.Sunday, DayOfWeek.Monday, DayOfWeek.Tuesday, DayOfWeek.Wednesday, DayOfWeek.Thursday);
        var today = ClinicTime.LocalDate(Now, Cairo);
        var friday = today.AddDays(((int)DayOfWeek.Friday - (int)today.DayOfWeek + 7) % 7);

        var closed = await ClosedDaysAsync(friday, friday);

        Assert.Equal(ClosedDayReasons.WeeklyClosed, closed[friday]);
    }

    [Fact]
    public async Task A_published_day_with_slots_is_not_listed_as_closed()
    {
        await AddTemplateAsync(Enum.GetValues<DayOfWeek>());
        var today = ClinicTime.LocalDate(Now, Cairo);
        var day = today.AddDays(3);
        await World.NewSlotAsync(Doctor, TimeSpan.FromDays(3));

        var closed = await ClosedDaysAsync(day, day);

        Assert.False(closed.ContainsKey(day));
    }

    [Fact]
    public async Task A_day_with_no_schedule_at_all_is_not_published()
    {
        // No template and no slots: the clinic simply has not published anything for that day.
        var today = ClinicTime.LocalDate(Now, Cairo);
        var day = today.AddDays(4);

        var closed = await ClosedDaysAsync(day, day);

        Assert.Equal(ClosedDayReasons.NotPublished, closed[day]);
    }
}
