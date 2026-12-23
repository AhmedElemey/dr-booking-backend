using System.Text.Json;

using Moonlight.Api.Domain;

namespace Moonlight.Api.Features.Team;

/// <summary>
/// The one place a clinic-owned change is written down. Later PRs (attendance, advances, expenses) record through the same
/// helper, so the audit table has a single shape and a single writer.
/// </summary>
public static class ClinicAudit
{
    /// <summary>Entity names are the row's own word for itself, not the route.</summary>
    public const string StaffEntity = "staffMember";

    /// <summary>A person's membership of the clinic, which is not a staff row and outlives neither.</summary>
    public const string MembershipEntity = "membership";

    /// <summary>A doctor row: adding one to the clinic is a change to look back at.</summary>
    public const string DoctorEntity = "doctor";

    /// <summary>An advance is audited as its own row, not as part of the staff record it was given to.</summary>
    public const string AdvanceEntity = "staffAdvance";

    /// <summary>A payslip is its own row too: finalizing, paying and reopening it are the money decisions to look back at.</summary>
    public const string PayslipEntity = "payslip";

    /// <summary>What the clinic spent, audited as its own row: recording it and voiding it are the money decisions.</summary>
    public const string ExpenseEntity = "clinicExpense";

    /// <summary>A category the clinic added for itself.</summary>
    public const string ExpenseCategoryEntity = "clinicExpenseCategory";

    /// <summary>Money recorded at the desk: correcting which way it came in is a books change to look back at.</summary>
    public const string PaymentEntity = "payment";

    /// <summary>The day's cash box: counting it and opening it again are the money decisions to look back at.</summary>
    public const string CashCloseEntity = "cashClose";

    public const string CashCloseClosedAction = "cashClose.closed";

    public const string CashCloseReopenedAction = "cashClose.reopened";

    /// <summary>A doctor's own days away from the clinic, and the day the leave was called off.</summary>
    public const string DoctorLeaveEntity = "doctorLeave";

    /// <summary>The admin entered a leave for a doctor, or the doctor blocked out his own days.</summary>
    public const string DoctorLeaveCreatedAction = "doctorLeave.created";

    /// <summary>The leave was called off; the row stays with its note and its days are bookable again.</summary>
    public const string DoctorLeaveCancelledAction = "doctorLeave.cancelled";

    /// <summary>A patient the clinic blocked, and every time it blocked or lifted the block.</summary>
    public const string PatientBlockEntity = "patientBlock";

    /// <summary>The clinic stopped taking new bookings from this account. The reason is the row's own reason.</summary>
    public const string PatientBlockedAction = "patient.blocked";

    /// <summary>The clinic lifted the block; the reason keeps the block's own reason unless the admin wrote a note.</summary>
    public const string PatientUnblockedAction = "patient.unblocked";

    /// <summary>A person on the clinic's own patient list; the row never carries a name or a phone.</summary>
    public const string ClinicPatientEntity = "clinicPatient";

    /// <summary>The admin took a person off the clinic's own patient list.</summary>
    public const string ClinicPatientRemovedAction = "clinicPatient.removed";

    /// <summary>The admin imported a patient list: one row for the whole file, with the counts and no names or numbers.</summary>
    public const string ClinicPatientImportedAction = "clinicPatient.imported";

    /// <summary>The clinic itself: its own settings, changed from the dashboard.</summary>
    public const string ClinicEntity = "clinic";

    /// <summary>The clinic's no-show rule changed. The row keeps the limit, the window and the automatic block, before and after.</summary>
    public const string NoShowPolicyChangedAction = "noShowPolicy.changed";

    /// <summary>The most a treatment-plan discount may take off a plan, as the clinic admin set it. The row keeps the old and new percent.</summary>
    public const string PlanDiscountCapChangedAction = "planDiscountCap.changed";

    /// <summary>The no-show rule blocked the account on its own: there is no person behind it, only the count.</summary>
    public const string PatientBlockAutoAction = "autoCreated";
    /// <summary>A doctor's own Google Calendar connection: granted, and given up.</summary>
    public const string DoctorCalendarEntity = "doctorCalendar";

    /// <summary>The doctor granted the calendar connection. The row keeps the doctor, never the token.</summary>
    public const string DoctorCalendarConnectedAction = "doctorCalendar.connected";

    /// <summary>The doctor gave the connection up; the events already written stay in his calendar.</summary>
    public const string DoctorCalendarDisconnectedAction = "doctorCalendar.disconnected";

    /// <summary>A doctor's papers, sent from the clinic: the clinic's side of his verification.</summary>
    public const string DoctorVerificationEntity = "doctorVerification";

    /// <summary>The doctor or the clinic admin sent the syndicate number and the card photo; the console decides next.</summary>
    public const string DoctorVerificationSubmittedAction = "doctor.verification.submitted";

    /// <summary>
    /// Someone opened the card photo. Every read is written down, from the clinic and from the console, under the same
    /// action name, which the audit column's 30 characters hold.
    /// </summary>
    public const string DoctorVerificationCardViewedAction = "verification.card.viewed";

    /// <summary>One line of the clinic's price list: a treatment and what the clinic charges for it.</summary>
    public const string ProcedureEntity = "clinicProcedure";

    /// <summary>What a role of the clinic is allowed to do. The row is the clinic's matrix, so the entity id is the clinic.</summary>
    public const string RolePermissionEntity = "rolePermission";

    /// <summary>What one member was given on his own, on top of his role. The entity id is the member's user id.</summary>
    public const string MemberPermissionEntity = "memberPermission";

    /// <summary>A permission was set or cleared. The before and after carry the role (or the member) and the key.</summary>
    public const string PermissionChangedAction = "permission.changed";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static ClinicAuditEntry Record(
        Guid clinicId,
        Guid actorUserId,
        string entity,
        Guid entityId,
        string action,
        DateTime now,
        object? before = null,
        object? after = null,
        string? reason = null) =>
        new()
        {
            ClinicId = clinicId,
            ActorUserId = actorUserId,
            Entity = entity,
            EntityId = entityId,
            Action = action,
            BeforeJson = before is null ? null : JsonSerializer.Serialize(before, Json),
            AfterJson = after is null ? null : JsonSerializer.Serialize(after, Json),
            Reason = reason,
            CreatedAt = now,
        };
}
