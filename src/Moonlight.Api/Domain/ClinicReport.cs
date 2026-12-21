namespace Moonlight.Api.Domain;

/// <summary>
/// Why a patient reported a clinic: a fixed list, so the console can count reports and read them side by side. Only
/// <see cref="Other"/> needs the patient's own words.
/// </summary>
public enum ClinicReportReason
{
    /// <summary>The clinic page shows a wrong address, phone or set of working hours.</summary>
    WrongClinicDetails,

    /// <summary>The clinic was shut at a time its page says it is open.</summary>
    ClinicClosedWhenOpen,

    /// <summary>Bad treatment from the desk or the staff.</summary>
    StaffTreatment,

    /// <summary>A long wait, or a queue well past the booked time.</summary>
    LongWait,

    /// <summary>The price was not the one the page shows.</summary>
    PriceDifferent,

    /// <summary>Cleanliness or safety.</summary>
    CleanlinessOrSafety,

    /// <summary>A confirmed booking was cancelled without telling the patient.</summary>
    ConfirmedBookingCancelled,

    /// <summary>Something else: the text says what.</summary>
    Other,
}

/// <summary>Where a report stands in the console: just arrived, read, or finished with.</summary>
public enum ClinicReportStatus
{
    New,
    Reviewed,
    Closed,
}

/// <summary>
/// A patient's report about a clinic. It is written once, by the patient, and read in the console: no dashboard route,
/// screen or export reaches it, so the clinic never learns who reported it or that a report exists at all. One report per
/// patient per clinic per week (<see cref="WeekStart"/>), and the service caps a patient at five a day across every
/// clinic. Nothing is ever deleted: a report that is closed keeps its row, its note and who handled it.
/// </summary>
public class ClinicReport
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    /// <summary>Who reported. Read in the console only: the clinic is never told, so this column is never in a clinic answer.</summary>
    public Guid PatientUserId { get; set; }

    public ClinicReportReason Reason { get; set; }

    /// <summary>The patient's own words, optional except for <see cref="ClinicReportReason.Other"/>.</summary>
    public string? Details { get; set; }

    public ClinicReportStatus Status { get; set; } = ClinicReportStatus.New;

    /// <summary>
    /// The Saturday that starts the Cairo week the report was sent in. It is a date rather than a range so the unique
    /// index can hold one report per patient per clinic per week.
    /// </summary>
    public DateOnly WeekStart { get; set; }

    public DateTime CreatedAt { get; set; }

    /// <summary>The platform admin who last changed the status. Null while the report is untouched.</summary>
    public Guid? HandledByPlatformAdminId { get; set; }

    public DateTime? HandledAt { get; set; }

    /// <summary>The console's own note on the report. Never leaves the console.</summary>
    public string? InternalNote { get; set; }
}
