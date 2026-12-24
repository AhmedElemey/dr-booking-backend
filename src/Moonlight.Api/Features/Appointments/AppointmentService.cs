using System.Diagnostics;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.ClinicSettings;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Holidays;
using Moonlight.Api.Features.Leaves;
using Moonlight.Api.Features.Notifications;
using Moonlight.Api.Features.PatientBlocks;
using Moonlight.Api.Features.Payments;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Features.Promotions;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Features.WaitingList;
using Moonlight.Api.Infrastructure;

using Npgsql;

namespace Moonlight.Api.Features.Appointments;

// Booking, rescheduling and the appointment status machine (spec section 3).
// Double-booking is prevented by the conditional `UPDATE slots ... WHERE status = 'Open'` inside one transaction;
// the unique partial index on appointments(slot_id) is the backstop.
public sealed class AppointmentService(
    MoonlightDbContext db,
    CurrentUser current,
    DashboardScope scope,
    AppointmentMapper mapper,
    INotificationService notifications,
    FeatureService features,
    PermissionService permissions,
    HolidayService holidays,
    WaitingListService waitingList,
    CouponService coupons,
    PaymentService payments,
    TimeProvider clock,
    IOptions<BookingOptions> bookingOptions,
    ILogger<AppointmentService> logger)
{
    private const string ActiveSlotIndex = "ux_appointments_active_slot";

    // A list that takes longer than this is worth a line in the log, whether the time went to the count or the page.
    private const double SlowListMilliseconds = 2000;

    private BookingOptions Booking => bookingOptions.Value;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    // ---- Patient ----------------------------------------------------------------------------------------------

    public async Task<AppointmentDto> PatientBookAsync(BookAppointmentDto request, CancellationToken ct)
    {
        // The clinic's day list is names, and sign-in creates the account with a phone only: a booking from an account
        // with no name reaches the desk as "No name". The name comes first, from the profile the app already opens. A
        // booking for a family member carries that member's own name, so it needs nothing here.
        if (request.FamilyMemberId is null && !await HasNameAsync(ct))
        {
            throw new ApiException(ErrorCodes.PatientNameRequired, extensions: new Dictionary<string, object?> { ["field"] = "fullName" });
        }

        var slotId = RequireSlotId(request.SlotId);
        ValidateNote(request.PatientNote);
        var slot = await FindBookableSlotAsync(slotId, patient: true, ct);
        // Every feature check below answers for the clinic of this slot (the platform admin may override switches per clinic).
        using var clinicScope = features.UseClinic(slot.ClinicId);
        // A clinic that blocks this account takes no new booking from it, here or through the desk, and a booking for a
        // family member is the same account. The answer is the one generic refusal, so it never says why.
        if (features.IsEnabled(FeatureKeys.PatientBlock) && await PatientBlockGuard.IsBlockedAsync(db, slot.ClinicId, current.Id, ct))
        {
            throw new ApiException(ErrorCodes.BookingUnavailable);
        }

        await EnsureClinicOpenAsync(slot, ct);
        await EnsureDoctorNotOnLeaveAsync(slot, ct);
        var service = await ValidateServiceAsync(request.ServiceId, slot.DoctorId, ct);
        var extras = await BuildExtrasAsync(slot, service, current.Id, request, ct);

        // Pending only exists while the clinic has the manualReview switch on; otherwise a booking is Confirmed at once.
        var requiresApproval = features.IsEnabled(FeatureKeys.ManualReview);
        var appointment = await CreateAsync(
            slot, current.Id, request.ServiceId, request.PatientNote, createdBy: current.Id, enforceLimits: true, extras, ct, requiresApproval);
        await waitingList.MarkBookedAsync(current.Id, extras.FamilyMemberId, slot.DoctorId, slot.StartsAt, ct);
        if (requiresApproval)
        {
            await notifications.AppointmentReceivedAsync(appointment.Id, ct);
        }
        else
        {
            await notifications.AppointmentConfirmedAsync(appointment.Id, ct);
        }

        return await GetPatientAsync(appointment.Id, ct);
    }

    public async Task<PagedResult<AppointmentDto>> PatientListAsync(string? scopeName, AppointmentStatus? status, PageRequest page, CancellationToken ct)
    {
        var upcoming = scopeName is null || scopeName.Equals("upcoming", StringComparison.OrdinalIgnoreCase);
        if (!upcoming && !scopeName!.Equals("past", StringComparison.OrdinalIgnoreCase))
        {
            throw ApiException.Validation("scope", "scope must be 'upcoming' or 'past'.");
        }

        ValidateStatus(status);
        var userId = current.Id;
        var now = Now;
        var query = AppointmentMapper.WithDetails(db.Appointments.AsNoTracking()).Where(a => a.PatientUserId == userId);
        // A status composes with the scope rather than replacing it, so the caller can ask for one status inside one side
        // of the history. Asking for a status the scope cannot hold (Cancelled among upcoming) answers empty, which is
        // what a filter means; it is not the scope's job to guess what the caller wanted.
        if (status is { } wanted)
        {
            query = query.Where(a => a.Status == wanted);
        }

        query = upcoming
            ? query.Where(a => (a.Status == AppointmentStatus.Confirmed || a.Status == AppointmentStatus.Pending) && a.Slot!.StartsAt >= now)
            : query.Where(a => (a.Status != AppointmentStatus.Confirmed && a.Status != AppointmentStatus.Pending) || a.Slot!.StartsAt < now);
        var ordered = upcoming
            ? query.OrderBy(a => a.Slot!.StartsAt).ThenBy(a => a.Id)
            : query.OrderByDescending(a => a.Slot!.StartsAt).ThenBy(a => a.Id);
        // A patient books at several clinics, so each row answers for its own clinic's switches.
        return await ordered.ToPagedAsync(
            page,
            rows => Task.FromResult<IReadOnlyList<AppointmentDto>>(rows.Select(a =>
            {
                using var clinicScope = features.UseClinic(a.Slot!.ClinicId);
                return mapper.ToPatientDto(a);
            }).ToList()),
            ct);
    }

    public async Task<AppointmentDto> GetPatientAsync(Guid id, CancellationToken ct)
    {
        var userId = current.Id;
        var appointment = await AppointmentMapper.WithDetails(db.Appointments.AsNoTracking())
            .FirstOrDefaultAsync(a => a.Id == id && a.PatientUserId == userId, ct) ?? throw ApiException.NotFound();
        using var clinicScope = features.UseClinic(appointment.Slot!.ClinicId);
        var position = features.IsEnabled(FeatureKeys.LiveQueue) ? await PatientQueuePositionAsync(appointment, ct) : null;
        return mapper.ToPatientDto(appointment, position);
    }

    public async Task<AppointmentDto> PatientCancelAsync(Guid id, string? reason, CancellationToken ct)
    {
        ValidateReason(reason);
        var userId = current.Id;
        var appointment = await db.Appointments.FirstOrDefaultAsync(a => a.Id == id && a.PatientUserId == userId, ct)
            ?? throw ApiException.NotFound();
        var slot = await db.Slots.FirstAsync(s => s.Id == appointment.SlotId, ct);
        using var clinicScope = features.UseClinic(slot.ClinicId);
        // patientSelfService is a clinic switch: the appointment's clinic decides, not the deployment-wide default.
        features.Require(FeatureKeys.PatientSelfService);
        if (appointment.Status == AppointmentStatus.Pending)
        {
            // The clinic has not confirmed yet, so a pending booking cancels freely, without the cancel window.
            await CancelAsync(appointment, slot, CancelledBy.Patient, reason, ct);
            return await GetPatientAsync(id, ct);
        }

        EnsureConfirmed(appointment);
        if (!AppointmentRules.IsInsidePatientWindow(Now, slot.StartsAt, TimeSpan.FromHours(Booking.PatientCancelWindowHours)))
        {
            throw new ApiException(ErrorCodes.CancelWindowPassed);
        }

        await CancelAsync(appointment, slot, CancelledBy.Patient, reason, ct);
        return await GetPatientAsync(id, ct);
    }

    public async Task<AppointmentDto> PatientRescheduleAsync(Guid id, RescheduleAppointmentDto request, CancellationToken ct)
    {
        var targetId = RequireSlotId(request.SlotId);
        var userId = current.Id;
        var appointment = await db.Appointments.FirstOrDefaultAsync(a => a.Id == id && a.PatientUserId == userId, ct)
            ?? throw ApiException.NotFound();
        EnsureReschedulable(appointment);
        var oldSlot = await db.Slots.FirstAsync(s => s.Id == appointment.SlotId, ct);
        using var clinicScope = features.UseClinic(oldSlot.ClinicId);
        // A blocked account does not move its booking either: the block covers the visit it already has, not only the
        // next one (Ahmed, Dec 21, 2026, which reverses the earlier answer that a reschedule stays allowed). The refusal
        // is the booking's own generic code, so nothing here tells the patient the clinic blocked them.
        if (features.IsEnabled(FeatureKeys.PatientBlock, oldSlot.ClinicId) && await PatientBlockGuard.IsBlockedAsync(db, oldSlot.ClinicId, userId, ct))
        {
            throw new ApiException(ErrorCodes.BookingUnavailable);
        }

        // patientSelfService is a clinic switch: the appointment's clinic decides, not the deployment-wide default.
        features.Require(FeatureKeys.PatientSelfService);
        if (!AppointmentRules.IsInsidePatientWindow(Now, oldSlot.StartsAt, TimeSpan.FromHours(Booking.PatientCancelWindowHours)))
        {
            throw new ApiException(ErrorCodes.CancelWindowPassed);
        }

        await RescheduleAsync(appointment, oldSlot, targetId, patient: true, ct);
        await NotifyAfterRescheduleAsync(appointment, ct);
        return await GetPatientAsync(id, ct);
    }

    // ---- Dashboard (Doctor / ClinicStaff) -------------------------------------------------------------------------

    public async Task<PagedResult<DashboardAppointmentDto>> DashboardListAsync(
        Guid? doctorId, AppointmentStatus? status, DateOnly? from, DateOnly? to, PageRequest page, CancellationToken ct)
    {
        ValidateStatus(status);
        var query = scope.Appointments().AsNoTracking();
        if (doctorId is { } doctor)
        {
            if (!await scope.Doctors().AnyAsync(d => d.Id == doctor, ct))
            {
                throw ApiException.NotFound();
            }

            query = query.Where(a => a.Slot!.DoctorId == doctor);
        }

        if (status is { } s)
        {
            query = query.Where(a => a.Status == s);
        }

        // The agenda opens on one day. A caller that sends no range used to get every visit the clinic ever had, which is
        // the read that took seconds on the free plan (Ahmed, Dec 20, 2026: the default range is one day, not a week).
        if (from is null && to is null)
        {
            var todayZone = ClinicTime.FindZone((await scope.RequireClinicAsync(ct)).Timezone);
            var today = ClinicTime.LocalDate(Now, todayZone);
            from = today;
            to = today;
        }

        if (from is not null || to is not null)
        {
            if (from is { } f && to is { } t && t < f)
            {
                // The slots and the reports already refuse this; an empty page read as "a day with no visits".
                throw ApiException.Validation("to", "The date range must be between 1 and 366 days.");
            }

            var zone = ClinicTime.FindZone((await scope.RequireClinicAsync(ct)).Timezone);
            if (from is { } fromDate)
            {
                var start = ClinicTime.StartOfDayUtc(fromDate, zone);
                query = query.Where(a => a.Slot!.StartsAt >= start);
            }

            if (to is { } toDate)
            {
                var end = ClinicTime.StartOfDayUtc(toDate.AddDays(1), zone);
                query = query.Where(a => a.Slot!.StartsAt < end);
            }
        }

        var ordered = query.OrderBy(a => a.Slot!.StartsAt).ThenBy(a => a.Id);
        // The agenda was reported as a 500 after thirty seconds. Until its plan is read, the two halves are timed apart and
        // written to the log, so the deployed instance says which one is slow, with the filters that were asked for.
        var pageStarted = Stopwatch.GetTimestamp();
        // The page is read as columns, not as a visit graph, and the payments of those visits in one more pass: the old
        // shape pulled every column of eight tables, four statements a request (Ahmed, Dec 20, 2026).
        var rows = await AppointmentMapper.ToDashboardRows(ordered.Skip(page.Skip).Take(page.PageSize), mapper.English).ToListAsync(ct);
        var payments = await PaymentSnapshotsAsync(rows.Select(r => r.Id).ToList(), ct);
        var blocked = await BlockedPatientsAsync(rows.Select(r => r.PatientId).Distinct().ToList(), ct);
        var pageMs = Stopwatch.GetElapsedTime(pageStarted).TotalMilliseconds;
        // A page that came back with rows, but not a full page, is the last one: there is nothing after it, so the total
        // is where it ends and the count is not asked for at all. An empty page is not that case: it can be a page past
        // the end, where the total is not zero, so it asks for the count like a full one does (Ahmed, Dec 20, 2026).
        var countStarted = Stopwatch.GetTimestamp();
        var total = rows.Count > 0 && rows.Count < page.PageSize ? page.Skip + rows.Count : await CountAsync(query, ct);
        var countMs = Stopwatch.GetElapsedTime(countStarted).TotalMilliseconds;
        if (countMs > SlowListMilliseconds || pageMs > SlowListMilliseconds)
        {
            logger.LogWarning(
                "The dashboard appointments list was slow: count {CountMs} ms, page {PageMs} ms (page {Page} of {PageSize}, doctor {DoctorId}, status {Status}, {From}..{To}).",
                Math.Round(countMs), Math.Round(pageMs), page.Page, page.PageSize, doctorId, status, from, to);
        }

        // F1: the number is a permission of its own. The row still carries it, because an anonymous patient is told
        // apart by it; the answer to this caller does not.
        var phoneVisible = await PatientPhoneVisibleAsync(ct);
        return new PagedResult<DashboardAppointmentDto>(
            rows.Select(r => mapper.ToDashboardDto(r, payments.GetValueOrDefault(r.Id, AppointmentPayments.None), phoneVisible, blocked.Contains(r.PatientId))).ToList(),
            page.Page,
            page.PageSize,
            total);
    }

    // The total, for the one case that still needs it: a page that came back full, where there may be more after it. It
    // carries exactly the page's own filters, so it reads the same rows the page reads.
    private static Task<int> CountAsync(IQueryable<Appointment> query, CancellationToken ct) => query.CountAsync(ct);

    // The patients on this page the clinic has blocked, in one more query and only while its block switch is on: the
    // agenda marks their rows and never carries the reason, which is the admin's to read (Ahmed, Dec 21, 2026).
    private async Task<HashSet<Guid>> BlockedPatientsAsync(IReadOnlyCollection<Guid> patientIds, CancellationToken ct)
    {
        if (patientIds.Count == 0 || !features.IsEnabled(FeatureKeys.PatientBlock))
        {
            return [];
        }

        return (await db.PatientClinicBlocks.AsNoTracking()
            .Where(b => b.ClinicId == scope.ClinicId && b.IsActive && patientIds.Contains(b.PatientUserId))
            .Select(b => b.PatientUserId)
            .ToListAsync(ct)).ToHashSet();
    }

    // The payment figures of one page of visits, in one round trip: the visits' payments and the allocations that paid
    // them, unioned and added up here rather than in two more statements.
    private async Task<Dictionary<Guid, AppointmentPayments>> PaymentSnapshotsAsync(List<Guid> appointmentIds, CancellationToken ct)
    {
        var snapshots = new Dictionary<Guid, AppointmentPayments>();
        if (appointmentIds.Count == 0)
        {
            return snapshots;
        }

        // The two reads as one set operation, projected before the union so the database can carry it: the payments of
        // these visits, and the allocations that paid them.
        var figures = await db.Payments.AsNoTracking()
            .Where(p => p.AppointmentId != null && appointmentIds.Contains(p.AppointmentId.Value))
            .Select(p => new { AppointmentId = p.AppointmentId!.Value, Kind = (PaymentKind?)p.Kind, p.Status, Amount = p.AmountEgp, Allocated = 0m })
            .Concat(db.PaymentAllocations.AsNoTracking()
                .Where(x => x.AppointmentId != null && appointmentIds.Contains(x.AppointmentId.Value))
                .Select(x => new { AppointmentId = x.AppointmentId!.Value, Kind = (PaymentKind?)null, x.Payment!.Status, Amount = 0m, Allocated = x.AmountEgp }))
            .ToListAsync(ct);

        // Every visit that has either kind of row: a visit covered by a desk payment has an allocation and no payment of
        // its own, and reading only the visits with payments would report it unpaid (Ahmed, Dec 20, 2026).
        foreach (var appointmentId in appointmentIds)
        {
            var rows = figures.Where(f => f.AppointmentId == appointmentId).ToList();
            var own = rows.Where(f => f.Kind is not null).ToList();
            var live = own.Where(f => f.Status is PaymentStatus.Paid or PaymentStatus.Refunding).ToList();
            var deposits = live.Where(f => f.Kind == PaymentKind.Deposit).ToList();
            snapshots[appointmentId] = new AppointmentPayments(
                live.Count,
                deposits.Count,
                deposits.Sum(f => f.Amount),
                rows.Where(f => f.Kind is null && f.Status is PaymentStatus.Paid or PaymentStatus.Refunding).Sum(f => f.Allocated),
                own.Any(f => f.Status == PaymentStatus.Pending),
                own.Any(f => f.Status == PaymentStatus.Refunded));
        }

        return snapshots;
    }

    // Who may read a patient's number: the clinic's own permission, resolved for this caller in this clinic.
    private Task<bool> PatientPhoneVisibleAsync(CancellationToken ct) => permissions.HasAsync(PermissionKeys.PatientsPhone, ct);

    public async Task<DashboardAppointmentDto> GetDashboardAsync(Guid id, CancellationToken ct)
    {
        var appointment = await AppointmentMapper.WithDetails(scope.Appointments().AsNoTracking())
            .FirstOrDefaultAsync(a => a.Id == id, ct) ?? throw ApiException.NotFound();
        return mapper.ToDashboardDto(appointment, await PatientPhoneVisibleAsync(ct));
    }

    public async Task<DashboardAppointmentDto> DashboardBookAsync(DashboardBookAppointmentDto request, CancellationToken ct)
    {
        var slotId = RequireSlotId(request.SlotId);
        var phone = PhoneNumber.Normalize(request.PatientPhone, "patientPhone");
        new ValidationErrors().RequireText(request.PatientName, "patientName", 200).ThrowIfAny();
        ValidateNote(request.PatientNote);

        var slot = await FindBookableSlotAsync(slotId, patient: false, ct);
        using var clinicScope = features.UseClinic(slot.ClinicId);
        await EnsureClinicOpenAsync(slot, ct);
        await EnsureDoctorNotOnLeaveAsync(slot, ct);
        var service = await ValidateServiceAsync(request.ServiceId, slot.DoctorId, ct);
        var patient = await FindOrCreatePatientAsync(phone, request.PatientName!.Trim(), ct);
        // The desk books for the patient, so the block is on the patient's account: it refuses here with its own code, which
        // tells reception the patient is blocked without saying why (Ahmed, Dec 21, 2026).
        if (features.IsEnabled(FeatureKeys.PatientBlock) && await PatientBlockGuard.IsBlockedAsync(db, slot.ClinicId, patient.Id, ct))
        {
            throw new ApiException(ErrorCodes.PatientBlockedAtClinic);
        }
        var extras = await BuildExtrasAsync(slot, service, patient.Id, new BookAppointmentDto(slotId, request.ServiceId, request.PatientNote, null, request.Insurance, null, request.Mode, request.ReferralSource), ct);

        var appointment = await CreateAsync(
            slot, patient.Id, request.ServiceId, request.PatientNote, createdBy: current.Id, enforceLimits: false, extras, ct);
        await notifications.AppointmentConfirmedAsync(appointment.Id, ct);
        return await GetDashboardAsync(appointment.Id, ct);
    }

    public async Task<DashboardAppointmentDto> DashboardRescheduleAsync(Guid id, RescheduleAppointmentDto request, CancellationToken ct)
    {
        var targetId = RequireSlotId(request.SlotId);
        var appointment = await LoadScopedAsync(id, ct);
        EnsureReschedulable(appointment);
        var oldSlot = await db.Slots.FirstAsync(s => s.Id == appointment.SlotId, ct);
        // The clinic may still move a blocked account's visit: the block stops the patient booking for himself, not the
        // clinic deciding what happens to a visit it already has (Ahmed, Dec 21, 2026).
        await RescheduleAsync(appointment, oldSlot, targetId, patient: false, ct);
        await NotifyAfterRescheduleAsync(appointment, ct);
        return await GetDashboardAsync(id, ct);
    }

    public async Task<DashboardAppointmentDto> DashboardCancelAsync(Guid id, string? reason, CancellationToken ct)
    {
        ValidateReason(reason);
        var appointment = await LoadScopedAsync(id, ct);
        // A checked-in visit can still be cancelled until the slot starts (a mistaken check-in must not trap the booking).
        if (appointment.Status != AppointmentStatus.CheckedIn)
        {
            EnsureConfirmed(appointment);
        }

        var slot = await db.Slots.FirstAsync(s => s.Id == appointment.SlotId, ct);
        if (!AppointmentRules.CanClinicCancel(Now, slot.StartsAt))
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                "The visit has already started; mark it completed or no-show instead.",
                "الزيارة بدأت بالفعل. سجّلها كمكتملة أو لم يحضر بدلًا من ذلك.");
        }

        await CancelAsync(appointment, slot, CancelledBy.Clinic, reason, ct);
        await notifications.AppointmentCancelledByClinicAsync(id, ct);
        return await GetDashboardAsync(id, ct);
    }

    /// <summary>Approve a Pending booking. The patient is notified that the visit is confirmed.</summary>
    public async Task<DashboardAppointmentDto> DashboardApproveAsync(Guid id, CancellationToken ct)
    {
        var appointment = await LoadScopedAsync(id, ct);
        if (appointment.Status != AppointmentStatus.Pending)
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                $"The appointment is already {appointment.Status}.",
                $"حالة الموعد بالفعل: {appointment.Status.InArabic()}.");
        }

        appointment.Status = AppointmentStatus.Confirmed;
        appointment.UpdatedAt = Now;
        await SaveTransitionAsync(ct);
        await notifications.AppointmentConfirmedAsync(id, ct);
        return await GetDashboardAsync(id, ct);
    }

    /// <summary>Reject a Pending booking: the appointment is cancelled (cancelledBy = Clinic), the slot is freed and the patient is notified.</summary>
    public async Task<DashboardAppointmentDto> DashboardRejectAsync(Guid id, string? reason, CancellationToken ct)
    {
        ValidateReason(reason);
        var appointment = await LoadScopedAsync(id, ct);
        if (appointment.Status != AppointmentStatus.Pending)
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                $"The appointment is already {appointment.Status}.",
                $"حالة الموعد بالفعل: {appointment.Status.InArabic()}.");
        }

        var slot = await db.Slots.FirstAsync(s => s.Id == appointment.SlotId, ct);
        await CancelAsync(appointment, slot, CancelledBy.Clinic, reason, ct);
        // The request was never confirmed, so the patient hears that the clinic did not take it, not that an appointment
        // was cancelled (Ahmed, Dec 21, 2026).
        await notifications.AppointmentDeclinedAsync(id, ct);
        return await GetDashboardAsync(id, ct);
    }

    public const int MinFollowUpDays = 1;
    public const int MaxFollowUpDays = 365;

    /// <summary>
    /// Marks a visit Completed. The body is optional and may carry the doctor's follow-up in days: the due date is a
    /// clinic-local date, not an instant, so a visit closed at 00:30 in Cairo is due fourteen Cairo days out whatever the
    /// server's clock is set to. A call with no follow-up is today's call and works with the switch off; a call that
    /// carries one answers FEATURE_DISABLED until the clinic turns followUpVisits on (F4.1).
    /// </summary>
    public async Task<DashboardAppointmentDto> CompleteAsync(Guid id, CompleteAppointmentDto? request, CancellationToken ct)
    {
        var days = request?.FollowUpDays;
        if (days is not { } value)
        {
            return await CloseOutAsync(id, AppointmentStatus.Completed, [AppointmentStatus.Confirmed, AppointmentStatus.CheckedIn, AppointmentStatus.InProgress], ct);
        }

        if (value is < MinFollowUpDays or > MaxFollowUpDays)
        {
            throw ApiException.Validation("followUpDays", $"followUpDays must be between {MinFollowUpDays} and {MaxFollowUpDays}.");
        }

        // The switch and the clinic's own timezone, read from the visit's clinic: the same scope answers 404 for another
        // clinic's visit, so the two cannot disagree about which clinic this is.
        var visit = await scope.Appointments().AsNoTracking()
            .Where(a => a.Id == id)
            .Select(a => new { a.ClinicId, a.Slot!.Doctor!.Clinic!.Timezone })
            .FirstOrDefaultAsync(ct) ?? throw ApiException.NotFound();
        features.Require(FeatureKeys.FollowUpVisits, visit.ClinicId);

        var dueOn = ClinicTime.LocalDate(Now, ClinicTime.FindZone(visit.Timezone)).AddDays(value);
        return await CloseOutAsync(
            id,
            AppointmentStatus.Completed,
            [AppointmentStatus.Confirmed, AppointmentStatus.CheckedIn, AppointmentStatus.InProgress],
            ct,
            appointment =>
            {
                appointment.FollowUpDays = value;
                appointment.FollowUpOn = dueOn;
            });
    }

    /// <summary>
    /// Closes a visit as a no-show, keeping the desk's reason when it sends one: a picklist code plus the desk's own
    /// words. The reason is optional, so a client that sends nothing still closes the visit as it did before.
    /// </summary>
    public Task<DashboardAppointmentDto> NoShowAsync(Guid id, NoShowRequestDto? request, CancellationToken ct)
    {
        var reason = ParseNoShowReason(request?.Reason);
        var note = CleanNoShowNote(request?.Note);
        return CloseOutAsync(
            id,
            AppointmentStatus.NoShow,
            [AppointmentStatus.Confirmed, AppointmentStatus.CheckedIn],
            ct,
            appointment =>
            {
                appointment.NoShowReason = reason;
                appointment.NoShowNote = note;
            });
    }

    // ---- Live queue (feature liveQueue) ---------------------------------------------------------------------------

    // The desk opens a visit on the day of the appointment, and no more than an hour before its slot: earlier than that
    // the patient has not set out, and a visit opened days early is a mistake the queue then carries. Both opening the
    // visit and starting it answer the same refusal, so the desk reads one sentence for one rule.
    private async Task EnsureVisitOpenAsync(Slot slot, CancellationToken ct)
    {
        var zone = ClinicTime.FindZone((await scope.RequireClinicAsync(ct)).Timezone);
        var sameDay = ClinicTime.LocalDate(Now, zone) == ClinicTime.LocalDate(slot.StartsAt, zone);
        if (!sameDay || Now < slot.StartsAt.AddHours(-1))
        {
            throw new ApiException(ErrorCodes.VisitNotOpen);
        }
    }

    public async Task<DashboardAppointmentDto> CheckInAsync(Guid id, CancellationToken ct)
    {
        var appointment = await LoadScopedAsync(id, ct);
        if (appointment.Status != AppointmentStatus.Confirmed)
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                $"The appointment is already {appointment.Status}.",
                $"حالة الموعد بالفعل: {appointment.Status.InArabic()}.");
        }

        var slot = await db.Slots.FirstAsync(s => s.Id == appointment.SlotId, ct);
        await EnsureVisitOpenAsync(slot, ct);

        appointment.Status = AppointmentStatus.CheckedIn;
        appointment.CheckedInAt = Now;
        appointment.UpdatedAt = Now;
        await SaveTransitionAsync(ct);
        return await GetDashboardAsync(id, ct);
    }

    public async Task<DashboardAppointmentDto> StartAsync(Guid id, CancellationToken ct)
    {
        var appointment = await LoadScopedAsync(id, ct);
        if (appointment.Status != AppointmentStatus.CheckedIn)
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                appointment.Status == AppointmentStatus.Confirmed ? "Check the patient in first." : $"The appointment is already {appointment.Status}.",
                appointment.Status == AppointmentStatus.Confirmed ? "سجّل وصول المريض أولًا." : $"حالة الموعد بالفعل: {appointment.Status.InArabic()}.");
        }

        var slot = await db.Slots.FirstAsync(s => s.Id == appointment.SlotId, ct);
        await EnsureVisitOpenAsync(slot, ct);
        // Only a visit that is in progress today blocks the doctor; an InProgress row left over from an earlier day does not.
        var zone = ClinicTime.FindZone((await scope.RequireClinicAsync(ct)).Timezone);
        var today = ClinicTime.LocalDate(Now, zone);
        var dayStart = ClinicTime.StartOfDayUtc(today, zone);
        var dayEnd = ClinicTime.StartOfDayUtc(today.AddDays(1), zone);
        var doctorBusy = await db.Appointments.AnyAsync(
            a => a.Id != id && a.Status == AppointmentStatus.InProgress && a.Slot!.DoctorId == slot.DoctorId &&
                 a.Slot.StartsAt >= dayStart && a.Slot.StartsAt < dayEnd, ct);
        if (doctorBusy)
        {
            throw new ApiException(ErrorCodes.InvalidTransition, "Another patient is with the doctor now.", "مريض آخر عند الطبيب الآن.");
        }

        appointment.Status = AppointmentStatus.InProgress;
        appointment.StartedAt = Now;
        appointment.UpdatedAt = Now;
        await SaveTransitionAsync(ct);
        return await GetDashboardAsync(id, ct);
    }

    // Today's queue in scope (doctor: own; staff: whole clinic), ordered: with the doctor, then checked-in by arrival, then upcoming.
    public async Task<IReadOnlyList<DashboardQueueEntryDto>> QueueAsync(Guid? doctorId, CancellationToken ct)
    {
        var zone = ClinicTime.FindZone((await scope.RequireClinicAsync(ct)).Timezone);
        var today = ClinicTime.LocalDate(Now, zone);
        var dayStart = ClinicTime.StartOfDayUtc(today, zone);
        var dayEnd = ClinicTime.StartOfDayUtc(today.AddDays(1), zone);
        // A Confirmed visit stays in the queue after its slot time passes: a late patient is still expected until staff mark a no-show.
        var query = scope.Appointments().AsNoTracking()
            .Where(a => a.Slot!.StartsAt >= dayStart && a.Slot!.StartsAt < dayEnd)
            .Where(a => a.Status == AppointmentStatus.InProgress || a.Status == AppointmentStatus.CheckedIn || a.Status == AppointmentStatus.Confirmed);
        if (doctorId is { } doctor)
        {
            if (!await scope.Doctors().AnyAsync(d => d.Id == doctor, ct))
            {
                throw ApiException.NotFound();
            }

            query = query.Where(a => a.Slot!.DoctorId == doctor);
        }

        // Read as columns, not as a visit graph: the queue's rows used to be one query carrying every column of eight
        // tables plus the visits' payments and allocations, which multiplies the rows by both collections (Ahmed,
        // Dec 20, 2026: the same check as the agenda).
        var rows = await AppointmentMapper.ToDashboardRows(query, mapper.English).ToListAsync(ct);
        var payments = await PaymentSnapshotsAsync(rows.Select(r => r.Id).ToList(), ct);
        var blocked = await BlockedPatientsAsync(rows.Select(r => r.PatientId).Distinct().ToList(), ct);
        var ordered = rows
            .OrderBy(a => a.Status == AppointmentStatus.InProgress ? 0 : a.Status == AppointmentStatus.CheckedIn ? 1 : 2)
            .ThenBy(a => a.Status == AppointmentStatus.InProgress ? a.StartedAt : a.Status == AppointmentStatus.CheckedIn ? a.CheckedInAt : a.StartsAt)
            .ThenBy(a => a.Id)
            .ToList();
        var phoneVisible = await PatientPhoneVisibleAsync(ct);
        return ordered
            .Select((a, i) => new DashboardQueueEntryDto(mapper.ToDashboardDto(a, payments.GetValueOrDefault(a.Id, AppointmentPayments.None), phoneVisible, blocked.Contains(a.PatientId)), i + 1))
            .ToList();
    }

    // How many visits of the same doctor are ahead of this checked-in patient today (null when not queueing).
    private async Task<int?> PatientQueuePositionAsync(Appointment appointment, CancellationToken ct)
    {
        if (appointment.Status != AppointmentStatus.CheckedIn || appointment.CheckedInAt is null)
        {
            return null;
        }

        var zone = ClinicTime.FindZone(appointment.Slot!.Doctor!.Clinic!.Timezone);
        var today = ClinicTime.LocalDate(Now, zone);
        var dayStart = ClinicTime.StartOfDayUtc(today, zone);
        var dayEnd = ClinicTime.StartOfDayUtc(today.AddDays(1), zone);
        var doctorId = appointment.Slot.DoctorId;
        var ahead = await db.Appointments.CountAsync(
            a => a.Slot!.DoctorId == doctorId && a.Slot.StartsAt >= dayStart && a.Slot.StartsAt < dayEnd &&
                 (a.Status == AppointmentStatus.InProgress ||
                  (a.Status == AppointmentStatus.CheckedIn && a.CheckedInAt < appointment.CheckedInAt)),
            ct);
        return ahead + 1;
    }

    /// <summary>How long after closing a visit the staff may correct a mistaken Completed/NoShow.</summary>
    private static readonly TimeSpan CorrectionWindow = TimeSpan.FromHours(24);

    /// <summary>
    /// Corrects a mistaken terminal status (Completed &lt;-&gt; NoShow) within 24 hours of closing the visit.
    /// Only a clinic admin or the visit's own doctor may correct. Every correction is audit-logged and a corrected
    /// no-show drops out of the patient's no-show count. Money is settled by hand, so a visit that still holds a
    /// payment cannot become a no-show: the payment is refunded first, and only then is the visit corrected.
    /// </summary>
    public async Task<DashboardAppointmentDto> CorrectStatusAsync(Guid id, CorrectStatusDto request, CancellationToken ct)
    {
        if (!Enum.TryParse<AppointmentStatus>(request.ToStatus, ignoreCase: true, out var to) || to is not (AppointmentStatus.Completed or AppointmentStatus.NoShow))
        {
            throw ApiException.Validation(nameof(request.ToStatus), "A correction target must be Completed or NoShow.");
        }

        ValidateReason(request.Reason);
        var appointment = await LoadScopedAsync(id, ct);
        await EnsureMayCorrectAsync(ct);
        var from = appointment.Status;
        if (from == to || from is not (AppointmentStatus.Completed or AppointmentStatus.NoShow))
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                "Only a completed or no-show visit can be corrected.",
                "يمكن تصحيح الزيارة المكتملة أو التي لم يحضر فيها المريض فقط.");
        }

        // The window runs from when the visit was closed (rows closed before ClosedAt existed fall back to their last update).
        var closedAt = appointment.ClosedAt ?? appointment.CompletedAt ?? appointment.UpdatedAt;
        if (Now - closedAt > CorrectionWindow)
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                "Status corrections are allowed within 24 hours of closing the visit.",
                "يمكن تصحيح الحالة خلال 24 ساعة من إغلاق الزيارة.");
        }

        // A visit that becomes a no-show must not leave the clinic holding money for it with nothing recording a
        // decision (Ahmed, Dec 20, 2026). The refund comes first, then the correction; the other direction, back to
        // Completed, needs no refund and is not blocked here.
        if (to == AppointmentStatus.NoShow)
        {
            await EnsureNoMoneyHeldAsync(appointment, ct);
        }

        appointment.Status = to;
        appointment.CompletedAt = to == AppointmentStatus.Completed ? Now : null;
        appointment.UpdatedAt = Now;
        if (to == AppointmentStatus.NoShow)
        {
            // A visit the patient never came to has no follow-up: the date the doctor set when he closed it as Completed
            // would otherwise stay on a no-show, and the desk would call a patient back for a visit that did not happen
            // (F4.1).
            appointment.FollowUpDays = null;
            appointment.FollowUpOn = null;
        }

        db.AppointmentStatusCorrections.Add(new AppointmentStatusCorrection
        {
            ClinicId = appointment.ClinicId,
            AppointmentId = appointment.Id,
            ChangedByUserId = current.Id,
            FromStatus = from,
            ToStatus = to,
            Reason = string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim(),
            CreatedAt = Now,
        });
        await SaveTransitionAsync(ct);

        // A correction into a no-show feeds the clinic's rule exactly like a no-show recorded at the desk: the count reads
        // every NoShow visit, and the automatic block has to fire on this path too (Ahmed, Dec 21, 2026). The rule runs
        // after the visit is saved, so a rule that cannot write its block never turns the correction into a failure.
        if (to == AppointmentStatus.NoShow)
        {
            await ApplyNoShowRuleAsync(appointment, ct);
        }

        return await GetDashboardAsync(id, ct);
    }

    // Money the clinic still holds for this visit: a payment taken for it, or an allocation of a payment to it, that
    // has not been refunded. A refund in flight counts, because the money has not come back yet.
    private async Task EnsureNoMoneyHeldAsync(Appointment appointment, CancellationToken ct)
    {
        var id = appointment.Id;
        var held = await db.Payments.AsNoTracking()
            .Where(p => p.AppointmentId == id && (p.Status == PaymentStatus.Paid || p.Status == PaymentStatus.Refunding))
            .SumAsync(p => (decimal?)(p.AmountEgp - p.RefundedEgp), ct) ?? 0m;
        held += await db.PaymentAllocations.AsNoTracking()
            .Where(a => a.AppointmentId == id && (a.Payment!.Status == PaymentStatus.Paid || a.Payment.Status == PaymentStatus.Refunding))
            .SumAsync(a => (decimal?)a.AmountEgp, ct) ?? 0m;
        if (held > 0m)
        {
            throw new ApiException(
                ErrorCodes.PaymentStillPaid,
                extensions: new Dictionary<string, object?> { ["amountEgp"] = held });
        }
    }

    /// <summary>The visit's own doctor (visits of other doctors are not visible to them) or a clinic admin; reception is refused with 403.</summary>
    private async Task EnsureMayCorrectAsync(CancellationToken ct)
    {
        if (current.Role == UserRole.Doctor)
        {
            return;
        }

        var userId = current.Id;
        var clinicId = current.ClinicId ?? throw new ApiException(ErrorCodes.Forbidden);
        if (!await db.IsClinicAdminAsync(userId, clinicId, ct))
        {
            throw new ApiException(
                ErrorCodes.Forbidden,
                "Only a clinic admin or the visit's doctor can correct a visit status.",
                "لا يمكن تصحيح حالة الزيارة إلا لمدير العيادة أو طبيب الزيارة.");
        }
    }

    // ---- Core ---------------------------------------------------------------------------------------------------

    private async Task<DashboardAppointmentDto> CloseOutAsync(
        Guid id,
        AppointmentStatus target,
        AppointmentStatus[] from,
        CancellationToken ct,
        Action<Appointment>? apply = null)
    {
        var appointment = await LoadScopedAsync(id, ct);
        if (!from.Contains(appointment.Status))
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                $"The appointment is already {appointment.Status}.",
                $"حالة الموعد بالفعل: {appointment.Status.InArabic()}.");
        }

        var startsAt = await db.Slots.Where(s => s.Id == appointment.SlotId).Select(s => s.StartsAt).FirstAsync(ct);
        // A visit with the doctor already started in the real world, so it can always close out;
        // the clock rule only guards closing from Confirmed or CheckedIn.
        if (appointment.Status != AppointmentStatus.InProgress && !AppointmentRules.CanCloseOut(Now, startsAt))
        {
            throw new ApiException(ErrorCodes.InvalidTransition, "The visit has not started yet.", "الزيارة لم تبدأ بعد.");
        }

        appointment.Status = target;
        appointment.UpdatedAt = Now;
        appointment.ClosedAt = Now;
        if (target == AppointmentStatus.Completed)
        {
            // A visit closed straight from Confirmed never went through the queue, so the arrival and the start would
            // read as never having happened. Closing it is the moment both happened, so both are recorded here; a
            // check-in or a start that really happened keeps its own time, and a no-show records neither.
            appointment.CheckedInAt ??= Now;
            appointment.StartedAt ??= Now;
            appointment.CompletedAt = Now;
        }

        // A no-show carries the desk's reason; every other close-out leaves the two columns alone.
        apply?.Invoke(appointment);

        await SaveTransitionAsync(ct);

        // The clinic's no-show rule runs after the visit is saved, so a rule that cannot write its block never turns the
        // close-out into a failed request.
        if (target == AppointmentStatus.NoShow)
        {
            await ApplyNoShowRuleAsync(appointment, ct);
        }

        return await GetDashboardAsync(id, ct);
    }

    /// <summary>
    /// The clinic's no-show rule: a visit just closed as a no-show can take the account over the limit, and a clinic that
    /// asked for automatic blocking blocks it here, through the same table the manual block writes to, with the rule's own
    /// reason and a clinic audit row. Nothing happens while the no-show switch or the patient block switch is off, when the
    /// count is under the limit, or when the account already has an active block, so a second no-show never writes a second
    /// row or a second audit line.
    /// </summary>
    private async Task ApplyNoShowRuleAsync(Appointment appointment, CancellationToken ct)
    {
        try
        {
            if (!features.IsEnabled(FeatureKeys.NoShowRule, appointment.ClinicId))
            {
                return;
            }

            // A block only means something while the clinic's patient block is on: that switch is what the booking paths
            // read, so the rule writes nothing behind a block nobody enforces (Ahmed, Dec 21, 2026).
            if (!features.IsEnabled(FeatureKeys.PatientBlock, appointment.ClinicId))
            {
                return;
            }

            var clinic = await db.Clinics.AsNoTracking().FirstOrDefaultAsync(c => c.Id == appointment.ClinicId, ct);
            if (clinic is null || !clinic.NoShowAutoBlock)
            {
                return;
            }

            var count = await NoShowRule.CountAsync(db, clinic, appointment.PatientUserId, Now, ct);
            if (count < clinic.NoShowLimit)
            {
                return;
            }

            var block = await db.PatientClinicBlocks
                .FirstOrDefaultAsync(b => b.ClinicId == clinic.Id && b.PatientUserId == appointment.PatientUserId, ct);
            if (block is { IsActive: true })
            {
                return;
            }

            var reason = NoShowRule.Reason(count, clinic.NoShowWindowMonths);
            var now = Now;
            if (block is null)
            {
                db.PatientClinicBlocks.Add(new PatientClinicBlock
                {
                    ClinicId = clinic.Id,
                    PatientUserId = appointment.PatientUserId,
                    Reason = reason,
                    IsActive = true,
                    Source = PatientBlockSource.AutoNoShow,
                    // No person blocked this account: the rule did, and the audit row names who closed the visit.
                    BlockedByUserId = null,
                    BlockedAt = now,
                });
            }
            else
            {
                // The same row takes the new block, exactly like a manual one, and the audit log keeps each round.
                block.Reason = reason;
                block.IsActive = true;
                block.Source = PatientBlockSource.AutoNoShow;
                block.BlockedByUserId = null;
                block.BlockedAt = now;
                block.RevokedByUserId = null;
                block.RevokedAt = null;
                block.RevokeNote = null;
            }

            db.ClinicAuditLog.Add(ClinicAudit.Record(
                clinic.Id,
                current.Id,
                ClinicAudit.PatientBlockEntity,
                appointment.PatientUserId,
                ClinicAudit.PatientBlockAutoAction,
                now,
                after: new { reason, source = PatientBlockSource.AutoNoShow.ToString(), noShows = count, windowMonths = clinic.NoShowWindowMonths },
                reason: reason));
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The no-show rule could not block patient {PatientUserId} at clinic {ClinicId}.", appointment.PatientUserId, appointment.ClinicId);
        }
    }

    // Phase 2 booking details, already validated: ignored fields stay at their defaults.
    private sealed record BookingExtras(
        Guid? FamilyMemberId,
        AppointmentMode Mode,
        Guid? InsuranceProviderId,
        string? InsuranceMemberNumber,
        decimal? Price,
        CouponEvaluation? Coupon,
        string? ReferralSource);

    // A serialization failure or deadlock aborts the whole transaction without saying the slot is gone, so the booking is
    // tried once more on a clean change tracker before it answers 409 SLOT_TAKEN.
    private Task<bool> HasNameAsync(CancellationToken ct) =>
        db.Users.AnyAsync(u => u.Id == current.Id && u.FullName != null && u.FullName.Trim() != "", ct);

    private async Task<Appointment> CreateAsync(
        Slot slot, Guid patientId, Guid? serviceId, string? note, Guid createdBy, bool enforceLimits, BookingExtras extras, CancellationToken ct, bool requiresApproval = false)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                return await CreateOnceAsync(slot, patientId, serviceId, note, createdBy, enforceLimits, extras, ct, requiresApproval);
            }
            catch (Exception ex) when (ex.IsBookingConflict())
            {
                if (attempt == 0 && ex.IsRetryableConflict())
                {
                    logger.LogInformation("Retrying booking of slot {SlotId} once after a retryable database conflict.", slot.Id);
                    db.ChangeTracker.Clear();
                    continue;
                }

                throw SlotTakenByConflict(ex, slot.Id);
            }
        }
    }

    private async Task<Appointment> CreateOnceAsync(
        Slot slot, Guid patientId, Guid? serviceId, string? note, Guid createdBy, bool enforceLimits, BookingExtras extras, CancellationToken ct, bool requiresApproval)
    {
        var now = Now;
        var minStart = enforceLimits ? now.AddMinutes(Booking.MinLeadMinutes) : now;
        await using var tx = await db.Database.BeginTransactionAsync(ct);

        // Serialize one patient's concurrent bookings so the limit checks below cannot be raced.
        await LockPatientAsync(patientId, ct);
        await ReserveSlotAsync(slot.Id, minStart, ct);
        if (enforceLimits)
        {
            await EnforceLimitsAsync(patientId, extras.FamilyMemberId, slot, excludeAppointmentId: null, checkTotal: true, ct);
        }

        var appointment = new Appointment
        {
            ClinicId = slot.ClinicId,
            SlotId = slot.Id,
            PatientUserId = patientId,
            FamilyMemberId = extras.FamilyMemberId,
            Mode = extras.Mode,
            PriceEgp = extras.Price,
            DiscountEgp = extras.Coupon?.DiscountEgp ?? 0m,
            CouponId = extras.Coupon?.Coupon?.Id,
            InsuranceProviderId = extras.InsuranceProviderId,
            InsuranceMemberNumber = extras.InsuranceMemberNumber,
            InsuranceStatus = extras.InsuranceProviderId is null ? null : InsuranceStatus.Pending,
            ReferralSource = extras.ReferralSource,
            ServiceId = serviceId,
            PatientNote = string.IsNullOrWhiteSpace(note) ? null : note.Trim(),
            CreatedByUserId = createdBy,
            Status = requiresApproval ? AppointmentStatus.Pending : AppointmentStatus.Confirmed,
            CreatedAt = now,
            UpdatedAt = now,
        };
        db.Appointments.Add(appointment);
        if (extras.Coupon is { Coupon: { } coupon } evaluation)
        {
            await coupons.RedeemAsync(coupon, appointment.Id, patientId, evaluation.DiscountEgp, ct);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return appointment;
    }

    private async Task RescheduleAsync(Appointment appointment, Slot oldSlot, Guid targetId, bool patient, CancellationToken ct)
    {
        var target = await FindBookableSlotAsync(targetId, patient, ct);
        if (target.DoctorId != oldSlot.DoctorId)
        {
            // A slot of another doctor is a refusal the desk can act on, not a field error: VALIDATION_FAILED only tells it
            // that some field is wrong. 409 keeps it in the slot family the clients already handle on reschedule
            // (Ahmed, Dec 21, 2026).
            throw new ApiException(ErrorCodes.SlotOtherDoctor);
        }

        await EnsureClinicOpenAsync(target, ct);
        await EnsureDoctorNotOnLeaveAsync(target, ct);

        var now = Now;
        var minStart = patient ? now.AddMinutes(Booking.MinLeadMinutes) : now;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        try
        {
            await LockPatientAsync(appointment.PatientUserId, ct);
            await ReserveSlotAsync(targetId, minStart, ct);
            if (patient)
            {
                await EnforceLimitsAsync(appointment.PatientUserId, appointment.FamilyMemberId, target, appointment.Id, checkTotal: false, ct);
            }

            appointment.SlotId = targetId;
            appointment.ReminderSentAt = null;
            appointment.UpdatedAt = now;
            oldSlot.Status = SlotStatus.Open;
            await SaveTransitionAsync(ct);
            await tx.CommitAsync(ct);
        }
        catch (Exception ex) when (ex.IsBookingConflict())
        {
            throw SlotTakenByConflict(ex, targetId);
        }

        await waitingList.NotifySlotsOpenedAsync(oldSlot.DoctorId, [oldSlot.StartsAt], ct);
    }

    private async Task CancelAsync(Appointment appointment, Slot slot, CancelledBy by, string? reason, CancellationToken ct)
    {
        appointment.Status = AppointmentStatus.Cancelled;
        appointment.CancelledBy = by;
        appointment.CancelReason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim();
        appointment.UpdatedAt = Now;
        slot.Status = SlotStatus.Open;

        // The status change and the coupon release commit together; the side effects after it are independent of each other
        // (a failing one is logged and never turns a done cancellation into an error or skips the others).
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await SaveTransitionAsync(ct);
            await coupons.ReleaseAsync(appointment.Id, ct);
            await tx.CommitAsync(ct);
        }

        await payments.RefundOnCancelAsync(appointment.Id, ct);
        try
        {
            await waitingList.NotifySlotsOpenedAsync(slot.DoctorId, [slot.StartsAt], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Waiting-list notification after cancelling appointment {AppointmentId} failed.", appointment.Id);
        }
    }

    // Optimistic concurrency (xmin): of two simultaneous transitions on one appointment, the loser gets INVALID_TRANSITION.
    private async Task SaveTransitionAsync(CancellationToken ct)
    {
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                "The appointment was changed by someone else. Reload and try again.",
                "تم تعديل الموعد من شخص آخر. أعد التحميل وحاول مرة أخرى.");
        }
        catch (DbUpdateException ex) when (ex.IsUniqueViolation(ActiveSlotIndex))
        {
            throw new ApiException(ErrorCodes.SlotTaken);
        }
    }

    // Turns a lost race into the same 409 SLOT_TAKEN the conditional UPDATE produces, and logs the exception type so a
    // conflict that is not really a booking race is visible instead of silent.
    private ApiException SlotTakenByConflict(Exception ex, Guid slotId)
    {
        var pg = ex as PostgresException ?? ex.InnerException as PostgresException;
        logger.LogWarning(
            ex,
            "Booking conflict on slot {SlotId}: {ExceptionType}, SqlState {SqlState}, constraint {ConstraintName}",
            slotId,
            ex.GetType().Name,
            pg?.SqlState,
            pg?.ConstraintName);
        return new ApiException(ErrorCodes.SlotTaken);
    }

    private async Task ReserveSlotAsync(Guid slotId, DateTime minStart, CancellationToken ct)
    {
        var updated = await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE slots SET status = 'Reserved' WHERE id = {slotId} AND status = 'Open' AND starts_at >= {minStart}", ct);
        if (updated == 1)
        {
            return;
        }

        // The UPDATE refuses a slot whose time has passed as well as one somebody else holds, and those are two different
        // things to the desk: a passed time is answered SLOT_IN_PAST, so it goes looking for a later slot instead of for
        // whoever took this one (Ahmed, Dec 21, 2026). The start time is read before the status, so a slot that is both past
        // and taken still answers SLOT_IN_PAST: nothing can be booked there, and the time is the part the desk acts on.
        var slot = await db.Slots.AsNoTracking()
            .Where(s => s.Id == slotId)
            .Select(s => new { s.Status, s.StartsAt })
            .FirstOrDefaultAsync(ct);
        if (slot is null)
        {
            throw ApiException.NotFound();
        }

        if (slot.StartsAt <= Now)
        {
            throw new ApiException(ErrorCodes.SlotInPast);
        }

        throw slot.Status switch
        {
            SlotStatus.Open => new ApiException(ErrorCodes.SlotUnavailable),
            _ => new ApiException(ErrorCodes.SlotTaken),
        };
    }

    private Task LockPatientAsync(Guid patientId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({patientId.ToString()}, 0))", ct);

    // Limits count per person: the account owner (familyMemberId null) and each family member have their own.
    private async Task EnforceLimitsAsync(Guid patientId, Guid? familyMemberId, Slot slot, Guid? excludeAppointmentId, bool checkTotal, CancellationToken ct)
    {
        var now = Now;
        // Pending bookings count too: they hold the slot and are expected to be confirmed by the clinic.
        var active = db.Appointments.Where(a =>
            a.PatientUserId == patientId && a.FamilyMemberId == familyMemberId &&
            (a.Status == AppointmentStatus.Confirmed || a.Status == AppointmentStatus.Pending));
        if (excludeAppointmentId is { } excluded)
        {
            active = active.Where(a => a.Id != excluded);
        }

        // The caps count the account, not one person: a family's bookings share the three of a clinic and the six of the
        // platform. Family rows carry the account's own user id, and the clinic filter is off so the platform cap sees
        // every clinic even inside a request that is scoped to one.
        var account = db.Appointments.IgnoreQueryFilters().Where(a =>
            a.PatientUserId == patientId &&
            (a.Status == AppointmentStatus.Confirmed || a.Status == AppointmentStatus.Pending));
        if (excludeAppointmentId is { } excludedFromAccount)
        {
            account = account.Where(a => a.Id != excludedFromAccount);
        }

        var upcoming = account.Where(a => a.Slot!.StartsAt > now);
        if (await upcoming.CountAsync(a => a.ClinicId == slot.ClinicId, ct) >= Booking.MaxUpcomingPerClinic)
        {
            throw ApiException.BookingLimit("clinicLimit");
        }

        if (checkTotal && await upcoming.CountAsync(ct) >= Booking.MaxUpcomingPerAccount)
        {
            throw ApiException.BookingLimit("accountLimit");
        }

        var clinicTimezone = await db.Doctors.Where(d => d.Id == slot.DoctorId).Select(d => d.Clinic!.Timezone).FirstAsync(ct);
        var zone = ClinicTime.FindZone(clinicTimezone);
        var day = ClinicTime.LocalDate(slot.StartsAt, zone);
        var (start, end) = ClinicTime.DayRangeUtc(day, day, zone);
        var sameDay = await active.AnyAsync(a => a.Slot!.DoctorId == slot.DoctorId && a.Slot.StartsAt >= start && a.Slot.StartsAt < end, ct);
        if (sameDay)
        {
            throw ApiException.BookingLimit("sameDoctorDay");
        }
    }

    // Loads the slot the caller wants to book; slots outside the caller's visibility do not exist (404).
    private async Task<Slot> FindBookableSlotAsync(Guid slotId, bool patient, CancellationToken ct)
    {
        IQueryable<Slot> query = patient
            ? db.Slots.Where(s => s.Doctor!.IsPublished && s.Doctor.Clinic!.IsActive && s.Doctor.User!.IsActive)
            : scope.Slots();
        return await query.AsNoTracking().FirstOrDefaultAsync(s => s.Id == slotId, ct) ?? throw ApiException.NotFound();
    }

    private async Task<Service?> ValidateServiceAsync(Guid? serviceId, Guid doctorId, CancellationToken ct)
    {
        if (serviceId is not { } id)
        {
            return null;
        }

        return await db.Services.AsNoTracking().FirstOrDefaultAsync(s => s.Id == id && s.DoctorId == doctorId && s.IsActive, ct)
            ?? throw ApiException.Validation("serviceId", "The service does not exist for this doctor.");
    }

    // Clinic holidays close the doctor's calendar (holidayCalendar feature): booking into one is CLINIC_CLOSED.
    // The switch is asked for the slot's own clinic, never for the deployment: the desk's reschedule runs with no clinic
    // scope on the request, so the one-argument read would answer for the deployment default instead of the clinic that
    // owns the slot (Ahmed, Dec 20, 2026).
    private async Task EnsureClinicOpenAsync(Slot slot, CancellationToken ct)
    {
        if (!features.IsEnabled(FeatureKeys.HolidayCalendar, slot.ClinicId))
        {
            return;
        }

        var timezone = await db.Clinics.Where(c => c.Id == slot.ClinicId).Select(c => c.Timezone).FirstAsync(ct);
        var date = ClinicTime.LocalDate(slot.StartsAt, ClinicTime.FindZone(timezone));
        if (await holidays.FindAsync(slot.ClinicId, date, ct) is { } holiday)
        {
            throw new ApiException(
                ErrorCodes.ClinicClosed,
                extensions: new Dictionary<string, object?> { ["date"] = date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), ["holiday"] = holiday.NameEn });
        }
    }

    // The doctor's own leave (doctorLeave) closes his calendar too: booking into one is DOCTOR_ON_LEAVE, with the same
    // generic words for the patient whoever asked and whatever the clinic wrote as the reason. The clinic's holiday is
    // asked first, so a day that is both says the clinic is closed.
    private async Task EnsureDoctorNotOnLeaveAsync(Slot slot, CancellationToken ct)
    {
        if (!features.IsEnabled(FeatureKeys.DoctorLeave, slot.ClinicId))
        {
            return;
        }

        var timezone = await db.Clinics.Where(c => c.Id == slot.ClinicId).Select(c => c.Timezone).FirstAsync(ct);
        var date = ClinicTime.LocalDate(slot.StartsAt, ClinicTime.FindZone(timezone));
        if (await DoctorLeaveGuard.IsOnLeaveAsync(db, slot.DoctorId, date, ct))
        {
            throw new ApiException(
                ErrorCodes.DoctorOnLeave,
                extensions: new Dictionary<string, object?> { ["date"] = date.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture) });
        }
    }

    // Validates the feature-gated booking fields. Fields of a feature that is switched off are ignored, never rejected,
    // except the appointment mode: a video booking is refused while the switch is off, never turned into an in-person one.
    private async Task<BookingExtras> BuildExtrasAsync(Slot slot, Service? service, Guid patientId, BookAppointmentDto request, CancellationToken ct)
    {
        var doctor = await db.Doctors.AsNoTracking().Include(d => d.Clinic).FirstAsync(d => d.Id == slot.DoctorId, ct);

        // «كيف عرفت بنا» (F10). Optional: a client that sends nothing books exactly as before. An answer that is not one of
        // the fixed codes is a 400 rather than a silent null, because a typo in a client would otherwise show up as
        // "not answered" in the report forever.
        //
        // An answer that arrives while the switch is off is dropped (stored as null), never refused. The question is
        // optional, and clients refresh the flags about once a minute: if an admin turns the switch off while a patient
        // has the picker open, refusing would cost the patient the booking over a question they did not have to answer.
        // The code is validated first, so a client bug stays visible whichever way the switch is set.
        string? referralSource = null;
        if (request.ReferralSource is { } answer)
        {
            var code = ReferralSources.TryNormalize(answer)
                ?? throw ApiException.Validation("referralSource", "referralSource must be one of: google, facebook, instagram, tiktok, friend, doctor, walk_in, other.");
            referralSource = features.IsEnabled(FeatureKeys.ReferralSource, doctor.ClinicId) ? code : null;
        }

        Guid? familyMemberId = null;
        if (features.IsEnabled(FeatureKeys.FamilyAccounts) && request.FamilyMemberId is { } memberId)
        {
            if (!await db.FamilyMembers.AnyAsync(f => f.Id == memberId && f.OwnerUserId == patientId && f.DeletedAt == null, ct))
            {
                throw ApiException.Validation("familyMemberId", "The family member does not exist.");
            }

            familyMemberId = memberId;
        }

        // A video booking is the one feature field that is refused rather than ignored while its switch is off: the patient
        // asked for a video consultation, and a quiet in-person booking would put him in the clinic's queue for a visit he
        // is not coming to. It answers the same 403 FEATURE_DISABLED as every other switched-off feature, with the key in
        // `feature` (Ahmed, Dec 21, 2026).
        var mode = AppointmentMode.InPerson;
        if (request.Mode == AppointmentMode.Video)
        {
            features.Require(FeatureKeys.VideoConsultation, doctor.ClinicId);
            if (!doctor.OffersVideo)
            {
                throw ApiException.Unprocessable("mode", "This doctor does not offer video consultations.", "هذا الطبيب لا يقدم استشارات بالفيديو.");
            }

            mode = AppointmentMode.Video;
        }

        Guid? insuranceProviderId = null;
        string? memberNumber = null;
        if (features.IsEnabled(FeatureKeys.Insurance) && request.Insurance is { } insurance)
        {
            new ValidationErrors()
                .Require(insurance.ProviderId is not null, "insurance.providerId", "providerId is required.")
                .RequireText(insurance.MemberNumber, "insurance.memberNumber", 100)
                .ThrowIfAny();
            var accepted = await db.DoctorInsuranceProviders.AnyAsync(
                d => d.DoctorId == doctor.Id && d.InsuranceProviderId == insurance.ProviderId && d.InsuranceProvider!.IsActive, ct);
            if (!accepted)
            {
                throw ApiException.Unprocessable("insurance.providerId", "The doctor does not accept this insurance provider.", "هذا الطبيب لا يقبل شركة التأمين هذه.");
            }

            insuranceProviderId = insurance.ProviderId;
            memberNumber = insurance.MemberNumber!.Trim();
        }

        CouponEvaluation? evaluation = null;
        if (!string.IsNullOrWhiteSpace(request.CouponCode))
        {
            var candidate = await coupons.EvaluateAsync(request.CouponCode, doctor, service, patientId, ct);
            // A clinic's own promotions sit behind its switch. A platform-funded coupon is the platform's campaign and pays
            // for itself, so it is honoured at a clinic whose switch is off; with the switch off, anything else is ignored.
            var honoured = features.IsEnabled(FeatureKeys.Promotions, doctor.ClinicId) || candidate.Coupon?.Funding == CouponFunding.Platform;
            if (honoured)
            {
                if (!candidate.Valid)
                {
                    throw CouponService.Invalid(candidate.Reason!);
                }

                evaluation = candidate;
            }
        }

        return new BookingExtras(familyMemberId, mode, insuranceProviderId, memberNumber, CouponService.PriceOf(doctor, service), evaluation, referralSource);
    }

    private async Task<User> FindOrCreatePatientAsync(string phone, string name, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var user = await db.Users.FirstOrDefaultAsync(u => u.Phone == phone, ct);
            if (user is not null)
            {
                // A doctor or a clinic staff member who books as a patient is the same person: the visit goes on their own
                // account and the clinic sees it under their name, instead of the phone being refused as already in use.
                if (string.IsNullOrWhiteSpace(user.FullName))
                {
                    user.FullName = name;
                    await db.SaveChangesAsync(ct);
                }

                return user;
            }

            user = new User { Phone = phone, FullName = name, Role = UserRole.Patient, CreatedAt = Now };
            db.Users.Add(user);
            try
            {
                await db.SaveChangesAsync(ct);
                return user;
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation())
            {
                db.Entry(user).State = EntityState.Detached;
            }
        }

        throw new ApiException(ErrorCodes.PhoneInUse);
    }

    private async Task<Appointment> LoadScopedAsync(Guid id, CancellationToken ct) =>
        await scope.Appointments().FirstOrDefaultAsync(a => a.Id == id, ct) ?? throw ApiException.NotFound();

    private static void EnsureReschedulable(Appointment appointment)
    {
        if (!AppointmentRules.CanReschedule(appointment.Status))
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                $"The appointment is already {appointment.Status}.",
                $"حالة الموعد بالفعل: {appointment.Status.InArabic()}.");
        }
    }

    // A moved appointment is confirmed only if it already was: one still waiting for the clinic stays waiting, and the
    // patient is told it was received, not that it is booked.
    private Task NotifyAfterRescheduleAsync(Appointment appointment, CancellationToken ct) =>
        appointment.Status == AppointmentStatus.Pending
            ? notifications.AppointmentReceivedAsync(appointment.Id, ct)
            : notifications.AppointmentConfirmedAsync(appointment.Id, ct);

    private static void EnsureConfirmed(Appointment appointment)
    {
        if (!AppointmentRules.CanLeave(appointment.Status))
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                $"The appointment is already {appointment.Status}.",
                $"حالة الموعد بالفعل: {appointment.Status.InArabic()}.");
        }
    }

    private static Guid RequireSlotId(Guid? slotId) =>
        slotId ?? throw ApiException.Validation("slotId", "slotId is required.");

    private static void ValidateNote(string? note) =>
        new ValidationErrors().RequireText(note, "patientNote", 1000, required: false).ThrowIfAny();

    // The model binder turns a number into any enum value, so ?status=99 reaches the query as a status that exists in no
    // row and the list answers empty instead of refusing it. Both lists refuse an undefined value the same way a name
    // that does not parse is already refused.
    private static void ValidateStatus(AppointmentStatus? status)
    {
        if (status is { } value && !Enum.IsDefined(value))
        {
            throw ApiException.Validation("status", "status must be a known appointment status.");
        }
    }

    private static void ValidateReason(string? reason) =>
        new ValidationErrors().RequireText(reason, "reason", 500, required: false).ThrowIfAny();

    // The picklist answer, by name. Anything the platform does not know is refused instead of stored, so the reports
    // can group by it; an empty answer is a no-show with no reason and stays allowed.
    private static NoShowReason? ParseNoShowReason(string? reason)
    {
        if (string.IsNullOrWhiteSpace(reason))
        {
            return null;
        }

        if (!Enum.TryParse<NoShowReason>(reason.Trim(), ignoreCase: true, out var parsed) || !Enum.IsDefined(parsed))
        {
            throw ApiException.Validation("reason", "The reason must be one of: " + string.Join(", ", Enum.GetNames<NoShowReason>()));
        }

        return parsed;
    }

    private static string? CleanNoShowNote(string? note)
    {
        new ValidationErrors().RequireText(note, "note", 500, required: false).ThrowIfAny();
        return string.IsNullOrWhiteSpace(note) ? null : note.Trim();
    }
}
