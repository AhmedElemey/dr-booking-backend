using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Appointments;
using Moonlight.Api.Features.Auth;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Notifications;
using Moonlight.Api.Features.Permissions;
using Moonlight.Api.Features.Promotions;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;
using Moonlight.Api.Infrastructure.Payments;

namespace Moonlight.Api.Features.Payments;

public sealed record PayRequestDto(string? ReturnUrl);

public sealed record PayResultDto(Guid PaymentId, string CheckoutUrl);

public sealed record PaymentDto(Guid Id, Guid? AppointmentId, decimal AmountEgp, PaymentStatus Status);

public sealed record DashboardPaymentDto(
    Guid Id,
    // Null on a payment the desk took against the patient rather than one visit: it can cover a plan or leave credit.
    Guid? AppointmentId,
    decimal AmountEgp,
    PaymentStatus Status,
    PaymentMethod Method,
    string Provider,
    DateTime CreatedAt,
    DateTime? PaidAt,
    DateTime? RefundedAt,
    DateTime? StartsAt,
    PatientRefDto Patient,
    DashboardDoctorRefDto? Doctor,
    string? TransactionRef = null,
    Guid? RecordedByUserId = null,
    IReadOnlyList<PaymentAllocationDto>? Allocations = null,
    decimal CreditEgp = 0m,
    // What the clinic has given back of this payment, and what is left of it. A partly refunded payment stays Paid.
    decimal RefundedEgp = 0m,
    decimal RemainingEgp = 0m);

/// <summary>
/// A plan payment as the payments screen lists it, across plans: the money the desk took against one installment of one
/// treatment plan. It names the plan and the installment the same way the printed receipt does, so the row and the
/// receipt cannot disagree.
/// </summary>
public sealed record PlanPaymentRowDto(
    Guid Id,
    Guid PlanId,
    string PlanTitle,
    Guid InstallmentId,
    // The plan screen counts installments from one, the stored order from zero.
    int InstallmentNumber,
    // The account the plan belongs to, and the family member it is for when that is not the account holder.
    Guid PatientId,
    Guid? FamilyMemberId,
    string PatientName,
    DashboardDoctorRefDto? Doctor,
    decimal AmountEgp,
    PlanPaymentMethod Method,
    string? ReferenceNumber,
    DateOnly PaidOn,
    PlanPaymentStatus Status);

public sealed record WebhookResultDto(bool Handled);

public sealed record RefundPaymentDto(string? Reason);

/// <summary>Part of a desk payment given back: the amount, the reason (required) and the visit it is for.</summary>
public sealed record PartialRefundRequestDto(decimal? AmountEgp, string? Reason, Guid? AppointmentId);

/// <summary>How the desk took the money. A body-less call still means cash, so an older client keeps working.</summary>
public sealed record MarkPaidRequestDto(PaymentMethod? Method, string? TransactionRef);

/// <summary>Correcting which way a recorded payment came in. The reason is kept in the audit row.</summary>
public sealed record ChangePaymentMethodDto(PaymentMethod Method, string? TransactionRef, string? Reason);

