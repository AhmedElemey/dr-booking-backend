namespace Moonlight.Api.Domain;

/// <summary>
/// When one staff member is expected at the clinic. The plan is fixed per person (not rotating shifts), and a change
/// starts from its own date so a report of an older day is judged by the schedule that was in force then.
/// </summary>
public class WorkSchedule
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid StaffMemberId { get; set; }

    /// <summary>The first clinic-local day this schedule applies to.</summary>
    public DateOnly EffectiveFrom { get; set; }

    /// <summary>Clinic-local start of the working day.</summary>
    public TimeOnly StartsAt { get; set; }

    /// <summary>Clinic-local end of the working day.</summary>
    public TimeOnly EndsAt { get; set; }

    /// <summary>Minutes after <see cref="StartsAt"/> that still count as on time. Ten by default.</summary>
    public int GraceMinutes { get; set; } = 10;

    /// <summary>The days the person works, one bit per <see cref="DayOfWeek"/>: bit 0 Sunday through bit 6 Saturday.</summary>
    public int WorkDaysMask { get; set; } = SundayToThursday;

    /// <summary>Sunday to Thursday, the working week this clinic runs by default.</summary>
    public const int SundayToThursday = 0b0011111;

    public Guid ChangedByUserId { get; set; }

    public DateTime CreatedAt { get; set; }

    public bool WorksOn(DayOfWeek day) => (WorkDaysMask & (1 << (int)day)) != 0;
}

/// <summary>
/// One check-in and its check-out. A day may hold several entries and the day's hours are their sum; nothing here is
/// tied to a location, and nothing here is money. Lateness and absence are read off these entries against the schedule
/// at report time, and any deduction from them is a manual decision recorded on the payslip.
/// </summary>
public class AttendanceEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    public Guid StaffMemberId { get; set; }

    /// <summary>The clinic-local day this entry belongs to. An entry that runs past midnight stays on the day it began.</summary>
    public DateOnly WorkDate { get; set; }

    public DateTime CheckedInAt { get; set; }

    public DateTime? CheckedOutAt { get; set; }

    /// <summary>Who wrote the entry: the person clocking in, or a clinic admin recording it for them.</summary>
    public Guid RecordedByUserId { get; set; }

    public string? Note { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
