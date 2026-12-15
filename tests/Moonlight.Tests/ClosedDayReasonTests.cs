using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Catalog;
using Moonlight.Api.Features.Flags;

namespace Moonlight.Tests;

// A day with no open slots is not one thing: a holiday, a weekday the clinic does not work, a day whose slots are all
// taken, or a schedule nobody has published yet. The public slots answer says which, so the app can tell the patient
// "closed on Fridays" instead of showing the same empty day it shows for an unpublished schedule.
public abstract class ClosedDayReasonTestBase(PostgresFixture db, Dictionary<string, string?>? settings = null) : Phase2TestBase(db, settings)
{
    protected Task AddTemplateAsync(params DayOfWeek[] days) =>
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

    protected async Task<Dictionary<DateOnly, string>> ClosedDaysAsync(DateOnly from, DateOnly to)
    {
        var response = await World.Anonymous().GetAsync($"/api/v1/doctors/{Doctor.Id}/slots?from={from:yyyy-MM-dd}&to={to:yyyy-MM-dd}");
        Assert.Equal(200, response.StatusCode);
        return response["closedDays"].EnumerateArray()
            .ToDictionary(d => DateOnly.Parse(d.GetProperty("date").GetString()!, System.Globalization.CultureInfo.InvariantCulture),
                d => d.GetProperty("reason").GetString()!);
    }
}

public class ClosedDayReasonTests(PostgresFixture db) : ClosedDayReasonTestBase(db)
{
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
        // The day to ask about is the clinic day the slot actually landed on. Asking for "today plus three" instead made
        // the test fail near midnight: a slot three days out is rounded up to a quarter hour, and that rounding crosses
        // the clinic's midnight when the suite runs after 23:45.
        var slot = await World.NewSlotAsync(Doctor, TimeSpan.FromDays(3));
        var day = ClinicTime.LocalDate(slot.StartsAt, Cairo);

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

// The case that used to fail, held still: a suite that runs at 23:50 Cairo. The slot three days out rounds up past the
// clinic's midnight, so the day it lands on is the day after the one the old test asked about.
public class ClosedDayReasonNearMidnightTests(PostgresFixture db)
    : ClosedDayReasonTestBase(db, new Dictionary<string, string?> { ["Jwt:AccessTokenMinutes"] = "2880" })
{
    // The pinned clock can sit behind the real one, and token expiry is checked against the real clock, so tokens get a
    // long lifetime here, as in the queue tests.
    protected override DateTimeOffset? PinnedNow
    {
        get
        {
            var cairoNow = TimeZoneInfo.ConvertTime(DateTimeOffset.UtcNow, Cairo);
            var at = new DateTime(cairoNow.Year, cairoNow.Month, cairoNow.Day, 23, 50, 0, DateTimeKind.Unspecified);
            return new DateTimeOffset(at, Cairo.GetUtcOffset(at));
        }
    }

    [Fact]
    public async Task A_slot_three_days_out_at_2350_is_not_listed_as_closed_on_the_day_it_landed_on()
    {
        await AddTemplateAsync(Enum.GetValues<DayOfWeek>());
        var slot = await World.NewSlotAsync(Doctor, TimeSpan.FromDays(3));
        var day = ClinicTime.LocalDate(slot.StartsAt, Cairo);
        // 23:50 plus the quarter-hour rounding puts the slot on the next clinic day, which is the day the old test never
        // looked at. Across a daylight-saving change it can stay on the guessed day; either way this asks about the day
        // the slot is really on.
        var guessed = ClinicTime.LocalDate(Now, Cairo).AddDays(3);
        Assert.InRange(day.DayNumber - guessed.DayNumber, 0, 1);

        var closed = await ClosedDaysAsync(day, day);

        Assert.False(closed.ContainsKey(day));
    }
}