// Online payments (spec section 6): checkout creation, signature-verified idempotent webhooks, cash and refunds.
public sealed class PaymentService(
    MoonlightDbContext db,
    CurrentUser current,
    DashboardScope scope,
    PermissionService permissions,
    AppointmentMapper mapper,
    IPaymentProvider provider,
    IOptions<PaymentsOptions> options,
    ClinicConfig clinic,
    Language lang,
    FeatureService features,
    INotificationService notifications,
    TimeProvider clock,
    ILogger<PaymentService> logger)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    private const string LiveCheckoutIndex = "ux_payments_live_checkout";

    public string ProviderName => provider.Name;

    // ---- Patient ------------------------------------------------------------------------------------------------

    public async Task<PayResultDto> PayAsync(Guid appointmentId, PayRequestDto request, CancellationToken ct)
    {
        if (provider is UnconfiguredPaymentProvider)
        {
            throw new ApiException(ErrorCodes.PaymentNotAllowed, "Online payments are not configured.", "الدفع الإلكتروني غير مُعدّ.");
        }

        new ValidationErrors().RequireText(request.ReturnUrl, "returnUrl", 500).ThrowIfAny();
        var returnUrl = request.ReturnUrl!.Trim();
        if (!IsAllowedReturnUrl(returnUrl))
        {
            throw ApiException.Validation("returnUrl", "returnUrl is not on the allow-list.");
        }

        var userId = current.Id;
        Payment payment;
        Appointment appointment;
        // One live checkout per appointment: the appointment's payment lock serializes concurrent pay calls
        // (a partial unique index on Pending payments is the backstop).
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await LockAppointmentAsync(appointmentId, ct);
            appointment = await AppointmentMapper.WithDetails(db.Appointments)
                .FirstOrDefaultAsync(a => a.Id == appointmentId && a.PatientUserId == userId, ct) ?? throw ApiException.NotFound();
            var total = TotalOf(appointment);
            // With deposits on, the first (and only) online checkout charges the fixed deposit; the rest is settled at the clinic.
            var deposit = DepositPolicy.AmountFor(appointment.Slot?.Doctor?.Clinic, clinic);
            var charge = deposit > 0 ? Math.Min(deposit, total) : total;
            var kind = charge < total ? PaymentKind.Deposit : PaymentKind.Full;
            var payable = appointment.Status == AppointmentStatus.Confirmed
                && appointment.Slot!.StartsAt > Now
                && total > 0
                && !appointment.Payments.Any(p => p.Status is PaymentStatus.Paid or PaymentStatus.Refunding);
            if (!payable)
            {
                throw new ApiException(ErrorCodes.PaymentNotAllowed);
            }

            // An abandoned checkout is replaced by a fresh one. (If the old one is still paid later, the webhook refunds it.)
            foreach (var stale in appointment.Payments.Where(p => p.Status == PaymentStatus.Pending))
            {
                stale.Status = PaymentStatus.Cancelled;
            }

            payment = new Payment
            {
                ClinicId = appointment.ClinicId,
                AppointmentId = appointment.Id,
                AmountEgp = charge,
                Method = PaymentMethod.Online,
                Kind = kind,
                Provider = provider.Name,
                ReturnUrl = returnUrl,
                CreatedAt = Now,
            };
            db.Payments.Add(payment);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException ex) when (ex.IsUniqueViolation(LiveCheckoutIndex))
            {
                throw new ApiException(ErrorCodes.PaymentNotAllowed);
            }

            await tx.CommitAsync(ct);
        }

        var customer = new PaymentCustomer(appointment.FamilyMember?.FullName ?? appointment.Patient!.FullName ?? "NA", appointment.Patient!.Phone);
        try
        {
            var checkout = await provider.CreateCheckoutAsync(payment, returnUrl, customer, ct);
            payment.ProviderRef = checkout.ProviderRef;
            await db.SaveChangesAsync(ct);
            return new PayResultDto(payment.Id, checkout.CheckoutUrl);
        }
        catch (ApiException)
        {
            payment.Status = PaymentStatus.Failed;
            await db.SaveChangesAsync(CancellationToken.None);
            throw;
        }
    }

    /// <summary>
    /// The payments this clinic's staff may see: the ones on its visits, and the ones the desk took against one of its
    /// patients (a plan payment or credit), which have no visit to be found through.
    /// </summary>
    private IQueryable<Payment> VisiblePayments() => scope.Payments();

    public async Task<PaymentDto> GetAsync(Guid id, CancellationToken ct)
    {
        var userId = current.Id;
        var payment = await db.Payments.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Id == id && p.Appointment!.PatientUserId == userId, ct) ?? throw ApiException.NotFound();
        return new PaymentDto(payment.Id, payment.AppointmentId, payment.AmountEgp, payment.Status);
    }

    // ---- Webhook ------------------------------------------------------------------------------------------------

    public async Task<WebhookResultDto> HandleWebhookAsync(string providerName, WebhookRequest request, CancellationToken ct)
    {
        if (!string.Equals(providerName, provider.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw ApiException.NotFound();
        }

        var webhook = await provider.ParseWebhookAsync(request, ct);
        if (webhook.Kind == WebhookKind.Ignored || string.IsNullOrEmpty(webhook.ProviderRef))
        {
            return new WebhookResultDto(false);
        }

        var payment = await db.Payments.AsNoTracking()
            .FirstOrDefaultAsync(p => p.Provider == provider.Name && p.ProviderRef == webhook.ProviderRef, ct);
        if (payment is null)
        {
            logger.LogWarning("Payment webhook for unknown reference {Reference}.", webhook.ProviderRef);
            return new WebhookResultDto(false);
        }

        var now = Now;
        if (webhook.Kind == WebhookKind.Refund)
        {
            if (webhook.Succeeded)
            {
                await db.Payments.Where(p => p.Id == payment.Id && (p.Status == PaymentStatus.Paid || p.Status == PaymentStatus.Refunding))
                    .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, PaymentStatus.Refunded).SetProperty(p => p.RefundedAt, now), ct);
            }

            return new WebhookResultDto(true);
        }

        if (webhook.Succeeded)
        {
            if ((webhook.AmountCents is { } cents && cents != PaymobPaymentProvider.ToCents(payment.AmountEgp))
                || (webhook.Currency is { } currency && !string.Equals(currency, "EGP", StringComparison.OrdinalIgnoreCase)))
            {
                logger.LogError("Payment {PaymentId}: the provider reported a different amount or currency than expected; not applied, check it in the provider dashboard.", payment.Id);
                return new WebhookResultDto(false);
            }

            if (payment.AppointmentId is { } paidAppointment)
            {
                await ApplySuccessAsync(payment.Id, paidAppointment, webhook.TransactionId, ct);
            }
        }
        else
        {
            await db.Payments.Where(p => p.Id == payment.Id && p.Status == PaymentStatus.Pending)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, PaymentStatus.Failed), ct);
        }

        return new WebhookResultDto(true);
    }

    // A captured payment is always recorded, even when its checkout was cancelled or replaced locally. If the appointment is
    // still valid (not cancelled and not paid otherwise) it becomes Paid; otherwise it is recorded and refunded automatically.
    private async Task ApplySuccessAsync(Guid paymentId, Guid appointmentId, string? transactionId, CancellationToken ct)
    {
        var refundNeeded = false;
        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await LockAppointmentAsync(appointmentId, ct);
            var payment = await db.Payments.FirstAsync(p => p.Id == paymentId, ct);
            if (payment.Status is PaymentStatus.Paid or PaymentStatus.Refunding or PaymentStatus.Refunded)
            {
                return; // replay
            }

            var appointmentStatus = await db.Appointments.AsNoTracking().Where(a => a.Id == appointmentId).Select(a => a.Status).FirstAsync(ct);
            var otherPaid = await db.Payments.AnyAsync(p => p.AppointmentId == appointmentId && p.Id != paymentId
                && (p.Status == PaymentStatus.Paid || p.Status == PaymentStatus.Refunding), ct);
            refundNeeded = appointmentStatus == AppointmentStatus.Cancelled || otherPaid;
            if (!refundNeeded)
            {
                var others = await db.Payments.Where(p => p.AppointmentId == appointmentId && p.Id != paymentId && p.Status == PaymentStatus.Pending).ToListAsync(ct);
                foreach (var other in others)
                {
                    other.Status = PaymentStatus.Cancelled;
                }
            }

            payment.Status = refundNeeded ? PaymentStatus.Refunding : PaymentStatus.Paid;
            payment.PaidAt = Now;
            payment.ProviderTransactionId = transactionId;
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        if (refundNeeded)
        {
            logger.LogWarning("Payment {PaymentId} was captured for a cancelled or already paid appointment; refunding it.", paymentId);
            await FinishRefundAsync(paymentId);
        }
    }

    // Where the provider's browser redirect lands: the client's returnUrl with the outcome (the client should still GET the payment).
    public async Task<string?> ReturnRedirectAsync(Guid paymentId, CancellationToken ct)
    {
        var payment = await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == paymentId, ct);
        return payment?.ReturnUrl is null ? null : WithOutcome(payment.ReturnUrl, payment);
    }

    public static string WithOutcome(string returnUrl, Payment payment)
    {
        var status = payment.Status switch
        {
            PaymentStatus.Paid or PaymentStatus.Refunding => "paid",
            PaymentStatus.Pending => "pending",
            _ => "failed",
        };
        var separator = returnUrl.Contains('?') ? "&" : "?";
        return $"{returnUrl}{separator}paymentId={payment.Id}&status={status}";
    }

    public async Task<Payment?> FindForCheckoutAsync(Guid paymentId, CancellationToken ct) =>
        await db.Payments.AsNoTracking().FirstOrDefaultAsync(p => p.Id == paymentId && p.Provider == provider.Name, ct);

    // ---- Dashboard ----------------------------------------------------------------------------------------------

    public async Task<List<DashboardPaymentDto>> DashboardListAsync(DateOnly? from, DateOnly? to, PaymentStatus? status, Guid? doctorId, CancellationToken ct)
    {
        IQueryable<Payment> query = VisiblePayments().AsNoTracking()
            .Include(p => p.Appointment!).ThenInclude(a => a.Slot!).ThenInclude(s => s.Doctor)
            .Include(p => p.Appointment!).ThenInclude(a => a.Patient);
        if (doctorId is { } d)
        {
            query = query.Where(p => p.Appointment!.Slot!.DoctorId == d);
        }

        if (status is { } s)
        {
            query = query.Where(p => p.Status == s);
        }

        if (from is not null || to is not null)
        {
            var zone = ClinicTime.FindZone((await scope.RequireClinicAsync(ct)).Timezone);
            if (from is { } f)
            {
                var start = ClinicTime.StartOfDayUtc(f, zone);
                query = query.Where(p => p.CreatedAt >= start);
            }

            if (to is { } t)
            {
                var end = ClinicTime.StartOfDayUtc(t.AddDays(1), zone);
                query = query.Where(p => p.CreatedAt < end);
            }
        }

        var rows = await query.OrderByDescending(p => p.CreatedAt).ThenBy(p => p.Id).Take(1000).ToListAsync(ct);
        var ids = rows.Select(p => p.Id).ToList();
        var split = await db.PaymentAllocations.AsNoTracking()
            .Where(a => ids.Contains(a.PaymentId))
            .Select(a => new { a.PaymentId, a.AppointmentId, a.InstallmentId, a.AmountEgp })
            .ToListAsync(ct);
        // A payment taken against the patient has no visit to name them, so their name is read once for the whole page.
        var patientIds = rows.Where(p => p.AppointmentId == null && p.PatientUserId != null).Select(p => p.PatientUserId!.Value).Distinct().ToList();
        // F1: a payment taken against the patient names them, and carries the number only for a caller who may read it.
        var phoneVisible = await permissions.HasAsync(PermissionKeys.PatientsPhone, ct);
        List<PatientRefDto> patients = patientIds.Count == 0
            ? []
            : (await db.Users.AsNoTracking()
                .Where(u => patientIds.Contains(u.Id))
                .Select(u => new { u.Id, u.FullName, u.Phone, u.IsActive })
                .ToListAsync(ct))
              .Select(u => new PatientRefDto(u.Id, u.FullName ?? "", PatientPhoneField.For(u.Phone, u.IsActive, phoneVisible)))
              .ToList();
        return rows.Select(p => ToDashboard(
            p,
            phoneVisible,
            p.AppointmentId == null ? patients.FirstOrDefault(x => x.Id == p.PatientUserId) : null,
            split.Where(x => x.PaymentId == p.Id)
                .Select(x => new PaymentAllocationDto(x.AppointmentId, x.InstallmentId, x.AmountEgp))
                .ToList())).ToList();
    }

    // The money taken against plan installments: the installment tab of the payments screen, across plans. The caller's
    // clinic, and for a doctor who is not the clinic admin only the plans of his own. A cancelled payment keeps its row,
    // because the tab is also the record of what was given back; and it is read without the dental switches, so a clinic
    // that stopped selling plans can still read the money it took.
    public async Task<List<PlanPaymentRowDto>> PlanPaymentsAsync(DateOnly? from, DateOnly? to, Guid? doctorId, CancellationToken ct)
    {
        var clinicId = scope.ClinicId;
        IQueryable<TreatmentPlanPayment> query = db.TreatmentPlanPayments.AsNoTracking().Where(p => p.ClinicId == clinicId);
        if (scope.OwnDoctorId is { } own)
        {
            query = query.Where(p => p.Installment!.Plan!.DoctorId == own);
        }

        if (doctorId is { } filter)
        {
            query = query.Where(p => p.Installment!.Plan!.DoctorId == filter);
        }

        // paidOn is the clinic-local day the money was taken, which is the day it counts as collected - the same day the
        // cash close counts it on - so the range is read on it and not on when the row was typed.
        if (from is { } f)
        {
            query = query.Where(p => p.PaidOn >= f);
        }

        if (to is { } t)
        {
            query = query.Where(p => p.PaidOn <= t);
        }

        var rows = await query
            .OrderByDescending(p => p.PaidOn)
            .ThenByDescending(p => p.CreatedAt)
            .ThenBy(p => p.Id)
            .Take(1000)
            .Select(p => new
            {
                p.Id,
                p.PlanId,
                p.InstallmentId,
                p.AmountEgp,
                p.Method,
                p.ReferenceNumber,
                p.PaidOn,
                p.Status,
                InstallmentNumber = p.Installment!.SortOrder + 1,
                Title = p.Installment!.Plan!.Title,
                DoctorId = p.Installment!.Plan!.DoctorId,
                PatientUserId = p.Installment!.Plan!.PatientUserId,
                FamilyMemberId = p.Installment!.Plan!.FamilyMemberId,
            })
            .ToListAsync(ct);

        var patientIds = rows.Select(r => r.PatientUserId).Distinct().ToList();
        var memberIds = rows.Where(r => r.FamilyMemberId is not null).Select(r => r.FamilyMemberId!.Value).Distinct().ToList();
        var doctorIds = rows.Where(r => r.DoctorId is not null).Select(r => r.DoctorId!.Value).Distinct().ToList();
        var patients = await db.Users.AsNoTracking()
            .Where(u => patientIds.Contains(u.Id))
            .Select(u => new { u.Id, u.FullName })
            .ToListAsync(ct);
        var members = await db.FamilyMembers.AsNoTracking()
            .Where(m => memberIds.Contains(m.Id))
            .Select(m => new { m.Id, m.FullName })
            .ToListAsync(ct);
        var doctors = await db.Doctors.AsNoTracking()
            .Where(d => doctorIds.Contains(d.Id))
            .Select(d => new { d.Id, d.NameAr, d.NameEn })
            .ToListAsync(ct);

        return rows.Select(r =>
        {
            // The person the plan is for: the family member when the plan names one, otherwise the account holder.
            var member = r.FamilyMemberId is { } memberId ? members.FirstOrDefault(m => m.Id == memberId) : null;
            var patientName = member is not null && !string.IsNullOrWhiteSpace(member.FullName)
                ? member.FullName
                : patients.FirstOrDefault(u => u.Id == r.PatientUserId)?.FullName ?? "";
            var doctor = r.DoctorId is { } id ? doctors.FirstOrDefault(d => d.Id == id) : null;
            return new PlanPaymentRowDto(
                r.Id,
                r.PlanId,
                r.Title,
                r.InstallmentId,
                r.InstallmentNumber,
                r.PatientUserId,
                r.FamilyMemberId,
                patientName,
                doctor is null ? null : new DashboardDoctorRefDto(doctor.Id, lang.Pick(doctor.NameAr, doctor.NameEn)),
                r.AmountEgp,
                r.Method,
                r.ReferenceNumber,
                r.PaidOn,
                r.Status);
        }).ToList();
    }

    // The desk takes the money: records a Paid payment for the appointment, cash unless the desk says otherwise.
    public async Task<DashboardAppointmentDto> MarkPaidAsync(Guid appointmentId, MarkPaidRequestDto? request, CancellationToken ct)
    {
        var method = request?.Method ?? PaymentMethod.Cash;
        var transactionRef = DeskMethod(method, request?.TransactionRef);

        var visible = await scope.Appointments().AnyAsync(a => a.Id == appointmentId, ct);
        if (!visible)
        {
            throw ApiException.NotFound();
        }

        await using (var tx = await db.Database.BeginTransactionAsync(ct))
        {
            await LockAppointmentAsync(appointmentId, ct);
            var appointment = await AppointmentMapper.WithDetails(scope.Appointments()).FirstOrDefaultAsync(a => a.Id == appointmentId, ct)
                ?? throw ApiException.NotFound();
            // A visit the desk already covered through a patient payment is paid: collecting it again would take the
            // patient's money twice for one visit (Ahmed, Dec 19, 2026).
            var alreadyAllocated = await db.PaymentAllocations
                .Where(a => a.AppointmentId == appointmentId && (a.Payment!.Status == PaymentStatus.Paid || a.Payment.Status == PaymentStatus.Refunding))
                .SumAsync(a => a.AmountEgp, ct);
            if (alreadyAllocated > 0)
            {
                throw new ApiException(ErrorCodes.PaymentNotAllowed);
            }

            var total = TotalOf(appointment);
            // A deposit already paid online is not a blocker: staff record the rest in cash.
            var live = appointment.Payments.Where(p => p.Status is PaymentStatus.Paid or PaymentStatus.Refunding).ToList();
            var depositPaid = live.Where(p => p.Kind == PaymentKind.Deposit).Sum(p => p.AmountEgp);
            var balance = total - depositPaid;
            // Cash is collected at the desk, once the patient is in the clinic: a booking nobody has arrived for is not
            // paid before the visit (Ahmed, Dec 17, 2026). Checked in, in progress and completed are the three states the
            // desk collects in; a pending, confirmed or cancelled visit is refused before the money is touched.
            if (appointment.Status is not (AppointmentStatus.CheckedIn or AppointmentStatus.InProgress or AppointmentStatus.Completed))
            {
                throw new ApiException(ErrorCodes.PaymentBeforeVisit);
            }

            if (total <= 0 || live.Any(p => p.Kind != PaymentKind.Deposit) || balance <= 0)
            {
                throw new ApiException(ErrorCodes.PaymentNotAllowed);
            }

            foreach (var pending in appointment.Payments.Where(p => p.Status == PaymentStatus.Pending))
            {
                pending.Status = PaymentStatus.Cancelled;
            }

            var now = Now;
            db.Payments.Add(new Payment
            {
                ClinicId = appointment.ClinicId,
                AppointmentId = appointment.Id,
                AmountEgp = balance,
                Status = PaymentStatus.Paid,
                Method = method,
                Provider = method == PaymentMethod.Cash ? "cash" : "desk",
                TransactionRef = transactionRef,
                RecordedByUserId = current.Id,
                CreatedAt = now,
                PaidAt = now,
            });
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
        }

        var reloaded = await AppointmentMapper.WithDetails(db.Appointments.AsNoTracking()).FirstAsync(a => a.Id == appointmentId, ct);
        return mapper.ToDashboardDto(reloaded, await permissions.HasAsync(PermissionKeys.PatientsPhone, ct));
    }

    /// <summary>
    /// A manual refund from the dashboard. A cash payment is reversed in the ledger alone, so it works even with online
    /// payments switched off; an online payment needs the provider and is refused with a clear 409 while the switch is off.
    /// Clinic admin only (reception gets 403); every refund leaves an audit row, and the reason it explains the money by is
    /// required, as it is for a partial refund (Ahmed, Dec 21, 2026).
    /// </summary>
    public async Task<DashboardPaymentDto> RefundAsync(Guid paymentId, string? reason, CancellationToken ct)
    {
        // A whole refund racing a partial one on the same payment must not both read the same remainder and each write a
        // refund row from it, so the payment's row is locked for the length of this transaction, exactly as the partial
        // refund does: the second call waits its turn, then reads what the first one left (Ahmed, Dec 21, 2026).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM payments WHERE id = {0} FOR UPDATE", [paymentId], ct);

        var payment = await VisiblePayments()
            .Include(p => p.Appointment!).ThenInclude(a => a.Slot!).ThenInclude(s => s.Doctor)
            .Include(p => p.Appointment!).ThenInclude(a => a.Patient)
            .FirstOrDefaultAsync(p => p.Id == paymentId, ct) ?? throw ApiException.NotFound();

        await EnsureMayRefundAsync(ct);

        // The reason is what the audit row explains the money by, so a whole refund asks for it exactly as a partial one
        // does (Ahmed, Dec 21, 2026). Checked after the payment and the permission, so a payment this desk may not see is
        // still a 404 and a desk member who may not refund is still a 403, whatever the body carries.
        new ValidationErrors().RequireText(reason, "reason", 500).ThrowIfAny();

        // The whole refund is the special case of a partial one: what is still on the payment after any part given back.
        // Read under the lock, so a part given back a moment ago is already off it.
        var remaining = payment.AmountEgp - payment.RefundedEgp;

        // Cash never reaches the provider, so it stays refundable with the online switch off; an online refund cannot.
        if (payment.Method == PaymentMethod.Online && !features.IsEnabled(FeatureKeys.OnlinePayments, payment.ClinicId))
        {
            throw new ApiException(
                ErrorCodes.OnlineRefundDisabled,
                "Online payments are switched off for this clinic.",
                "الدفع الإلكتروني متوقف في هذه العيادة.");
        }

        // Claim first: only the request that moves Paid to Refunding talks to the provider.
        if (!await ClaimRefundAsync(paymentId, ct))
        {
            await db.Entry(payment).ReloadAsync(ct);
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                $"Only a Paid payment can be refunded (this one is {payment.Status}).",
                $"لا يمكن استرداد إلا دفعة مدفوعة (حالة هذه الدفعة: {payment.Status.InArabic()}).");
        }

        var ok = await FinishRefundAsync(paymentId);
        if (!ok)
        {
            throw new ApiException(ErrorCodes.ProviderError, "The provider did not accept the refund.", "لم يقبل مزود الدفع عملية الاسترداد.");
        }

        await db.Entry(payment).ReloadAsync(ct);
        db.PaymentRefunds.Add(new PaymentRefund
        {
            ClinicId = payment.ClinicId,
            PaymentId = payment.Id,
            RefundedByUserId = current.Id,
            Method = payment.Method,
            AmountEgp = remaining,
            AppointmentId = payment.AppointmentId,
            Reason = reason!.Trim(),
            CreatedAt = Now,
        });
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToDashboard(payment, await permissions.HasAsync(PermissionKeys.PatientsPhone, ct), await PatientRefAsync(payment, ct));
    }

    /// <summary>
    /// Gives part of a desk payment back: cash, InstaPay or a wallet, with a reason the clinic admin has to write. The
    /// payment keeps its row and its amount and stays Paid until the parts add up to the whole, and only then does it
    /// become Refunded with its RefundedAt; nothing is deleted or edited. The amount is capped twice, at what is left on
    /// the payment and at what was paid for the visit, and the refund row names the visit and, when the payment covered
    /// more than one thing, the allocation it came out of. The patient is told over the same channels as the other
    /// booking messages (Ahmed, Dec 21, 2026).
    /// </summary>
    public async Task<DashboardPaymentDto> PartialRefundAsync(Guid paymentId, PartialRefundRequestDto request, CancellationToken ct)
    {
        // Two refunds of the same payment at the same moment must not both read the same remainder and give it back
        // twice, so the payment's row is locked for the length of this transaction and the second call waits its turn:
        // it then reads what the first one left and is refused if there is nothing left (Ahmed, Dec 21, 2026).
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await db.Database.ExecuteSqlRawAsync("SELECT 1 FROM payments WHERE id = {0} FOR UPDATE", [paymentId], ct);

        // The payment is looked up before the admin check, the same order the whole refund uses: a payment outside the
        // caller's scope is a 404 and never confirms it exists, and only a payment the caller may see can answer 403 for
        // the role. Checking the role first made the same doctor get 403 from the partial refund and 404 from the whole
        // refund on the same payment (the owner's finding on the test build, 29 Dec 2026).
        var payment = await VisiblePayments()
            .Include(p => p.Appointment!).ThenInclude(a => a.Slot!).ThenInclude(s => s.Doctor)
            .Include(p => p.Appointment!).ThenInclude(a => a.Patient)
            .FirstOrDefaultAsync(p => p.Id == paymentId, ct) ?? throw ApiException.NotFound();

        // A partial refund is the clinic admin's own decision, not a permission the owner hands out: the money stays in
        // the books as a paid visit that gave some of it back.
        await scope.RequireClinicAdminAsync(ct);
        new ValidationErrors()
            .Require(request.AmountEgp is { } requested && requested > 0, "amountEgp", "amountEgp must be more than zero.")
            .Require(request.AmountEgp is { } rounded && decimal.Round(rounded, 2) == rounded, "amountEgp", "amountEgp has at most two decimals.")
            .RequireText(request.Reason, "reason", 500)
            .ThrowIfAny();
        var amount = request.AmountEgp!.Value;
        var reason = request.Reason!.Trim();

        // Only money the desk wrote down: the provider's money is refunded through the provider, whole.
        if (payment.Method == PaymentMethod.Online)
        {
            throw new ApiException(
                ErrorCodes.OnlineRefundDisabled,
                "A partial refund is for a payment recorded at the desk; an online payment is refunded whole.",
                "الاسترداد الجزئي متاح للدفعات المسجلة في العيادة فقط؛ أما الدفعة الإلكترونية فتُسترد كاملة.");
        }

        if (payment.Status != PaymentStatus.Paid)
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                $"Only a paid payment can be partly refunded (this one is {payment.Status}).",
                $"لا يمكن استرداد جزء إلا من دفعة مدفوعة (حالة هذه الدفعة: {payment.Status.InArabic()}).");
        }

        var remainingOnPayment = payment.AmountEgp - payment.RefundedEgp;
        if (amount > remainingOnPayment)
        {
            throw new ApiException(
                ErrorCodes.RefundExceedsPaid,
                extensions: new Dictionary<string, object?> { ["remainingEgp"] = remainingOnPayment });
        }

        // The visit the money goes back for: the one the desk named, else the payment's own visit. A visit the clinic never
        // had is a 404, never a refund written against nothing.
        var appointmentId = request.AppointmentId ?? payment.AppointmentId;
        if (appointmentId is { } visit && !await scope.Appointments().AnyAsync(a => a.Id == visit, ct))
        {
            throw ApiException.NotFound();
        }

        if (appointmentId is { } named)
        {
            // What was paid for that visit, minus what has already been given back against it, is the second cap.
            var paidForVisit = await PaidForVisitAsync(named, ct);
            var refundedForVisit = await RefundedForVisitAsync(named, payment.ClinicId, ct);
            var net = paidForVisit - refundedForVisit;
            if (amount > net)
            {
                throw new ApiException(
                    ErrorCodes.RefundExceedsPaid,
                    extensions: new Dictionary<string, object?> { ["remainingEgp"] = Math.Max(0m, net) });
            }
        }

        // When the payment was split across more than one thing, the part the visit was paid from is named on the refund.
        Guid? allocationId = null;
        if (appointmentId is { } allocated)
        {
            allocationId = await db.PaymentAllocations.AsNoTracking()
                .Where(a => a.PaymentId == payment.Id && a.AppointmentId == allocated)
                .Select(a => (Guid?)a.Id)
                .FirstOrDefaultAsync(ct);
        }

        var now = Now;
        var before = new { refundedEgp = payment.RefundedEgp };
        payment.RefundedEgp += amount;
        var fullyRefunded = payment.RefundedEgp >= payment.AmountEgp;
        if (fullyRefunded)
        {
            payment.Status = PaymentStatus.Refunded;
            payment.RefundedAt = now;
        }

        db.PaymentRefunds.Add(new PaymentRefund
        {
            ClinicId = payment.ClinicId,
            PaymentId = payment.Id,
            AppointmentId = appointmentId,
            PaymentAllocationId = allocationId,
            RefundedByUserId = current.Id,
            Method = payment.Method,
            AmountEgp = amount,
            Reason = reason,
            CreatedAt = now,
        });
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            payment.ClinicId,
            current.Id,
            ClinicAudit.PaymentEntity,
            payment.Id,
            "refunded",
            now,
            before,
            new { refundedEgp = payment.RefundedEgp, amountEgp = amount, appointmentId, status = payment.Status.ToString() },
            reason));
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);

        // The patient hears about it the way they hear about everything else; a message that cannot go out never fails
        // the refund.
        await notifications.RefundIssuedAsync(payment.Id, amount, ct);

        return ToDashboard(payment, await permissions.HasAsync(PermissionKeys.PatientsPhone, ct), await PatientRefAsync(payment, ct));
    }

    // Everything the clinic took for one visit: the payments recorded against it and the allocations of other payments
    // that were put against it.
    private async Task<decimal> PaidForVisitAsync(Guid appointmentId, CancellationToken ct)
    {
        var direct = await db.Payments.AsNoTracking()
            .Where(p => p.AppointmentId == appointmentId && (p.Status == PaymentStatus.Paid || p.Status == PaymentStatus.Refunding))
            .SumAsync(p => (decimal?)p.AmountEgp, ct) ?? 0m;
        var allocated = await db.PaymentAllocations.AsNoTracking()
            .Where(a => a.AppointmentId == appointmentId
                && (a.Payment!.Status == PaymentStatus.Paid || a.Payment.Status == PaymentStatus.Refunding))
            .SumAsync(a => (decimal?)a.AmountEgp, ct) ?? 0m;
        return direct + allocated;
    }

    // What has already been given back for one visit, by the refund rows themselves: the one record of a refund, whether
    // it was part of a payment or the whole of it.
    private async Task<decimal> RefundedForVisitAsync(Guid appointmentId, Guid clinicId, CancellationToken ct) =>
        await db.PaymentRefunds.AsNoTracking()
            .Where(r => r.ClinicId == clinicId && r.AppointmentId == appointmentId)
            .SumAsync(r => (decimal?)r.AmountEgp, ct) ?? 0m;

    /// <summary>
    /// A refund is the clinic's money decision, so by default it is the clinic admin's alone: reception and the visit's
    /// own doctor are both refused with 403. The owner can hand it to someone from the permission matrix, so the server
    /// asks the permission rather than the admin flag.
    /// </summary>
    private async Task EnsureMayRefundAsync(CancellationToken ct) =>
        await permissions.RequireAsync(PermissionKeys.PaymentsRefund, ct);

    /// <summary>A cancelled appointment: pending checkouts are cancelled and a paid online payment is refunded. Never throws.</summary>
    public async Task RefundOnCancelAsync(Guid appointmentId, CancellationToken ct)
    {
        try
        {
            List<Guid> toRefund;
            await using (var tx = await db.Database.BeginTransactionAsync(ct))
            {
                await LockAppointmentAsync(appointmentId, ct);
                await db.Payments.Where(p => p.AppointmentId == appointmentId && p.Status == PaymentStatus.Pending)
                    .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, PaymentStatus.Cancelled), ct);
                toRefund = await db.Payments.AsNoTracking()
                    .Where(p => p.AppointmentId == appointmentId && p.Status == PaymentStatus.Paid && p.Method == PaymentMethod.Online) // cash is returned at the desk
                    .Select(p => p.Id).ToListAsync(ct);
                await tx.CommitAsync(ct);
            }

            // An online refund needs the provider, exactly like a manual one: with the clinic's switch off it waits for
            // the desk instead of calling Paymob.
            var clinicId = await db.Appointments.AsNoTracking()
                .Where(a => a.Id == appointmentId).Select(a => (Guid?)a.Slot!.ClinicId).FirstOrDefaultAsync(ct);
            if (clinicId is { } cancelledClinic && !features.IsEnabled(FeatureKeys.OnlinePayments, cancelledClinic))
            {
                if (toRefund.Count > 0)
                {
                    logger.LogWarning("Online refunds are off for clinic {ClinicId}; {Count} paid payment(s) of appointment {AppointmentId} stay for a manual refund.", cancelledClinic, toRefund.Count, appointmentId);
                }

                return;
            }

            foreach (var id in toRefund)
            {
                if (!await ClaimRefundAsync(id, ct))
                {
                    continue;
                }

                if (await FinishRefundAsync(id))
                {
                    await RecordAutomaticRefundAsync(id, ct);
                }
                else
                {
                    logger.LogWarning("Refund of payment {PaymentId} was not accepted; it stays Paid for a manual refund.", id);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Automatic refund for appointment {AppointmentId} failed; refund it from the dashboard.", appointmentId);
        }
    }

    // A refund the system makes on its own still belongs in the money log: who cancelled the booking, and why.
    private async Task RecordAutomaticRefundAsync(Guid paymentId, CancellationToken ct)
    {
        try
        {
            var payment = await db.Payments.AsNoTracking().FirstAsync(p => p.Id == paymentId, ct);
            db.PaymentRefunds.Add(new PaymentRefund
            {
                ClinicId = payment.ClinicId,
                PaymentId = payment.Id,
                RefundedByUserId = current.IsAuthenticated ? current.Id : null,
                RefundedBySystem = !current.IsAuthenticated,
                Method = payment.Method,
                AmountEgp = payment.AmountEgp - payment.RefundedEgp,
                AppointmentId = payment.AppointmentId,
                Reason = "إلغاء الحجز",
                CreatedAt = Now,
            });
            await db.SaveChangesAsync(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Recording the automatic refund of payment {PaymentId} failed.", paymentId);
        }
    }

    private async Task<bool> ClaimRefundAsync(Guid paymentId, CancellationToken ct) =>
        await db.Payments.Where(p => p.Id == paymentId && p.Status == PaymentStatus.Paid)
            .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, PaymentStatus.Refunding), ct) == 1;

    // Runs after a successful claim (status Refunding): refunds through the provider (online only) and settles the row.
    // A refusal or failure puts the payment back to Paid so it can be retried by hand.
    private async Task<bool> FinishRefundAsync(Guid paymentId)
    {
        var ok = false;
        try
        {
            var payment = await db.Payments.AsNoTracking().FirstAsync(p => p.Id == paymentId);
            ok = payment.Method != PaymentMethod.Online || (await RequestRefundAsync(payment, CancellationToken.None)).Succeeded;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Refund of payment {PaymentId} failed.", paymentId);
        }

        var now = Now;
        if (ok)
        {
            await db.Payments.Where(p => p.Id == paymentId && p.Status == PaymentStatus.Refunding)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, PaymentStatus.Refunded)
                    .SetProperty(p => p.RefundedAt, now)
                    // A whole refund gives back everything still on the payment, so the column reads as much as the amount.
                    .SetProperty(p => p.RefundedEgp, p => p.AmountEgp));
        }
        else
        {
            await db.Payments.Where(p => p.Id == paymentId && p.Status == PaymentStatus.Refunding)
                .ExecuteUpdateAsync(u => u.SetProperty(p => p.Status, PaymentStatus.Paid));
        }

        return ok;
    }

    private Task LockAppointmentAsync(Guid appointmentId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync($"SELECT pg_advisory_xact_lock(hashtextextended({"payment:" + appointmentId}, 0))", ct);

    private async Task<RefundResult> RequestRefundAsync(Payment payment, CancellationToken ct)
    {
        if (!string.Equals(payment.Provider, provider.Name, StringComparison.OrdinalIgnoreCase))
        {
            throw new ApiException(
                ErrorCodes.ProviderError,
                $"The payment was made with '{payment.Provider}', which is not the configured provider.",
                $"تمت هذه الدفعة عبر «{payment.Provider}»، وهو ليس مزود الدفع المُعدّ حاليًا.");
        }

        return await provider.RefundAsync(payment, ct);
    }

    // ---- Helpers ------------------------------------------------------------------------------------------------

    public bool IsAllowedReturnUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri))
        {
            return false;
        }

        if (uri.Scheme is "http" or "https")
        {
            var domain = clinic.Website.Domain?.Trim() ?? "";
            var website = domain.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? new[] { domain, domain[4..] } : [domain, "www." + domain];
            var hosts = options.Value.ReturnUrlHosts.Concat(domain.Length == 0 ? [] : website).Where(h => !string.IsNullOrWhiteSpace(h));
            return hosts.Any(h => string.Equals(h.Trim(), uri.Host, StringComparison.OrdinalIgnoreCase));
        }

        return string.Equals(uri.Scheme, clinic.Mobile.AndroidApplicationId, StringComparison.OrdinalIgnoreCase)
            || string.Equals(uri.Scheme, clinic.Mobile.IosBundleId, StringComparison.OrdinalIgnoreCase);
    }

    // The amount due: price snapshot (or current price) minus the coupon discount.
    private static decimal TotalOf(Appointment a)
    {
        var price = a.PriceEgp ?? CouponService.PriceOf(a.Slot!.Doctor!, a.Service) ?? 0m;
        return Math.Max(0, price - a.DiscountEgp);
    }

    /// <summary>
    /// Corrects which way a recorded payment came in (cash typed as InstaPay, a wallet payment with its transfer number).
    /// The clinic admin's own call, like a refund: it changes the clinic's books, so it leaves an audit row with the values
    /// before and after. A refunded payment cannot be corrected, and a payment the provider took cannot become a desk one.
    /// </summary>
    public async Task<DashboardPaymentDto> ChangeMethodAsync(Guid paymentId, ChangePaymentMethodDto request, CancellationToken ct)
    {
        await scope.RequireClinicAdminAsync(ct);
        var transactionRef = DeskMethod(request.Method, request.TransactionRef);
        new ValidationErrors().RequireText(request.Reason, "reason", 500, required: false).ThrowIfAny();

        var payment = await VisiblePayments()
            .Include(p => p.Appointment!).ThenInclude(a => a.Slot!).ThenInclude(s => s.Doctor)
            .Include(p => p.Appointment!).ThenInclude(a => a.Patient)
            .FirstOrDefaultAsync(p => p.Id == paymentId, ct) ?? throw ApiException.NotFound();

        if (payment.Method == PaymentMethod.Online)
        {
            throw ApiException.Validation("method", "An online payment is the provider's record; it cannot be changed here.");
        }

        if (payment.Status is not (PaymentStatus.Paid or PaymentStatus.Refunding))
        {
            throw new ApiException(
                ErrorCodes.InvalidTransition,
                $"Only a recorded payment can be corrected (this one is {payment.Status}).",
                $"لا يمكن تصحيح إلا دفعة مسجلة (حالة هذه الدفعة: {payment.Status.InArabic()}).");
        }

        var before = new { method = payment.Method.ToString(), transactionRef = payment.TransactionRef };
        payment.Method = request.Method;
        payment.TransactionRef = transactionRef;
        payment.Provider = request.Method == PaymentMethod.Cash ? "cash" : "desk";
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            payment.ClinicId,
            current.Id,
            ClinicAudit.PaymentEntity,
            payment.Id,
            "methodChanged",
            Now,
            before,
            new { method = payment.Method.ToString(), transactionRef = payment.TransactionRef },
            string.IsNullOrWhiteSpace(request.Reason) ? null : request.Reason.Trim()));
        await db.SaveChangesAsync(ct);
        return ToDashboard(payment, await permissions.HasAsync(PermissionKeys.PatientsPhone, ct), await PatientRefAsync(payment, ct));
    }

    // What the desk may write down: cash, InstaPay or a wallet. Online money is the provider's to record, never the desk's,
    // and the transfer number is the desk's own note, so it is optional and only checked for length.
    private static string? DeskMethod(PaymentMethod method, string? transactionRef)
    {
        if (method is not (PaymentMethod.Cash or PaymentMethod.InstaPay or PaymentMethod.Wallet))
        {
            throw ApiException.Validation("method", "Money recorded at the desk is cash, InstaPay or wallet.");
        }

        var trimmed = string.IsNullOrWhiteSpace(transactionRef) ? null : transactionRef.Trim();
        new ValidationErrors().RequireText(trimmed, "transactionRef", 60, required: false).ThrowIfAny();
        return trimmed;
    }

    /// <summary>The patient a payment belongs to when it was taken against them rather than against one visit.</summary>
    private async Task<PatientRefDto?> PatientRefAsync(Payment payment, CancellationToken ct)
    {
        if (payment.AppointmentId is not null || payment.PatientUserId is not { } patientId)
        {
            return null;
        }

        var patient = await db.Users.AsNoTracking()
            .Where(u => u.Id == patientId)
            .Select(u => new { u.Id, u.FullName, u.Phone, u.IsActive })
            .FirstOrDefaultAsync(ct);
        if (patient is null)
        {
            return null;
        }

        var phoneVisible = await permissions.HasAsync(PermissionKeys.PatientsPhone, ct);
        return new PatientRefDto(patient.Id, patient.FullName ?? "", PatientPhoneField.For(patient.Phone, patient.IsActive, phoneVisible));
    }

    private DashboardPaymentDto ToDashboard(Payment p, bool patientPhoneVisible, PatientRefDto? patient = null, IReadOnlyList<PaymentAllocationDto>? allocations = null)
    {
        var appointment = p.Appointment;
        var doctor = appointment?.Slot?.Doctor;
        return new DashboardPaymentDto(
            p.Id,
            p.AppointmentId,
            p.AmountEgp,
            p.Status,
            p.Method,
            p.Provider,
            p.CreatedAt,
            p.PaidAt,
            p.RefundedAt,
            appointment?.Slot?.StartsAt,
            patient ?? new PatientRefDto(appointment!.Patient!.Id, appointment.Patient.FullName, PatientPhoneField.For(appointment.Patient.Phone, appointment.Patient.IsActive, patientPhoneVisible)),
            doctor is null ? null : new DashboardDoctorRefDto(doctor.Id, lang.Pick(doctor.NameAr, doctor.NameEn)),
            p.TransactionRef,
            p.RecordedByUserId,
            allocations,
            p.CreditEgp,
            p.RefundedEgp,
            p.AmountEgp - p.RefundedEgp);
    }
}
