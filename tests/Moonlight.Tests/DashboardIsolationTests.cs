using System.Net.Http.Headers;
using System.Text.Json;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Me;
using Moonlight.Api.Features.Team;

using Swashbuckle.AspNetCore.Swagger;

namespace Moonlight.Tests;

// PR 0 (clinic isolation). Every dashboard route is called with clinic B's ids while signed in as clinic A's staff and
// must answer 404. The last test reads the Swagger document, so a new dashboard route without a case here fails CI.
public class DashboardIsolationTests(PostgresFixture db) : IClassFixture<PostgresFixture>, IAsyncLifetime
{
    // Every case sends a body the route accepts, so 404 is the only acceptable answer for clinic B's id: a 400 would
    // mean the request never reached the clinic check. The two multipart cases send a real file for the same reason.
    private static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static readonly byte[] Pdf = "%PDF-1.4\n%test\n"u8.ToArray();

    // The provider list is shared by the deployment, so changing it is platform-admin work: a clinic answers 404, which
    // does not confirm the route exists for it.
    private static readonly HashSet<string> PlatformAdminOnlyRoutes =
    [
        "POST /api/v1/dashboard/insurance-providers",
        "PUT /api/v1/dashboard/insurance-providers/{id}",
        "DELETE /api/v1/dashboard/insurance-providers/{id}",
    ];

    // A patient's access log is for the clinic admin; reception is refused, and clinic B's log is 404 even for admin A.
    private const string AccessLogRoute = "GET /api/v1/dashboard/patients/{userId}/access-log";

    // Lists have no id in the path: the right proof is that none of clinic B's rows come back.
    private static readonly HashSet<string> CollectionRoutes =
    [
        "GET /api/v1/dashboard/doctors",
        "GET /api/v1/dashboard/appointments",
        "GET /api/v1/dashboard/appointments/deletion-notices",
        "GET /api/v1/dashboard/appointments/queue",
        "GET /api/v1/dashboard/visits/open",
        "GET /api/v1/dashboard/visits/due-back",
        "GET /api/v1/dashboard/payments",
        "GET /api/v1/dashboard/payments/plan",
        "GET /api/v1/dashboard/procedures",
        "GET /api/v1/dashboard/permissions/me",
        "GET /api/v1/dashboard/lab-orders",
        "GET /api/v1/dashboard/inventory/items",
        "GET /api/v1/dashboard/patients",
        "GET /api/v1/dashboard/patients/balances",
        "GET /api/v1/dashboard/clinic/link",
        "GET /api/v1/dashboard/clinic/link/qr.png",
        "GET /api/v1/dashboard/clinic/link/qr.svg",
        "GET /api/v1/dashboard/messages",
        "GET /api/v1/dashboard/reviews",
        "GET /api/v1/dashboard/coupons",
        "GET /api/v1/dashboard/offers",
        "GET /api/v1/dashboard/recall-campaigns",
        "GET /api/v1/dashboard/waiting-list",
        "GET /api/v1/dashboard/holidays",
        "GET /api/v1/dashboard/working-hours-templates",
        "GET /api/v1/dashboard/insurance-providers",
        "GET /api/v1/dashboard/reports/bookings",
    ];

    // The clinic's logo and cover are an admin's call: the admin may change them, reception and the doctor are refused.
    private static readonly HashSet<string> ClinicAdminOnlyRoutes =
    [
        // doctorLeave: every doctor's leaves are the clinic admin's own screen.
        "GET /api/v1/dashboard/doctor-leaves",
        "POST /api/v1/dashboard/expenses/categories",
        // F6.2: importing a patient list is the clinic admin's call, and a file only ever touches the caller's own clinic.
        "POST /api/v1/dashboard/patients/import/preview",
        "POST /api/v1/dashboard/patients/import",
        "PUT /api/v1/dashboard/clinic/logo",
        "DELETE /api/v1/dashboard/clinic/logo",
        "PUT /api/v1/dashboard/clinic/cover",
        "DELETE /api/v1/dashboard/clinic/cover",
        "GET /api/v1/dashboard/reports/revenue",
        // The day's cash box: finance.cashClose is nobody's by default, so the clinic admin is the one who reaches it.
        "GET /api/v1/dashboard/finance/cash-close",
        "POST /api/v1/dashboard/finance/cash-close",
        "GET /api/v1/dashboard/finance/cash-close/history",
        "GET /api/v1/dashboard/clinic/features",
        "PUT /api/v1/dashboard/clinic/features",
        // The no-show rule is the clinic admin's setting: reception reads the badge, never the rule.
        "GET /api/v1/dashboard/settings/no-show",
        "PUT /api/v1/dashboard/settings/no-show",
        // The cap on a treatment-plan discount is the clinic admin's setting too.
        "GET /api/v1/dashboard/settings/plan-discount",
        "PUT /api/v1/dashboard/settings/plan-discount",
        // A block is the clinic owner's call, and its list names patients and their reasons: the admin's screen only.
        "GET /api/v1/dashboard/patient-blocks",
        "GET /api/v1/dashboard/permissions",
        "PUT /api/v1/dashboard/permissions/roles/{role}",
        "GET /api/v1/dashboard/staff",
        "POST /api/v1/dashboard/staff",
        "GET /api/v1/dashboard/staff/linkable",
        "GET /api/v1/dashboard/attendance",
        "GET /api/v1/dashboard/advances",
        "GET /api/v1/dashboard/advances/balances",
        "GET /api/v1/dashboard/payslips",
        "GET /api/v1/dashboard/expenses",
        "GET /api/v1/dashboard/expenses/categories",
        "GET /api/v1/dashboard/expenses/money-out",
        // A coupon or a recall campaign is created in the caller's own clinic, so the admin gets 201 and the
        // others are refused by role (Ahmed, Dec 13, 2026).
        "POST /api/v1/dashboard/coupons",
        "POST /api/v1/dashboard/procedures",
        "POST /api/v1/dashboard/recall-campaigns",
        // A doctor is added to the caller's own clinic, so the admin gets 201 and the others are refused by role
        // (item 14, Dec 17, 2026).
        "POST /api/v1/dashboard/doctors",
    ];

    // Writing a record entry is the doctor's work (Ahmed, Dec 13, 2026), and so is recording a tooth in the dental chart,
    // which is part of the same record (Ahmed, Dec 21, 2026): reception and the clinic admin are refused by role, and a
    // doctor asking about another clinic's patient gets the same 404 the scope check gives.
    private static readonly HashSet<string> DoctorOnlyRecordRoutes =
    [
        "POST /api/v1/dashboard/patients/{userId}/records",
        "PUT /api/v1/dashboard/records/{id}",
        "DELETE /api/v1/dashboard/records/{id}",
        "PUT /api/v1/dashboard/records/{id}/attachment",
        "POST /api/v1/dashboard/patients/{userId}/chart",
        "PUT /api/v1/dashboard/chart/{id}",
        "DELETE /api/v1/dashboard/chart/{id}",
        "PUT /api/v1/dashboard/prescription-templates/{id}",
        "DELETE /api/v1/dashboard/prescription-templates/{id}",
    ];

    // A doctor's prescription templates take no other clinic's id: only a doctor holds records.write, so reception and
    // the clinic admin are refused, and the doctor's own list and his new template never carry clinic B's rows.
    private static readonly HashSet<string> DoctorOnlyOwnRoutes =
    [
        "GET /api/v1/dashboard/prescription-templates",
        "POST /api/v1/dashboard/prescription-templates",
    ];

    // Routes a doctor may call on his own row: the clinic admin reaches them too, everyone else is refused by role, and
    // a doctor asking for clinic B's row gets the same 404 the admin gets.
    private static readonly HashSet<string> ClinicAdminOrOwnDoctorByIdRoutes =
    [
        // doctorLeave: the clinic admin works every doctor's leaves, a doctor his own.
        "GET /api/v1/dashboard/doctors/{doctorId}/leaves",
        "POST /api/v1/dashboard/doctors/{doctorId}/leaves",
        "POST /api/v1/dashboard/doctors/{doctorId}/leaves/{leaveId}/cancel",
        "PUT /api/v1/dashboard/doctors/{id}",
        "PUT /api/v1/dashboard/doctors/{id}/photo",
        "DELETE /api/v1/dashboard/doctors/{id}/photo",
        "GET /api/v1/dashboard/doctors/{id}/verification",
        "PUT /api/v1/dashboard/doctors/{id}/verification",
        "GET /api/v1/dashboard/doctors/{id}/verification/card",
        // A treatment plan is written by a doctor or the clinic admin; the desk reads it and records the money.
        "POST /api/v1/dashboard/patients/{userId}/treatment-plans",
        "PUT /api/v1/dashboard/treatment-plans/{id}",
        "DELETE /api/v1/dashboard/treatment-plans/{id}",
        "POST /api/v1/dashboard/treatment-plans/{id}/stages",
        "PUT /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}",
        "DELETE /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}",
        "POST /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}/items",
        "PUT /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}/items/{itemId}",
        "DELETE /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}/items/{itemId}",
        "POST /api/v1/dashboard/treatment-plans/{id}/installments",
        "POST /api/v1/dashboard/treatment-plans/{id}/installments/split",
        "PUT /api/v1/dashboard/treatment-plans/{id}/installments/{installmentId}",
        "DELETE /api/v1/dashboard/treatment-plans/{id}/installments/{installmentId}",
    ];

    // The staff routes that take an id: the clinic admin gets 404 for clinic B's id, everyone else is refused by role.
    private static readonly HashSet<string> ClinicAdminOnlyByIdRoutes =
    [
        "GET /api/v1/dashboard/doctors/{doctorId}/leaves/{leaveId}/conflicts",
        // The doctor's photo follows his row (Ahmed, Dec 20, 2026): the admin gets 404 for clinic B's id, everyone else 403.
        "PUT /api/v1/dashboard/procedures/{id}",
        "POST /api/v1/dashboard/expenses",
        // Opening a closed day again is the clinic admin's call, and clinic B's close is a 404 for him.
        "POST /api/v1/dashboard/finance/cash-close/{id}/reopen",
        // Blocking, lifting a block and cancelling the blocked patient's bookings: the clinic owner's calls.
        "POST /api/v1/dashboard/patient-blocks/{patientUserId}",
        "POST /api/v1/dashboard/patient-blocks/{patientUserId}/unblock",
        "POST /api/v1/dashboard/patient-blocks/{patientUserId}/cancel-upcoming",
        "PUT /api/v1/dashboard/permissions/members/{userId}",
        "POST /api/v1/dashboard/expenses/{id}/void",
        "POST /api/v1/dashboard/payments/{id}/method",
        // Part of a payment going back is the clinic admin's own call, closed to reception and to the visit's doctor.
        "POST /api/v1/dashboard/payments/{id}/partial-refund",
        "POST /api/v1/dashboard/lab-orders/{id}/expense",

        "POST /api/v1/dashboard/inventory/items/{id}/purchase",
        "GET /api/v1/dashboard/staff/{id}",
        "PUT /api/v1/dashboard/staff/{id}",
        "POST /api/v1/dashboard/staff/{id}/end",
        "POST /api/v1/dashboard/staff/{id}/reactivate",
        "PUT /api/v1/dashboard/staff/{id}/link",
        "DELETE /api/v1/dashboard/staff/{id}/link",
        "DELETE /api/v1/dashboard/team/{userId}",
        "DELETE /api/v1/dashboard/staff/{id}/membership",
        "GET /api/v1/dashboard/staff/{id}/salary-history",
        "GET /api/v1/dashboard/staff/{id}/audit",
        "POST /api/v1/dashboard/attendance/check-in",
        "POST /api/v1/dashboard/attendance/check-out",
        "GET /api/v1/dashboard/attendance/schedule/{staffMemberId}",
        "PUT /api/v1/dashboard/attendance/schedule/{staffMemberId}",
        "GET /api/v1/dashboard/advances/{id}",
        "POST /api/v1/dashboard/advances",
        "POST /api/v1/dashboard/advances/{id}/cancel",
        "POST /api/v1/dashboard/payslips",
        "GET /api/v1/dashboard/payslips/suggestion",
        "GET /api/v1/dashboard/payslips/{id}",
        "PUT /api/v1/dashboard/payslips/{id}",
        "POST /api/v1/dashboard/payslips/{id}/lines",
        "POST /api/v1/dashboard/payslips/{id}/lines/{lineId}/cancel",
        "POST /api/v1/dashboard/payslips/{id}/finalize",
        "POST /api/v1/dashboard/payslips/{id}/mark-paid",
        "POST /api/v1/dashboard/payslips/{id}/reopen",
        "GET /api/v1/dashboard/payslips/{id}/print",
        "GET /api/v1/dashboard/expenses/{id}",
        "PUT /api/v1/dashboard/expenses/{id}/receipt",
        "GET /api/v1/dashboard/expenses/{id}/receipt",
        // The clinic's price list, its coupons and its recall campaigns: the admin's writes, and clinic B's
        // rows are a 404 for the admin (Ahmed, Dec 13, 2026).
        "POST /api/v1/dashboard/doctors/{id}/services",
        "PUT /api/v1/dashboard/doctors/{id}/services/{serviceId}",
        "DELETE /api/v1/dashboard/doctors/{id}/services/{serviceId}",
        "PUT /api/v1/dashboard/coupons/{id}",
        "DELETE /api/v1/dashboard/coupons/{id}",
        // The clinic's own patient list: taking a person off it is the admin's call (F6.1, issue #290).
        "DELETE /api/v1/dashboard/patients/roster/{rosterId}",
        "PUT /api/v1/dashboard/recall-campaigns/{id}",
        "DELETE /api/v1/dashboard/recall-campaigns/{id}",
        "POST /api/v1/dashboard/recall-campaigns/{id}/send-now",
    ];

    // Routes that take no other clinic's id at all: they must succeed on the caller's own clinic and never touch clinic B.
    private static readonly HashSet<string> OwnClinicRoutes =
    [
        "POST /api/v1/dashboard/inventory/items",
        "GET /api/v1/dashboard/clinic",
        "PUT /api/v1/dashboard/clinic",
        "POST /api/v1/dashboard/holidays",
        "POST /api/v1/dashboard/holidays/import-egypt",
        "POST /api/v1/dashboard/coupons",
        "POST /api/v1/dashboard/recall-campaigns",
        "POST /api/v1/dashboard/working-hours-templates",
    ];

    private MoonlightApiFactory _factory = null!;
    private TestWorld _world = null!;
    private Clinic _clinicA = null!;
    private Clinic _clinicB = null!;
    private Doctor _doctorB = null!;
    private Service _serviceB = null!;
    private Slot _slotB = null!;
    private Session _staffA = null!;
    private Session _adminA = null!;
    private Session _doctorA = null!;
    private Session _patientB = null!;
    private Guid _appointmentB;
    private Guid _paymentB;
    private Guid _couponB;
    private Guid _rosterB;

    private Guid _procedureB;
    private Guid _holidayB;

    // A fixed date, well clear of the imported Egyptian holidays and of the clock. The holidays POST below runs once per
    // actor, and it used to be the clock plus 40 days: on 15 Dec 2026 that is 2027-01-25, which import-egypt brings in as
    // Revolution Day, so the clinic admin's own POST hit a date that already existed and answered 400.
    private static readonly DateOnly HolidayPostDate = new(2030, 2, 20);
    private Guid _templateB;
    private Guid _recordB;
    private Guid _toothB;

    private Guid _cashCloseB;
    private Guid _prescriptionTemplateB;

    private Guid _planB;

    private Guid _planStageB;

    private Guid _planItemB;

    private Guid _planInstallmentB;

    private Guid _planPaymentB;
    private Guid _reviewB;
    private Guid _campaignB;
    private Guid _waitingB;
    private Guid _providerId;
    private Guid _staffB;
    private Guid _advanceB;
    private Guid _payslipB;
    private Guid _payslipLineB;
    private Guid _expenseCategoryB;
    private Guid _expenseB;

    public async Task InitializeAsync()
    {
        // The clinic's link route answers 409 until the deployment has a website domain, and this test wants the route
        // to reach its clinic check, so the host gets a real domain the way ClinicLinkTests gives it one.
        _factory = new MoonlightApiFactory(
            db.ConnectionString,
            configureServices: services => services.AddSingleton(TestClinicConfig.WithDomain("drbooking.test")));
        _world = new TestWorld(_factory);
        // Every route must reach its scope guard, not stop at a feature switch.
        var features = _factory.Services.GetRequiredService<FeatureService>();
        var all = features.Current.Features.ToDictionary(f => f.Key, _ => true);
        features.Apply(all, FeatureSources.Console, DateTime.UtcNow);
        _clinicA = await _world.NewClinicAsync("A");
        _clinicB = await _world.NewClinicAsync("B");
        _doctorB = await _world.NewDoctorAsync(_clinicB, "Doc B");
        _serviceB = await _world.NewServiceAsync(_doctorB);
        _slotB = await _world.NewSlotAsync(_doctorB, TimeSpan.FromHours(5));
        _staffA = await _world.LoginAsync(await _world.NewStaffAsync(_clinicA));
        _adminA = await _world.LoginAsync(await _world.NewStaffAsync(_clinicA, isAdmin: true));
        var doctorA = await _world.NewDoctorAsync(_clinicA, "Doc A");
        _doctorA = await _world.LoginAsync(await _world.WithDbAsync(d => d.Users.FirstAsync(u => u.Id == doctorA.UserId)));
        _staffB = await _world.WithDbAsync(async d =>
        {
            var row = new StaffMember
            {
                ClinicId = _clinicB.Id,
                FullName = "B staff",
                JobTitle = "Assistant",
                MonthlySalaryEgp = 5000m,
                HiredOn = DateOnly.FromDateTime(_factory.Clock.UtcNow),
                Status = StaffStatus.Active,
                CreatedAt = _factory.Clock.UtcNow,
                UpdatedAt = _factory.Clock.UtcNow,
            };
            d.StaffMembers.Add(row);
            await d.SaveChangesAsync();

            // Money clinic B handed its own staff: clinic A must never reach it.
            var advance = new StaffAdvance
            {
                ClinicId = _clinicB.Id,
                StaffMemberId = row.Id,
                AmountEgp = 700m,
                GivenOn = DateOnly.FromDateTime(_factory.Clock.UtcNow),
                Status = AdvanceStatus.Open,
                CreatedByUserId = row.Id,
                CreatedAt = _factory.Clock.UtcNow,
                UpdatedAt = _factory.Clock.UtcNow,
            };
            d.StaffAdvances.Add(advance);
            await d.SaveChangesAsync();
            _advanceB = advance.Id;

            // Clinic B's own payslip, with a bonus line: clinic A must never reach it either.
            var payslip = new Payslip
            {
                ClinicId = _clinicB.Id,
                StaffMemberId = row.Id,
                PeriodYear = _factory.Clock.UtcNow.Year,
                PeriodMonth = _factory.Clock.UtcNow.Month,
                BaseSalaryEgp = 5000m,
                Status = PayslipStatus.Draft,
                CreatedByUserId = row.Id,
                CreatedAt = _factory.Clock.UtcNow,
                UpdatedAt = _factory.Clock.UtcNow,
            };
            d.Payslips.Add(payslip);
            await d.SaveChangesAsync();
            var line = new PayslipLine
            {
                ClinicId = _clinicB.Id,
                PayslipId = payslip.Id,
                Kind = PayslipLineKind.Bonus,
                AmountEgp = 100m,
                Reason = "clinic B bonus",
                CreatedByUserId = row.Id,
                CreatedAt = _factory.Clock.UtcNow,
            };
            d.PayslipLines.Add(line);
            await d.SaveChangesAsync();
            _payslipB = payslip.Id;
            _payslipLineB = line.Id;

            // Clinic B's own expenses: a category of its own and a row it spent.
            var category = new ClinicExpenseCategory
            {
                ClinicId = _clinicB.Id,
                Name = "Clinic B supplies",
                IsSystem = false,
                CreatedByUserId = row.Id,
                CreatedAt = _factory.Clock.UtcNow,
            };
            d.ClinicExpenseCategories.Add(category);
            await d.SaveChangesAsync();
            var expense = new ClinicExpense
            {
                ClinicId = _clinicB.Id,
                CategoryId = category.Id,
                AmountEgp = 250m,
                SpentOn = DateOnly.FromDateTime(_factory.Clock.UtcNow),
                Note = "clinic B spending",
                Status = ExpenseStatus.Recorded,
                CreatedByUserId = row.Id,
                CreatedAt = _factory.Clock.UtcNow,
                UpdatedAt = _factory.Clock.UtcNow,
            };
            d.ClinicExpenses.Add(expense);
            await d.SaveChangesAsync();
            _expenseCategoryB = category.Id;
            _expenseB = expense.Id;
            return row.Id;
        });
        _patientB = await _world.NewPatientAsync();
        _appointmentB = await _world.BookAsync(_patientB, _slotB);
        var patientBUserId = _patientB.User!.Id;
        _rosterB = await _world.WithDbAsync(async d =>
        {
            var row = new ClinicPatient
            {
                ClinicId = _clinicB.Id,
                DisplayName = "Clinic B roster",
                Phone = "+201099999991",
                Source = ClinicPatientSource.Import,
                AddedByUserId = patientBUserId,
                AddedAt = _factory.Clock.UtcNow,
            };
            d.ClinicPatients.Add(row);
            await d.SaveChangesAsync();
            return row.Id;
        });

        await _world.WithDbAsync(async d =>
        {
            var now = _factory.Clock.UtcNow;
            var payment = new Payment
            {
                ClinicId = _clinicB.Id,
                AppointmentId = _appointmentB,
                AmountEgp = 300m,
                Status = PaymentStatus.Paid,
                Method = PaymentMethod.Cash,
                Provider = "cash",
                CreatedAt = now,
                PaidAt = now,
            };
            var coupon = new Coupon
            {
                ClinicId = _clinicB.Id,
                Code = "ISOB10",
                TitleAr = "خصم",
                TitleEn = "Discount",
                DiscountType = CouponDiscountType.Fixed,
                Value = 10m,
                ValidFrom = DateOnly.FromDateTime(now).AddDays(-1),
                ValidTo = DateOnly.FromDateTime(now).AddDays(30),
                PerPatientLimit = 1,
                IsPublic = true,
                IsActive = true,
                CreatedAt = now,
            };
            var holiday = new ClinicHoliday
            {
                ClinicId = _clinicB.Id,
                Date = DateOnly.FromDateTime(now).AddDays(20),
                NameAr = "عطلة",
                NameEn = "Holiday",
                Source = HolidaySource.Manual,
            };
            var template = new WorkingHoursTemplate
            {
                ClinicId = _clinicB.Id,
                Name = "Template B",
                SlotMinutes = 30,
            };
            var record = new PatientRecordEntry
            {
                PatientUserId = patientBUserId,
                ClinicId = _clinicB.Id,
                AuthorUserId = _doctorB.UserId,
                Kind = RecordKind.Note,
                Title = "Record B",
                CreatedAt = now,
                UpdatedAt = now,
            };
            var tooth = new ToothEntry
            {
                PatientUserId = patientBUserId,
                ClinicId = _clinicB.Id,
                DoctorId = _doctorB.Id,
                AuthorUserId = _doctorB.UserId,
                Tooth = 11,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var review = new Review
            {
                ClinicId = _clinicB.Id,
                AppointmentId = _appointmentB,
                DoctorId = _doctorB.Id,
                PatientUserId = patientBUserId,
                Rating = 5,
                Comment = "great",
                CreatedAt = now,
            };
            var campaign = new RecallCampaign
            {
                ClinicId = _clinicB.Id,
                Name = "Campaign B",
                MessageAr = "رسالة",
                MessageEn = "message",
                Channel = RecallChannel.WhatsApp,
                MonthsSinceLastVisit = 6,
                CreatedAt = now,
            };
            var waiting = new WaitingListEntry
            {
                ClinicId = _clinicB.Id,
                PatientUserId = patientBUserId,
                DoctorId = _doctorB.Id,
                Date = DateOnly.FromDateTime(now).AddDays(3),
                CreatedAt = now,
            };
            var procedure = new ClinicProcedure
            {
                ClinicId = _clinicB.Id,
                NameAr = "حشو",
                NameEn = "Filling B",
                PriceEgp = 400m,
                IsActive = true,
                SortOrder = 0,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var provider = new InsuranceProvider { NameAr = "تأمين", NameEn = "Insurer" };

            d.ClinicAuditLog.Add(ClinicAudit.Record(_clinicB.Id, patientBUserId, DeletedPatientHistory.NoticeEntity, _appointmentB, DeletedPatientHistory.NoticeAction, now));
            d.Payments.Add(payment);
            d.Coupons.Add(coupon);
            d.ClinicHolidays.Add(holiday);
            d.WorkingHoursTemplates.Add(template);
            d.PatientRecordEntries.Add(record);
            d.ToothEntries.Add(tooth);
            d.Reviews.Add(review);
            d.RecallCampaigns.Add(campaign);
            d.WaitingListEntries.Add(waiting);
            var plan = new TreatmentPlan
            {
                ClinicId = _clinicB.Id,
                PatientUserId = patientBUserId,
                DoctorId = _doctorB.Id,
                Title = "خطة علاج ب",
                Status = TreatmentPlanStatus.Active,
                CreatedByUserId = patientBUserId,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var planStage = new TreatmentPlanStage
            {
                ClinicId = _clinicB.Id,
                PlanId = plan.Id,
                Title = "المرحلة الأولى",
                SortOrder = 0,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var planItem = new TreatmentPlanItem
            {
                ClinicId = _clinicB.Id,
                PlanId = plan.Id,
                StageId = planStage.Id,
                ProcedureId = procedure.Id,
                NameAr = "حشو",
                NameEn = "Filling B",
                PriceEgp = 400m,
                Quantity = 1,
                CreatedAt = now,
                UpdatedAt = now,
            };
            var planInstallment = new TreatmentPlanInstallment
            {
                ClinicId = _clinicB.Id,
                PlanId = plan.Id,
                SortOrder = 0,
                AmountEgp = 400m,
                DueOn = DateOnly.FromDateTime(now),
                CreatedAt = now,
                UpdatedAt = now,
            };
            var planPayment = new TreatmentPlanPayment
            {
                ClinicId = _clinicB.Id,
                PlanId = plan.Id,
                InstallmentId = planInstallment.Id,
                AmountEgp = 100m,
                Method = PlanPaymentMethod.Cash,
                PaidOn = DateOnly.FromDateTime(now),
                RecordedByUserId = patientBUserId,
                CreatedAt = now,
            };
            planInstallment.Payments.Add(planPayment);
            plan.Installments.Add(planInstallment);
            planStage.Items.Add(planItem);
            plan.Stages.Add(planStage);
            d.TreatmentPlans.Add(plan);
            d.ClinicProcedures.Add(procedure);
            var cashClose = new CashClose
            {
                ClinicId = _clinicB.Id,
                BusinessDate = DateOnly.FromDateTime(now).AddDays(-1),
                ExpectedCashEgp = 100m,
                CountedCashEgp = 100m,
                DifferenceEgp = 0m,
                CashPaymentsEgp = 100m,
                ClosedByUserId = _doctorB.UserId,
                ClosedAt = now,
            };
            d.CashCloses.Add(cashClose);
            var prescriptionTemplate = new PrescriptionTemplate
            {
                ClinicId = _clinicB.Id,
                DoctorId = _doctorB.Id,
                Name = "قالب B",
                CreatedBy = _doctorB.UserId,
                CreatedAt = now,
                UpdatedAt = now,
            };
            prescriptionTemplate.Items.Add(new PrescriptionTemplateItem { TemplateId = prescriptionTemplate.Id, SortOrder = 0, Drug = "Paracetamol" });
            d.PrescriptionTemplates.Add(prescriptionTemplate);
            d.InsuranceProviders.Add(provider);
            await d.SaveChangesAsync();

            _paymentB = payment.Id;
            _couponB = coupon.Id;
            _holidayB = holiday.Id;
            _templateB = template.Id;
            _recordB = record.Id;
            _toothB = tooth.Id;
            _cashCloseB = cashClose.Id;
            _planB = plan.Id;
            _planStageB = planStage.Id;
            _planItemB = planItem.Id;
            _planInstallmentB = planInstallment.Id;
            _planPaymentB = planPayment.Id;
            _reviewB = review.Id;
            _campaignB = campaign.Id;
            _waitingB = waiting.Id;
            _providerId = provider.Id;
            _procedureB = procedure.Id;
            _prescriptionTemplateB = prescriptionTemplate.Id;
            return 0;
        });
    }

    public async Task DisposeAsync() => await _factory.DisposeAsync();

    private string ApptB => $"/api/v1/dashboard/appointments/{_appointmentB}";

    private string DoctorB => $"/api/v1/dashboard/doctors/{_doctorB.Id}";

    private string PatientB => $"/api/v1/dashboard/patients/{_patientB.User!.Id}";

    private enum Actor { Reception, ClinicAdmin, Doctor }

    private Dictionary<string, Func<Session, Task<Resp>>> Cases(int run = 0)
    {
        var slotStart = _factory.Clock.SlotStart(TimeSpan.FromHours(9));
        var couponBody = new Dictionary<string, object?>
        {
            ["code"] = $"ISO{run}X20",
            ["titleAr"] = "خصم",
            ["titleEn"] = "Discount",
            ["discountType"] = "Fixed",
            ["value"] = 20,
            ["validFrom"] = DateOnly.FromDateTime(_factory.Clock.UtcNow).AddDays(-1).ToString("yyyy-MM-dd"),
            ["validTo"] = DateOnly.FromDateTime(_factory.Clock.UtcNow).AddDays(30).ToString("yyyy-MM-dd"),
            ["perPatientLimit"] = 1,
            ["isPublic"] = true,
            ["isActive"] = true,
        };

        return new Dictionary<string, Func<Session, Task<Resp>>>
        {
            // appointments
            ["GET /api/v1/dashboard/appointments"] = s => s.GetAsync("/api/v1/dashboard/appointments"),
            ["GET /api/v1/dashboard/appointments/deletion-notices"] = s => s.GetAsync("/api/v1/dashboard/appointments/deletion-notices"),
            ["GET /api/v1/dashboard/visits/open"] = s => s.GetAsync("/api/v1/dashboard/visits/open"),
            ["GET /api/v1/dashboard/visits/due-back"] = s => s.GetAsync("/api/v1/dashboard/visits/due-back"),
            ["GET /api/v1/dashboard/appointments/queue"] = s => s.GetAsync("/api/v1/dashboard/appointments/queue"),
            ["GET /api/v1/dashboard/appointments/{id}"] = s => s.GetAsync(ApptB),
            ["POST /api/v1/dashboard/appointments"] = s => s.PostAsync("/api/v1/dashboard/appointments", new { slotId = _slotB.Id, patientPhone = TestWorld.NewPhone(), patientName = "P" }),
            ["POST /api/v1/dashboard/appointments/{id}/reschedule"] = s => s.PostAsync($"{ApptB}/reschedule", new { slotId = _slotB.Id }),
            ["POST /api/v1/dashboard/appointments/{id}/cancel"] = s => s.PostAsync($"{ApptB}/cancel"),
            ["POST /api/v1/dashboard/appointments/{id}/approve"] = s => s.PostAsync($"{ApptB}/approve"),
            ["POST /api/v1/dashboard/appointments/{id}/reject"] = s => s.PostAsync($"{ApptB}/reject"),
            ["POST /api/v1/dashboard/appointments/{id}/complete"] = s => s.PostAsync($"{ApptB}/complete"),
            ["POST /api/v1/dashboard/appointments/{id}/no-show"] = s => s.PostAsync($"{ApptB}/no-show"),
            ["GET /api/v1/dashboard/appointments/{id}/video"] = s => s.GetAsync($"{ApptB}/video"),
            ["POST /api/v1/dashboard/appointments/{id}/check-in"] = s => s.PostAsync($"{ApptB}/check-in"),
            ["POST /api/v1/dashboard/appointments/{id}/start"] = s => s.PostAsync($"{ApptB}/start"),
            ["POST /api/v1/dashboard/appointments/{id}/correct-status"] = s => s.PostAsync($"{ApptB}/correct-status", new { toStatus = "NoShow", reason = "x" }),
            ["POST /api/v1/dashboard/appointments/{id}/mark-paid"] = s => s.PostAsync($"{ApptB}/mark-paid"),
            ["POST /api/v1/dashboard/appointments/{id}/insurance"] = s => s.PostAsync($"{ApptB}/insurance", new { status = "Approved" }),

            // doctors, services, slots
            ["GET /api/v1/dashboard/doctors"] = s => s.GetAsync("/api/v1/dashboard/doctors"),
            ["POST /api/v1/dashboard/doctors"] = s => s.PostAsync("/api/v1/dashboard/doctors", new { phone = $"+20101000{run:D4}", nameAr = "دكتور", specialtyId = ReferenceData.GeneralDentistryId }),
            ["GET /api/v1/dashboard/doctors/{id}"] = s => s.GetAsync(DoctorB),
            ["PUT /api/v1/dashboard/doctors/{id}"] = s => s.PutAsync(DoctorB, new { nameAr = "x", nameEn = "x", specialtyId = ReferenceData.GeneralDentistryId }),
            ["PUT /api/v1/dashboard/doctors/{id}/photo"] = s => MultipartAsync(s, HttpMethod.Put, $"{DoctorB}/photo", Png, "photo.png", "image/png"),
            ["DELETE /api/v1/dashboard/doctors/{id}/photo"] = s => s.DeleteAsync($"{DoctorB}/photo"),
            ["GET /api/v1/dashboard/doctors/{id}/verification"] = s => s.GetAsync($"{DoctorB}/verification"),
            ["PUT /api/v1/dashboard/doctors/{id}/verification"] = s => MultipartAsync(s, HttpMethod.Put, $"{DoctorB}/verification", Png, "card.png", "image/png"),
            ["GET /api/v1/dashboard/doctors/{id}/verification/card"] = s => s.GetAsync($"{DoctorB}/verification/card"),
            ["GET /api/v1/dashboard/doctors/{id}/services"] = s => s.GetAsync($"{DoctorB}/services"),
            ["POST /api/v1/dashboard/doctors/{id}/services"] = s => s.PostAsync($"{DoctorB}/services", new { nameAr = "x", nameEn = "x", durationMinutes = 30 }),
            ["PUT /api/v1/dashboard/doctors/{id}/services/{serviceId}"] = s => s.PutAsync($"{DoctorB}/services/{_serviceB.Id}", new { nameAr = "x", nameEn = "x", durationMinutes = 30 }),
            ["DELETE /api/v1/dashboard/doctors/{id}/services/{serviceId}"] = s => s.DeleteAsync($"{DoctorB}/services/{_serviceB.Id}"),
            ["GET /api/v1/dashboard/doctors/{id}/slots"] = s => s.GetAsync($"{DoctorB}/slots?from={DateOnly.FromDateTime(_factory.Clock.UtcNow):yyyy-MM-dd}&to={DateOnly.FromDateTime(_factory.Clock.UtcNow).AddDays(2):yyyy-MM-dd}"),
            ["POST /api/v1/dashboard/doctors/{id}/slots"] = s => s.PostAsync($"{DoctorB}/slots", new { startsAt = slotStart, endsAt = slotStart.AddMinutes(30) }),
            ["POST /api/v1/dashboard/doctors/{id}/slots/bulk"] = s => s.PostAsync($"{DoctorB}/slots/bulk", new
            {
                fromDate = DateOnly.FromDateTime(_factory.Clock.UtcNow).AddDays(1).ToString("yyyy-MM-dd"),
                toDate = DateOnly.FromDateTime(_factory.Clock.UtcNow).AddDays(2).ToString("yyyy-MM-dd"),
                daysOfWeek = new[] { "Sunday", "Monday" },
                startTime = "09:00",
                endTime = "17:00",
                slotMinutes = 30,
            }),
            ["POST /api/v1/dashboard/doctors/{id}/slots/{slotId}/block"] = s => s.PostAsync($"{DoctorB}/slots/{_slotB.Id}/block"),
            ["POST /api/v1/dashboard/doctors/{id}/slots/{slotId}/unblock"] = s => s.PostAsync($"{DoctorB}/slots/{_slotB.Id}/unblock"),
            ["DELETE /api/v1/dashboard/doctors/{id}/slots/{slotId}"] = s => s.DeleteAsync($"{DoctorB}/slots/{_slotB.Id}"),
            ["DELETE /api/v1/dashboard/doctors/{id}/slots"] = s => s.DeleteAsync($"{DoctorB}/slots?from={DateOnly.FromDateTime(_factory.Clock.UtcNow):yyyy-MM-dd}&to={DateOnly.FromDateTime(_factory.Clock.UtcNow).AddDays(2):yyyy-MM-dd}"),
            ["POST /api/v1/dashboard/doctors/{id}/slots/apply-template"] = s => s.PostAsync($"{DoctorB}/slots/apply-template", new { templateId = _templateB }),
            ["PUT /api/v1/dashboard/doctors/{id}/insurance-providers"] = s => s.PutAsync($"{DoctorB}/insurance-providers", new { providerIds = new[] { _providerId } }),

            // clinic, holidays, templates, waiting list, messages, payments
            ["GET /api/v1/dashboard/clinic"] = s => s.GetAsync("/api/v1/dashboard/clinic"),
            ["PUT /api/v1/dashboard/clinic"] = s => s.PutAsync("/api/v1/dashboard/clinic", new { nameAr = "x", nameEn = "x", addressAr = "a", addressEn = "a", city = "Cairo", phone = "+20221111111" }),
            // Each upload is followed by its delete, so the run leaves no file behind in the caller's own clinic.
            ["PUT /api/v1/dashboard/clinic/logo"] = s => MultipartAsync(s, HttpMethod.Put, "/api/v1/dashboard/clinic/logo", Png, "logo.png", "image/png"),
            ["DELETE /api/v1/dashboard/clinic/logo"] = s => s.DeleteAsync("/api/v1/dashboard/clinic/logo"),
            ["PUT /api/v1/dashboard/clinic/cover"] = s => MultipartAsync(s, HttpMethod.Put, "/api/v1/dashboard/clinic/cover", Png, "cover.png", "image/png"),
            ["DELETE /api/v1/dashboard/clinic/cover"] = s => s.DeleteAsync("/api/v1/dashboard/clinic/cover"),
            ["GET /api/v1/dashboard/holidays"] = s => s.GetAsync("/api/v1/dashboard/holidays"),
            ["POST /api/v1/dashboard/holidays"] = s => s.PostAsync("/api/v1/dashboard/holidays", new { date = HolidayPostDate.AddDays(run).ToString("yyyy-MM-dd"), nameAr = "ع", nameEn = "h" }),
            ["DELETE /api/v1/dashboard/holidays/{id}"] = s => s.DeleteAsync($"/api/v1/dashboard/holidays/{_holidayB}"),
            ["POST /api/v1/dashboard/holidays/import-egypt"] = s => s.PostAsync("/api/v1/dashboard/holidays/import-egypt", new { year = 2027 }),
            ["GET /api/v1/dashboard/holidays/{id}/conflicts"] = s => s.GetAsync($"/api/v1/dashboard/holidays/{_holidayB}/conflicts"),
            ["GET /api/v1/dashboard/working-hours-templates"] = s => s.GetAsync("/api/v1/dashboard/working-hours-templates"),
            ["POST /api/v1/dashboard/working-hours-templates"] = s => s.PostAsync("/api/v1/dashboard/working-hours-templates", new { name = $"t{run}", slotMinutes = 30, rules = new[] { new { dayOfWeek = "Sunday", start = "09:00", end = "17:00" } } }),
            ["PUT /api/v1/dashboard/working-hours-templates/{id}"] = s => s.PutAsync($"/api/v1/dashboard/working-hours-templates/{_templateB}", new { name = $"t{run}b", slotMinutes = 30, rules = new[] { new { dayOfWeek = "Sunday", start = "09:00", end = "17:00" } } }),
            ["DELETE /api/v1/dashboard/working-hours-templates/{id}"] = s => s.DeleteAsync($"/api/v1/dashboard/working-hours-templates/{_templateB}"),
            ["GET /api/v1/dashboard/waiting-list"] = s => s.GetAsync("/api/v1/dashboard/waiting-list"),
            ["POST /api/v1/dashboard/waiting-list/{id}/notify"] = s => s.PostAsync($"/api/v1/dashboard/waiting-list/{_waitingB}/notify"),
            ["GET /api/v1/dashboard/messages"] = s => s.GetAsync("/api/v1/dashboard/messages"),
            ["GET /api/v1/dashboard/payments"] = s => s.GetAsync("/api/v1/dashboard/payments"),
            ["GET /api/v1/dashboard/payments/plan"] = s => s.GetAsync("/api/v1/dashboard/payments/plan"),
            ["POST /api/v1/dashboard/payments/{id}/refund"] = s => s.PostAsync($"/api/v1/dashboard/payments/{_paymentB}/refund", new { reason = "x" }),
            ["POST /api/v1/dashboard/payments/{id}/method"] = s => s.PostAsync($"/api/v1/dashboard/payments/{_paymentB}/method", new { method = "Wallet" }),
            ["GET /api/v1/dashboard/settings/plan-discount"] = s => s.GetAsync("/api/v1/dashboard/settings/plan-discount"),
            ["PUT /api/v1/dashboard/settings/plan-discount"] = s => s.PutAsync("/api/v1/dashboard/settings/plan-discount", new { maxPercent = 20 }),
            ["POST /api/v1/dashboard/treatment-plans/{id}/discount"] = s => s.PostAsync($"/api/v1/dashboard/treatment-plans/{_planB}/discount", new { percent = 10, reason = "عميل قديم" }),
            ["DELETE /api/v1/dashboard/treatment-plans/{id}/discount"] = s => s.DeleteAsync($"/api/v1/dashboard/treatment-plans/{_planB}/discount"),
            ["GET /api/v1/dashboard/settings/no-show"] = s => s.GetAsync("/api/v1/dashboard/settings/no-show"),
            ["PUT /api/v1/dashboard/settings/no-show"] = s => s.PutAsync("/api/v1/dashboard/settings/no-show", new { limit = 3, windowMonths = 6, autoBlock = false }),
            ["POST /api/v1/dashboard/payments/{id}/partial-refund"] = s => s.PostAsync($"/api/v1/dashboard/payments/{_paymentB}/partial-refund", new { amountEgp = 1m, reason = "x" }),
            ["GET /api/v1/dashboard/payments/{id}/receipt"] = s => s.GetAsync($"/api/v1/dashboard/payments/{_paymentB}/receipt"),

            // insurance providers (platform-wide rows, clinic-scoped actions)
            ["GET /api/v1/dashboard/insurance-providers"] = s => s.GetAsync("/api/v1/dashboard/insurance-providers"),
            ["POST /api/v1/dashboard/insurance-providers"] = s => s.PostAsync("/api/v1/dashboard/insurance-providers", new { nameAr = "ت", nameEn = "p" }),
            ["PUT /api/v1/dashboard/insurance-providers/{id}"] = s => s.PutAsync($"/api/v1/dashboard/insurance-providers/{_providerId}", new { nameAr = "ت", nameEn = "p" }),
            ["DELETE /api/v1/dashboard/insurance-providers/{id}"] = s => s.DeleteAsync($"/api/v1/dashboard/insurance-providers/{_providerId}"),

            // patients, records, chart
            ["GET /api/v1/dashboard/clinic/link"] = s => s.GetAsync("/api/v1/dashboard/clinic/link"),
            ["GET /api/v1/dashboard/clinic/link/qr.png"] = s => s.GetAsync("/api/v1/dashboard/clinic/link/qr.png"),
            ["GET /api/v1/dashboard/clinic/link/qr.svg"] = s => s.GetAsync("/api/v1/dashboard/clinic/link/qr.svg"),
            ["GET /api/v1/dashboard/clinic/features"] = s => s.GetAsync("/api/v1/dashboard/clinic/features"),
            ["PUT /api/v1/dashboard/clinic/features"] = s => s.PutAsync("/api/v1/dashboard/clinic/features", new { features = new Dictionary<string, bool?> { ["dentalChart"] = true } }),
            ["GET /api/v1/dashboard/lab-orders"] = s => s.GetAsync("/api/v1/dashboard/lab-orders"),
            ["POST /api/v1/dashboard/lab-orders"] = s => s.PostAsync("/api/v1/dashboard/lab-orders", new { patientUserId = _patientB.User!.Id, workType = "Crown" }),
            ["PUT /api/v1/dashboard/lab-orders/{id}"] = s => s.PutAsync($"/api/v1/dashboard/lab-orders/{Guid.NewGuid()}", new { patientUserId = _patientB.User!.Id, workType = "Crown" }),
            ["POST /api/v1/dashboard/lab-orders/{id}/status"] = s => s.PostAsync($"/api/v1/dashboard/lab-orders/{Guid.NewGuid()}/status", new { status = "Sent" }),
            ["POST /api/v1/dashboard/lab-orders/{id}/expense"] = s => s.PostAsync($"/api/v1/dashboard/lab-orders/{Guid.NewGuid()}/expense", new { }),

            ["GET /api/v1/dashboard/inventory/items"] = s => s.GetAsync("/api/v1/dashboard/inventory/items"),
            ["POST /api/v1/dashboard/inventory/items"] = s => s.PostAsync("/api/v1/dashboard/inventory/items", new { name = "Composite", unit = "box", quantity = 1, minQuantity = 0 }),
            ["PUT /api/v1/dashboard/inventory/items/{id}"] = s => s.PutAsync($"/api/v1/dashboard/inventory/items/{Guid.NewGuid()}", new { name = "Composite", unit = "box", minQuantity = 0 }),
            ["POST /api/v1/dashboard/inventory/items/{id}/movements"] = s => s.PostAsync($"/api/v1/dashboard/inventory/items/{Guid.NewGuid()}/movements", new { kind = "In", quantity = 1 }),
            ["GET /api/v1/dashboard/inventory/items/{id}/movements"] = s => s.GetAsync($"/api/v1/dashboard/inventory/items/{Guid.NewGuid()}/movements"),
            ["POST /api/v1/dashboard/inventory/items/{id}/purchase"] = s => s.PostAsync($"/api/v1/dashboard/inventory/items/{Guid.NewGuid()}/purchase", new { quantity = 1, totalCostEgp = 10 }),
            ["GET /api/v1/dashboard/lab-orders"] = s => s.GetAsync("/api/v1/dashboard/lab-orders"),
            ["POST /api/v1/dashboard/lab-orders"] = s => s.PostAsync("/api/v1/dashboard/lab-orders", new { patientUserId = _patientB.User!.Id, workType = "Crown" }),
            ["PUT /api/v1/dashboard/lab-orders/{id}"] = s => s.PutAsync($"/api/v1/dashboard/lab-orders/{Guid.NewGuid()}", new { patientUserId = _patientB.User!.Id, workType = "Crown" }),
            ["POST /api/v1/dashboard/lab-orders/{id}/status"] = s => s.PostAsync($"/api/v1/dashboard/lab-orders/{Guid.NewGuid()}/status", new { status = "Sent" }),
            ["POST /api/v1/dashboard/lab-orders/{id}/expense"] = s => s.PostAsync($"/api/v1/dashboard/lab-orders/{Guid.NewGuid()}/expense", new { }),
            ["GET /api/v1/dashboard/clinic/features"] = s => s.GetAsync("/api/v1/dashboard/clinic/features"),
            ["PUT /api/v1/dashboard/clinic/features"] = s => s.PutAsync("/api/v1/dashboard/clinic/features", new { features = new Dictionary<string, bool?> { ["dentalChart"] = true } }),
            ["GET /api/v1/dashboard/patients"] = s => s.GetAsync("/api/v1/dashboard/patients"),
            ["GET /api/v1/dashboard/patients/balances"] = s => s.GetAsync("/api/v1/dashboard/patients/balances"),
            ["POST /api/v1/dashboard/patients/{userId}/payments"] = s => s.PostAsync($"{PatientB}/payments", new { amountEgp = 100m }),
            ["GET /api/v1/dashboard/patients/{userId}"] = s => s.GetAsync(PatientB),
            ["GET /api/v1/dashboard/patients/{userId}/access-log"] = s => s.GetAsync($"{PatientB}/access-log"),
            ["PUT /api/v1/dashboard/patients/{userId}/medical-info"] = s => s.PutAsync($"{PatientB}/medical-info", new { bloodType = "A+" }),
            ["POST /api/v1/dashboard/patients/{userId}/records"] = s => s.PostAsync($"{PatientB}/records", new { kind = "Note", title = "Note title", body = "body", visibleToPatient = true }),
            ["PUT /api/v1/dashboard/records/{id}"] = s => s.PutAsync($"/api/v1/dashboard/records/{_recordB}", new { kind = "Note", title = "Note title", body = "body", visibleToPatient = true }),
            ["DELETE /api/v1/dashboard/records/{id}"] = s => s.DeleteAsync($"/api/v1/dashboard/records/{_recordB}"),
            ["PUT /api/v1/dashboard/records/{id}/attachment"] = s => MultipartAsync(s, HttpMethod.Put, $"/api/v1/dashboard/records/{_recordB}/attachment", Pdf, "scan.pdf", "application/pdf"),
            ["GET /api/v1/dashboard/records/{id}/attachment"] = s => s.GetAsync($"/api/v1/dashboard/records/{_recordB}/attachment"),
            ["GET /api/v1/dashboard/patients/{userId}/chart"] = s => s.GetAsync($"{PatientB}/chart"),
            ["POST /api/v1/dashboard/patients/{userId}/chart"] = s => s.PostAsync($"{PatientB}/chart", new { tooth = 11, condition = "Caries" }),
            ["PUT /api/v1/dashboard/chart/{id}"] = s => s.PutAsync($"/api/v1/dashboard/chart/{_toothB}", new { tooth = 11, condition = "Caries" }),
            ["DELETE /api/v1/dashboard/chart/{id}"] = s => s.DeleteAsync($"/api/v1/dashboard/chart/{_toothB}"),
            // prescription templates: the doctor's own list, his new template, and clinic B's id for the edit and delete.
            ["GET /api/v1/dashboard/prescription-templates"] = s => s.GetAsync("/api/v1/dashboard/prescription-templates"),
            ["POST /api/v1/dashboard/prescription-templates"] = s => s.PostAsync("/api/v1/dashboard/prescription-templates", new { name = $"قالب {run}", items = new[] { new { drug = "Paracetamol" } } }),
            ["PUT /api/v1/dashboard/prescription-templates/{id}"] = s => s.PutAsync($"/api/v1/dashboard/prescription-templates/{_prescriptionTemplateB}", new { name = $"قالب {run}", items = new[] { new { drug = "Paracetamol" } } }),
            ["DELETE /api/v1/dashboard/prescription-templates/{id}"] = s => s.DeleteAsync($"/api/v1/dashboard/prescription-templates/{_prescriptionTemplateB}"),

            // the patient's treatment plans
            ["GET /api/v1/dashboard/patients/{userId}/treatment-plans"] = s => s.GetAsync($"{PatientB}/treatment-plans"),
            ["POST /api/v1/dashboard/patients/{userId}/treatment-plans"] = s => s.PostAsync($"{PatientB}/treatment-plans", new { title = "خطة" }),
            ["GET /api/v1/dashboard/treatment-plans/{id}"] = s => s.GetAsync($"/api/v1/dashboard/treatment-plans/{_planB}"),
            ["PUT /api/v1/dashboard/treatment-plans/{id}"] = s => s.PutAsync($"/api/v1/dashboard/treatment-plans/{_planB}", new { title = "خطة" }),
            ["DELETE /api/v1/dashboard/treatment-plans/{id}"] = s => s.DeleteAsync($"/api/v1/dashboard/treatment-plans/{_planB}"),
            ["POST /api/v1/dashboard/treatment-plans/{id}/stages"] = s => s.PostAsync($"/api/v1/dashboard/treatment-plans/{_planB}/stages", new { title = "مرحلة" }),
            ["PUT /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}"] = s => s.PutAsync($"/api/v1/dashboard/treatment-plans/{_planB}/stages/{_planStageB}", new { title = "مرحلة" }),
            ["DELETE /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}"] = s => s.DeleteAsync($"/api/v1/dashboard/treatment-plans/{_planB}/stages/{_planStageB}"),
            ["POST /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}/items"] = s => s.PostAsync($"/api/v1/dashboard/treatment-plans/{_planB}/stages/{_planStageB}/items", new { procedureId = _procedureB }),
            ["PUT /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}/items/{itemId}"] = s => s.PutAsync($"/api/v1/dashboard/treatment-plans/{_planB}/stages/{_planStageB}/items/{_planItemB}", new { quantity = 2 }),
            ["DELETE /api/v1/dashboard/treatment-plans/{id}/stages/{stageId}/items/{itemId}"] = s => s.DeleteAsync($"/api/v1/dashboard/treatment-plans/{_planB}/stages/{_planStageB}/items/{_planItemB}"),

            // the plan's installments
            ["GET /api/v1/dashboard/treatment-plans/{id}/installments"] = s => s.GetAsync($"/api/v1/dashboard/treatment-plans/{_planB}/installments"),
            ["POST /api/v1/dashboard/treatment-plans/{id}/installments"] = s => s.PostAsync($"/api/v1/dashboard/treatment-plans/{_planB}/installments", new { installments = new object[] { new { amountEgp = 100, dueOn = "2027-02-01" } } }),
            ["POST /api/v1/dashboard/treatment-plans/{id}/installments/split"] = s => s.PostAsync($"/api/v1/dashboard/treatment-plans/{_planB}/installments/split", new { count = 2 }),
            ["PUT /api/v1/dashboard/treatment-plans/{id}/installments/{installmentId}"] = s => s.PutAsync($"/api/v1/dashboard/treatment-plans/{_planB}/installments/{_planInstallmentB}", new { amountEgp = 100 }),
            ["DELETE /api/v1/dashboard/treatment-plans/{id}/installments/{installmentId}"] = s => s.DeleteAsync($"/api/v1/dashboard/treatment-plans/{_planB}/installments/{_planInstallmentB}"),
            ["POST /api/v1/dashboard/treatment-plans/{id}/installments/{installmentId}/payments"] = s => s.PostAsync($"/api/v1/dashboard/treatment-plans/{_planB}/installments/{_planInstallmentB}/payments", new { amountEgp = 100 }),
            ["POST /api/v1/dashboard/treatment-plans/{id}/installments/{installmentId}/payments/{paymentId}/cancel"] = s => s.PostAsync($"/api/v1/dashboard/treatment-plans/{_planB}/installments/{_planInstallmentB}/payments/{_planPaymentB}/cancel", new { reason = "x" }),
            ["GET /api/v1/dashboard/patients/{userId}/plan-balance"] = s => s.GetAsync($"{PatientB}/plan-balance"),

            // reviews
            ["GET /api/v1/dashboard/reviews"] = s => s.GetAsync("/api/v1/dashboard/reviews"),
            ["POST /api/v1/dashboard/reviews/{id}/hide"] = s => s.PostAsync($"/api/v1/dashboard/reviews/{_reviewB}/hide"),
            ["POST /api/v1/dashboard/reviews/{id}/publish"] = s => s.PostAsync($"/api/v1/dashboard/reviews/{_reviewB}/publish"),
            ["PUT /api/v1/dashboard/reviews/{id}/reply"] = s => s.PutAsync($"/api/v1/dashboard/reviews/{_reviewB}/reply", new { reply = "thanks" }),

            // coupons
            ["GET /api/v1/dashboard/coupons"] = s => s.GetAsync("/api/v1/dashboard/coupons"),
            ["POST /api/v1/dashboard/coupons"] = s => s.PostAsync("/api/v1/dashboard/coupons", couponBody),
            ["GET /api/v1/dashboard/coupons/{id}"] = s => s.GetAsync($"/api/v1/dashboard/coupons/{_couponB}"),
            // The clinic's own offers: a list, so the proof is that none of clinic B's rows come back.
            ["GET /api/v1/dashboard/offers"] = s => s.GetAsync("/api/v1/dashboard/offers"),
            // The clinic's price list: a list, so the proof is that none of clinic B's treatments come back.
            ["GET /api/v1/dashboard/procedures"] = s => s.GetAsync("/api/v1/dashboard/procedures"),
            ["POST /api/v1/dashboard/procedures"] = s =>
                s.PostAsync("/api/v1/dashboard/procedures", new { nameAr = "كشف", nameEn = "Check-up", priceEgp = 200 }),
            // Clinic B's treatment id from clinic A: a 404, never a 400 and never a write.
            ["PUT /api/v1/dashboard/procedures/{id}"] = s => s.PutAsync($"/api/v1/dashboard/procedures/{_procedureB}", new { priceEgp = 1 }),
            // Asking for the home screen on a coupon of another clinic is a 404, never a 400.
            ["POST /api/v1/dashboard/offers/{couponId}/request-home"] = s =>
                s.PostAsync($"/api/v1/dashboard/offers/{_couponB}/request-home", new { }),
            // A distinct code: the coupon of this run is already in clinic A, and a code is unique per clinic.
            ["PUT /api/v1/dashboard/coupons/{id}"] = s => s.PutAsync($"/api/v1/dashboard/coupons/{_couponB}", new Dictionary<string, object?>(couponBody) { ["code"] = $"ISOU{run}X20" }),
            ["POST /api/v1/dashboard/patients/import/preview"] = s => MultipartAsync(s, HttpMethod.Post, "/api/v1/dashboard/patients/import/preview", "name,phone\nعميل,01099990077\n"u8.ToArray(), "p.csv", "text/csv"),
            ["POST /api/v1/dashboard/patients/import"] = s => MultipartAsync(s, HttpMethod.Post, "/api/v1/dashboard/patients/import", "name,phone\nعميل,01099990077\n"u8.ToArray(), "p.csv", "text/csv"),
            ["DELETE /api/v1/dashboard/patients/roster/{rosterId}"] = s => s.DeleteAsync($"/api/v1/dashboard/patients/roster/{_rosterB}"),
            ["DELETE /api/v1/dashboard/coupons/{id}"] = s => s.DeleteAsync($"/api/v1/dashboard/coupons/{_couponB}"),
            ["GET /api/v1/dashboard/coupons/{id}/redemptions"] = s => s.GetAsync($"/api/v1/dashboard/coupons/{_couponB}/redemptions"),

            // staff
            ["GET /api/v1/dashboard/staff"] = s => s.GetAsync("/api/v1/dashboard/staff"),
            ["POST /api/v1/dashboard/staff"] = s => s.PostAsync("/api/v1/dashboard/staff", new { fullName = $"A staff {run}", jobTitle = "Assistant", monthlySalaryEgp = 4000m }),
            ["GET /api/v1/dashboard/staff/linkable"] = s => s.GetAsync("/api/v1/dashboard/staff/linkable"),
            ["GET /api/v1/dashboard/staff/{id}"] = s => s.GetAsync($"/api/v1/dashboard/staff/{_staffB}"),
            ["PUT /api/v1/dashboard/staff/{id}"] = s => s.PutAsync($"/api/v1/dashboard/staff/{_staffB}", new { jobTitle = "clinic A was here" }),
            ["POST /api/v1/dashboard/staff/{id}/end"] = s => s.PostAsync($"/api/v1/dashboard/staff/{_staffB}/end", new { endedOn = "2026-03-01" }),
            ["POST /api/v1/dashboard/staff/{id}/reactivate"] = s => s.PostAsync($"/api/v1/dashboard/staff/{_staffB}/reactivate"),
            ["PUT /api/v1/dashboard/staff/{id}/link"] = s => s.PutAsync($"/api/v1/dashboard/staff/{_staffB}/link", new { membershipId = Guid.NewGuid() }),
            ["DELETE /api/v1/dashboard/staff/{id}/link"] = s => s.DeleteAsync($"/api/v1/dashboard/staff/{_staffB}/link"),
            ["DELETE /api/v1/dashboard/team/{userId}"] = s => s.DeleteAsync($"/api/v1/dashboard/team/{_doctorB.UserId}"),
            ["DELETE /api/v1/dashboard/staff/{id}/membership"] = s => s.DeleteAsync($"/api/v1/dashboard/staff/{_staffB}/membership"),
            ["GET /api/v1/dashboard/staff/{id}/salary-history"] = s => s.GetAsync($"/api/v1/dashboard/staff/{_staffB}/salary-history"),
            ["GET /api/v1/dashboard/staff/{id}/audit"] = s => s.GetAsync($"/api/v1/dashboard/staff/{_staffB}/audit"),

            // advances: the money clinic B handed its own staff
            ["GET /api/v1/dashboard/advances"] = s => s.GetAsync("/api/v1/dashboard/advances"),
            ["GET /api/v1/dashboard/advances/balances"] = s => s.GetAsync("/api/v1/dashboard/advances/balances"),
            ["GET /api/v1/dashboard/advances/{id}"] = s => s.GetAsync($"/api/v1/dashboard/advances/{_advanceB}"),
            ["POST /api/v1/dashboard/advances"] = s => s.PostAsync("/api/v1/dashboard/advances", new { staffMemberId = _staffB, amountEgp = 500m }),
            ["POST /api/v1/dashboard/advances/{id}/cancel"] = s => s.PostAsync($"/api/v1/dashboard/advances/{_advanceB}/cancel", new { reason = "clinic A was here" }),

            // payslips: the month clinic B recorded for its own staff
            ["GET /api/v1/dashboard/payslips"] = s => s.GetAsync("/api/v1/dashboard/payslips"),
            ["POST /api/v1/dashboard/payslips"] = s => s.PostAsync("/api/v1/dashboard/payslips", new { staffMemberId = _staffB }),
            ["GET /api/v1/dashboard/payslips/suggestion"] = s => s.GetAsync($"/api/v1/dashboard/payslips/suggestion?staffMemberId={_staffB}"),
            ["GET /api/v1/dashboard/payslips/{id}"] = s => s.GetAsync($"/api/v1/dashboard/payslips/{_payslipB}"),
            ["PUT /api/v1/dashboard/payslips/{id}"] = s => s.PutAsync($"/api/v1/dashboard/payslips/{_payslipB}", new { notes = "clinic A was here" }),
            ["POST /api/v1/dashboard/payslips/{id}/lines"] = s => s.PostAsync($"/api/v1/dashboard/payslips/{_payslipB}/lines", new { kind = "Deduction", amountEgp = 50m, reason = "clinic A was here" }),
            ["POST /api/v1/dashboard/payslips/{id}/lines/{lineId}/cancel"] = s => s.PostAsync($"/api/v1/dashboard/payslips/{_payslipB}/lines/{_payslipLineB}/cancel", new { reason = "clinic A was here" }),
            ["POST /api/v1/dashboard/payslips/{id}/finalize"] = s => s.PostAsync($"/api/v1/dashboard/payslips/{_payslipB}/finalize"),
            ["POST /api/v1/dashboard/payslips/{id}/mark-paid"] = s => s.PostAsync($"/api/v1/dashboard/payslips/{_payslipB}/mark-paid", new { method = "cash" }),
            ["POST /api/v1/dashboard/payslips/{id}/reopen"] = s => s.PostAsync($"/api/v1/dashboard/payslips/{_payslipB}/reopen", new { reason = "clinic A was here" }),
            ["GET /api/v1/dashboard/payslips/{id}/print"] = s => s.GetAsync($"/api/v1/dashboard/payslips/{_payslipB}/print"),

            // expenses: the money clinic B spent
            ["GET /api/v1/dashboard/expenses"] = s => s.GetAsync("/api/v1/dashboard/expenses"),
            // the day's cash box: the admin's screen, and clinic B's close for the reopen.
            ["GET /api/v1/dashboard/finance/cash-close"] = s => s.GetAsync($"/api/v1/dashboard/finance/cash-close?date={DateOnly.FromDateTime(_factory.Clock.UtcNow).AddDays(-2):yyyy-MM-dd}"),
            ["POST /api/v1/dashboard/finance/cash-close"] = s => s.PostAsync("/api/v1/dashboard/finance/cash-close", new { businessDate = DateOnly.FromDateTime(_factory.Clock.UtcNow).AddDays(-2).ToString("yyyy-MM-dd"), countedCashEgp = 10m }),
            ["GET /api/v1/dashboard/finance/cash-close/history"] = s => s.GetAsync("/api/v1/dashboard/finance/cash-close/history"),
            ["POST /api/v1/dashboard/finance/cash-close/{id}/reopen"] = s => s.PostAsync($"/api/v1/dashboard/finance/cash-close/{_cashCloseB}/reopen", new { reason = "خطأ في العد" }),
            ["GET /api/v1/dashboard/expenses/categories"] = s => s.GetAsync("/api/v1/dashboard/expenses/categories"),
            ["GET /api/v1/dashboard/expenses/money-out"] = s => s.GetAsync($"/api/v1/dashboard/expenses/money-out?from={DateOnly.FromDateTime(_factory.Clock.UtcNow):yyyy-MM-dd}&to={DateOnly.FromDateTime(_factory.Clock.UtcNow):yyyy-MM-dd}"),
            ["GET /api/v1/dashboard/expenses/{id}"] = s => s.GetAsync($"/api/v1/dashboard/expenses/{_expenseB}"),
            ["PUT /api/v1/dashboard/expenses/{id}/receipt"] = s => MultipartAsync(s, HttpMethod.Put, $"/api/v1/dashboard/expenses/{_expenseB}/receipt", Pdf, "receipt.pdf", "application/pdf"),
            ["GET /api/v1/dashboard/expenses/{id}/receipt"] = s => s.GetAsync($"/api/v1/dashboard/expenses/{_expenseB}/receipt"),
            ["POST /api/v1/dashboard/expenses"] = s => s.PostAsync("/api/v1/dashboard/expenses", new { categoryId = _expenseCategoryB, amountEgp = 100m, spentOn = DateOnly.FromDateTime(_factory.Clock.UtcNow).ToString("yyyy-MM-dd") }),
            ["POST /api/v1/dashboard/expenses/categories"] = s => s.PostAsync("/api/v1/dashboard/expenses/categories", new { name = $"clinic A {run}" }),
            ["POST /api/v1/dashboard/expenses/{id}/void"] = s => s.PostAsync($"/api/v1/dashboard/expenses/{_expenseB}/void", new { reason = "clinic A was here" }),

            // permissions: the matrix is the clinic's, and the caller's own list carries no clinic B id at all
            ["GET /api/v1/dashboard/permissions"] = s => s.GetAsync("/api/v1/dashboard/permissions"),
            ["GET /api/v1/dashboard/permissions/me"] = s => s.GetAsync("/api/v1/dashboard/permissions/me"),
            ["PUT /api/v1/dashboard/permissions/roles/{role}"] = s => s.PutAsync("/api/v1/dashboard/permissions/roles/ClinicStaff", new { permissions = new Dictionary<string, bool> { ["patients.view"] = true } }),
            ["PUT /api/v1/dashboard/permissions/members/{userId}"] = s => s.PutAsync($"/api/v1/dashboard/permissions/members/{_patientB.User!.Id}", new { permissions = new Dictionary<string, bool?> { ["patients.view"] = true } }),

            // attendance
            ["GET /api/v1/dashboard/attendance"] = s => s.GetAsync($"/api/v1/dashboard/attendance?from={DateOnly.FromDateTime(_factory.Clock.UtcNow):yyyy-MM-dd}&to={DateOnly.FromDateTime(_factory.Clock.UtcNow):yyyy-MM-dd}"),
            ["POST /api/v1/dashboard/attendance/check-in"] = s => s.PostAsync("/api/v1/dashboard/attendance/check-in", new { staffMemberId = _staffB }),
            ["POST /api/v1/dashboard/attendance/check-out"] = s => s.PostAsync("/api/v1/dashboard/attendance/check-out", new { staffMemberId = _staffB }),
            ["GET /api/v1/dashboard/attendance/schedule/{staffMemberId}"] = s => s.GetAsync($"/api/v1/dashboard/attendance/schedule/{_staffB}"),
            ["PUT /api/v1/dashboard/attendance/schedule/{staffMemberId}"] = s => s.PutAsync($"/api/v1/dashboard/attendance/schedule/{_staffB}", new { startsAt = "09:00", endsAt = "17:00" }),

            // recall campaigns
            ["GET /api/v1/dashboard/recall-campaigns"] = s => s.GetAsync("/api/v1/dashboard/recall-campaigns"),
            ["POST /api/v1/dashboard/recall-campaigns"] = s => s.PostAsync("/api/v1/dashboard/recall-campaigns", new { name = $"c{run}", messageAr = "رسالة", messageEn = "message", channel = "WhatsApp", monthsSinceLastVisit = 6, mode = "OneOff" }),
            ["GET /api/v1/dashboard/recall-campaigns/{id}"] = s => s.GetAsync($"/api/v1/dashboard/recall-campaigns/{_campaignB}"),
            ["PUT /api/v1/dashboard/recall-campaigns/{id}"] = s => s.PutAsync($"/api/v1/dashboard/recall-campaigns/{_campaignB}", new { name = $"c{run}b", messageAr = "ر", messageEn = "m", channel = "WhatsApp", monthsSinceLastVisit = 6, mode = "OneOff" }),
            ["DELETE /api/v1/dashboard/recall-campaigns/{id}"] = s => s.DeleteAsync($"/api/v1/dashboard/recall-campaigns/{_campaignB}"),
            ["POST /api/v1/dashboard/recall-campaigns/{id}/preview"] = s => s.PostAsync($"/api/v1/dashboard/recall-campaigns/{_campaignB}/preview"),
            ["POST /api/v1/dashboard/recall-campaigns/{id}/send-now"] = s => s.PostAsync($"/api/v1/dashboard/recall-campaigns/{_campaignB}/send-now"),
            ["GET /api/v1/dashboard/recall-campaigns/{id}/sends"] = s => s.GetAsync($"/api/v1/dashboard/recall-campaigns/{_campaignB}/sends"),

            // patient blocks: the clinic's own list, and one patient of the clinic
            ["GET /api/v1/dashboard/doctor-leaves"] = s => s.GetAsync("/api/v1/dashboard/doctor-leaves"),
            ["GET /api/v1/dashboard/doctors/{doctorId}/leaves"] = s => s.GetAsync($"{DoctorB}/leaves"),
            ["POST /api/v1/dashboard/doctors/{doctorId}/leaves"] = s => s.PostAsync($"{DoctorB}/leaves", new { fromDate = DateOnly.FromDateTime(_factory.Clock.UtcNow).AddDays(3).ToString("yyyy-MM-dd"), toDate = DateOnly.FromDateTime(_factory.Clock.UtcNow).AddDays(4).ToString("yyyy-MM-dd"), reason = "clinic A was here" }),
            ["POST /api/v1/dashboard/doctors/{doctorId}/leaves/{leaveId}/cancel"] = s => s.PostAsync($"{DoctorB}/leaves/{Guid.NewGuid()}/cancel", new { note = "clinic A was here" }),
            ["GET /api/v1/dashboard/doctors/{doctorId}/leaves/{leaveId}/conflicts"] = s => s.GetAsync($"{DoctorB}/leaves/{Guid.NewGuid()}/conflicts"),

            // the doctor's own Google Calendar
            ["GET /api/v1/dashboard/calendar"] = s => s.GetAsync("/api/v1/dashboard/calendar"),
            ["POST /api/v1/dashboard/calendar/connect"] = s => s.PostAsync("/api/v1/dashboard/calendar/connect"),
            ["DELETE /api/v1/dashboard/calendar"] = s => s.DeleteAsync("/api/v1/dashboard/calendar"),
            ["GET /api/v1/dashboard/calendar/callback"] = s => s.GetAsync("/api/v1/dashboard/calendar/callback"),
            ["GET /api/v1/dashboard/patient-blocks"] = s => s.GetAsync("/api/v1/dashboard/patient-blocks"),
            ["GET /api/v1/dashboard/patient-blocks/{patientUserId}"] = s => s.GetAsync($"/api/v1/dashboard/patient-blocks/{_patientB.User!.Id}"),
            ["POST /api/v1/dashboard/patient-blocks/{patientUserId}"] = s => s.PostAsync($"/api/v1/dashboard/patient-blocks/{_patientB.User!.Id}", new { reason = "clinic A was here" }),
            ["POST /api/v1/dashboard/patient-blocks/{patientUserId}/unblock"] = s => s.PostAsync($"/api/v1/dashboard/patient-blocks/{_patientB.User!.Id}/unblock", new { note = "clinic A was here" }),
            ["POST /api/v1/dashboard/patient-blocks/{patientUserId}/cancel-upcoming"] = s => s.PostAsync($"/api/v1/dashboard/patient-blocks/{_patientB.User!.Id}/cancel-upcoming", new { reason = "clinic A was here" }),

            // reports
            ["GET /api/v1/dashboard/reports/bookings"] = s => s.GetAsync($"/api/v1/dashboard/reports/bookings?from={DateOnly.FromDateTime(_factory.Clock.UtcNow):yyyy-MM-dd}&to={DateOnly.FromDateTime(_factory.Clock.UtcNow):yyyy-MM-dd}"),
            ["GET /api/v1/dashboard/reports/revenue"] = s => s.GetAsync($"/api/v1/dashboard/reports/revenue?from={DateOnly.FromDateTime(_factory.Clock.UtcNow):yyyy-MM-dd}&to={DateOnly.FromDateTime(_factory.Clock.UtcNow):yyyy-MM-dd}"),
        };
    }

    private IEnumerable<(string Name, Guid Id)> BIds()
    {
        yield return ("clinic", _clinicB.Id);
        yield return ("doctor", _doctorB.Id);
        yield return ("service", _serviceB.Id);
        yield return ("slot", _slotB.Id);
        yield return ("appointment", _appointmentB);
        yield return ("payment", _paymentB);
        yield return ("coupon", _couponB);
        yield return ("holiday", _holidayB);
        yield return ("template", _templateB);
        yield return ("record", _recordB);
        yield return ("tooth", _toothB);
        yield return ("cashClose", _cashCloseB);
        yield return ("prescriptionTemplate", _prescriptionTemplateB);
        yield return ("plan", _planB);
        yield return ("planStage", _planStageB);
        yield return ("planItem", _planItemB);
        yield return ("planInstallment", _planInstallmentB);
        yield return ("planPayment", _planPaymentB);
        yield return ("review", _reviewB);
        yield return ("campaign", _campaignB);
        yield return ("waiting", _waitingB);
        yield return ("payslip", _payslipB);
        yield return ("expense", _expenseB);
        yield return ("patient", _patientB.User!.Id);
    }

    // Every dashboard route, called with clinic B's ids by each of clinic A's three roles: reception, the clinic admin
    // and a doctor. A clinic B id must never be reachable; an admin-only route answers 404 rather than confirming it exists.
    [Fact]
    public async Task Clinic_A_never_reaches_clinic_B_through_a_dashboard_route()
    {
        var before = await SnapshotAsync();
        var failures = new List<string>();
        var actors = new[] { (Actor.Reception, _staffA), (Actor.ClinicAdmin, _adminA), (Actor.Doctor, _doctorA) };
        for (var run = 0; run < actors.Length; run++)
        {
            var (actor, session) = actors[run];
            foreach (var (key, call) in Cases(run))
            {
                var response = await call(session);
                if (!Allowed(key, actor, response))
                {
                    failures.Add($"{actor}: {key} -> {(int)response.StatusCode} {response.Code}");
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));

        // The reports carry amounts without ids, so a leak would not show as an id: clinic A's figures must be zero.
        var revenue = await _adminA.GetAsync($"/api/v1/dashboard/reports/revenue?from={DateOnly.FromDateTime(_factory.Clock.UtcNow):yyyy-MM-dd}&to={DateOnly.FromDateTime(_factory.Clock.UtcNow):yyyy-MM-dd}");
        Assert.Equal(200, revenue.StatusCode);
        foreach (var field in new[] { "expectedEgp", "collectedEgp", "onlineEgp", "cashEgp", "discountsEgp", "refundsEgp" })
        {
            Assert.Equal(0m, revenue["totals"].GetProperty(field).GetDecimal());
        }

        var bookings = await _staffA.GetAsync($"/api/v1/dashboard/reports/bookings?from={DateOnly.FromDateTime(_factory.Clock.UtcNow):yyyy-MM-dd}&to={DateOnly.FromDateTime(_factory.Clock.UtcNow):yyyy-MM-dd}");
        Assert.Equal(200, bookings.StatusCode);
        foreach (var field in new[] { "booked", "completed", "cancelled", "noShow" })
        {
            Assert.Equal(0, bookings["totals"].GetProperty(field).GetInt32());
        }

        // Nothing above may have written into clinic B, and none of its rows may have moved.
        Assert.Equal(before, await SnapshotAsync());

        // The rows Ahmed named, spelled out so a failure says which one moved.
        var (appointment, slot, review) = await _world.WithDbAsync(async d => (
            await d.Appointments.AsNoTracking().FirstAsync(a => a.Id == _appointmentB),
            await d.Slots.AsNoTracking().FirstAsync(x => x.Id == _slotB.Id),
            await d.Reviews.AsNoTracking().FirstAsync(r => r.Id == _reviewB)));
        Assert.Equal(AppointmentStatus.Pending, appointment.Status);
        Assert.Equal(SlotStatus.Reserved, slot.Status);
        Assert.Equal(ReviewStatus.Published, review.Status);
        Assert.Null(review.Reply);
    }

    // Everything about clinic B that a leak could change, plus the clinic A rows a leak could create for patient B.
    private Task<string> SnapshotAsync() => _world.WithDbAsync(async d =>
    {
        var patientB = _patientB.User!.Id;
        var parts = new List<string>
        {
            (await d.Clinics.AsNoTracking().FirstAsync(c => c.Id == _clinicB.Id)).NameEn,
            (await d.Doctors.AsNoTracking().FirstAsync(x => x.Id == _doctorB.Id)).NameEn,
            (await d.Doctors.AsNoTracking().FirstAsync(x => x.Id == _doctorB.Id)).PhotoUrl ?? "-",
            (await d.Services.AsNoTracking().FirstAsync(x => x.Id == _serviceB.Id)).NameEn,
            (await d.Slots.AsNoTracking().FirstAsync(x => x.Id == _slotB.Id)).Status.ToString(),
            (await d.Slots.AsNoTracking().FirstAsync(x => x.Id == _slotB.Id)).StartsAt.ToString("O"),
            (await d.Appointments.AsNoTracking().FirstAsync(x => x.Id == _appointmentB)).Status.ToString(),
            (await d.Appointments.AsNoTracking().FirstAsync(x => x.Id == _appointmentB)).PatientNote ?? "-",
            (await d.Payments.AsNoTracking().FirstAsync(x => x.Id == _paymentB)).Status.ToString(),
            (await d.PatientRecordEntries.AsNoTracking().FirstAsync(x => x.Id == _recordB)).Title,
            (await d.PatientRecordEntries.AsNoTracking().FirstAsync(x => x.Id == _recordB)).Body ?? "-",
            (await d.PatientRecordEntries.AsNoTracking().FirstAsync(x => x.Id == _recordB)).AttachmentFile ?? "-",
            (await d.Reviews.AsNoTracking().FirstAsync(x => x.Id == _reviewB)).Status.ToString(),
            (await d.Reviews.AsNoTracking().FirstAsync(x => x.Id == _reviewB)).Reply ?? "-",
            (await d.ToothEntries.AsNoTracking().FirstAsync(x => x.Id == _toothB)).Tooth.ToString(),
            (await d.ToothEntries.AsNoTracking().FirstAsync(x => x.Id == _toothB)).Condition.ToString(),
            (await d.WaitingListEntries.AsNoTracking().FirstAsync(x => x.Id == _waitingB)).Status.ToString(),
            (await d.WorkingHoursTemplates.AsNoTracking().FirstAsync(x => x.Id == _templateB)).Name,
            (await d.RecallCampaigns.AsNoTracking().FirstAsync(x => x.Id == _campaignB)).Name,
            (await d.Coupons.AsNoTracking().FirstAsync(x => x.Id == _couponB)).Code,
            (await d.ClinicHolidays.AsNoTracking().FirstAsync(x => x.Id == _holidayB)).NameEn,
            (await d.Doctors.CountAsync(x => x.ClinicId == _clinicB.Id)).ToString(),
            (await d.Slots.CountAsync(x => x.DoctorId == _doctorB.Id)).ToString(),
            (await d.PatientRecordEntries.CountAsync(x => x.ClinicId == _clinicB.Id)).ToString(),
            (await d.ToothEntries.CountAsync(x => x.ClinicId == _clinicB.Id)).ToString(),
            (await d.Coupons.CountAsync(x => x.ClinicId == _clinicB.Id)).ToString(),
            (await d.ClinicHolidays.CountAsync(x => x.ClinicId == _clinicB.Id)).ToString(),
            (await d.WorkingHoursTemplates.CountAsync(x => x.ClinicId == _clinicB.Id)).ToString(),
            (await d.CashCloses.CountAsync(x => x.ClinicId == _clinicB.Id)).ToString(),
            (await d.PrescriptionTemplates.CountAsync(x => x.ClinicId == _clinicB.Id)).ToString(),
            (await d.ClinicExpenses.CountAsync(x => x.ClinicId == _clinicB.Id)).ToString(),
            (await d.ClinicExpenses.AsNoTracking().FirstAsync(x => x.Id == _expenseB)).Status.ToString(),
            (await d.ClinicExpenses.AsNoTracking().FirstAsync(x => x.Id == _expenseB)).AmountEgp.ToString(System.Globalization.CultureInfo.InvariantCulture),
            (await d.ClinicExpenseCategories.CountAsync(x => x.ClinicId == _clinicB.Id)).ToString(),
            (await d.RecallCampaigns.CountAsync(x => x.ClinicId == _clinicB.Id)).ToString(),
            (await d.WaitingListEntries.CountAsync(x => x.DoctorId == _doctorB.Id)).ToString(),
            (await d.Payslips.CountAsync(x => x.ClinicId == _clinicB.Id)).ToString(),
            (await d.PayslipLines.CountAsync(x => x.ClinicId == _clinicB.Id)).ToString(),
            // A row written into clinic A for patient B would not show in any count above.
            (await d.PatientRecordEntries.CountAsync(x => x.PatientUserId == patientB && x.ClinicId == _clinicA.Id)).ToString(),
            (await d.ToothEntries.CountAsync(x => x.PatientUserId == patientB && x.ClinicId == _clinicA.Id)).ToString(),
            (await d.PatientMedicalInfos.CountAsync(x => x.PatientUserId == patientB)).ToString(),
            (await d.Appointments.CountAsync(x => x.PatientUserId == patientB)).ToString(),
        };
        return string.Join("|", parts);
    });

    private bool Allowed(string key, Actor actor, Resp response)
    {
        if (CollectionRoutes.Contains(key))
        {
            if (actor == Actor.Doctor && DoctorRejectedByRole.Contains(key))
            {
                return response.StatusCode == 403;
            }

            return response.StatusCode == 200 && !LeaksB(response);
        }

        if (ClinicAdminOnlyRoutes.Contains(key))
        {
            return actor == Actor.ClinicAdmin ? response.StatusCode is 200 or 201 : response.StatusCode == 403;
        }

        if (ClinicAdminOnlyByIdRoutes.Contains(key))
        {
            return actor == Actor.ClinicAdmin ? response.StatusCode == 404 : response.StatusCode == 403;
        }

        if (OwnClinicRoutes.Contains(key))
        {
            return actor == Actor.Doctor && DoctorRejectedByRole.Contains(key) ? response.StatusCode == 403 : response.StatusCode is 200 or 201;
        }

        if (PlatformAdminOnlyRoutes.Contains(key))
        {
            return actor == Actor.Doctor ? response.StatusCode == 403 : response.StatusCode == 404;
        }

        if (ClinicAdminOrOwnDoctorByIdRoutes.Contains(key))
        {
            return actor is Actor.ClinicAdmin or Actor.Doctor ? response.StatusCode == 404 : response.StatusCode == 403;
        }

        if (DoctorOnlyRecordRoutes.Contains(key))
        {
            return actor == Actor.Doctor ? response.StatusCode == 404 : response.StatusCode == 403;
        }

        if (DoctorOnlyOwnRoutes.Contains(key))
        {
            return actor == Actor.Doctor
                ? (response.StatusCode is 200 or 201) && !LeaksB(response)
                : response.StatusCode == 403;
        }

        if (key == AccessLogRoute)
        {
            return actor == Actor.ClinicAdmin ? response.StatusCode == 404 : response.StatusCode == 403;
        }

        if (CalendarRoutes.Contains(key))
        {
            // No state on the callback, so it is refused for everyone. The three signed routes are the doctor's own and
            // refuse everyone else; the switch is off in this fixture and this deployment has no Google client, and
            // both of those are refusals too.
            if (key.EndsWith("/callback", StringComparison.Ordinal) || actor != Actor.Doctor)
            {
                return response.StatusCode == 403;
            }

            return response.StatusCode is 200 or 204 or 403 || response.Code == "CALENDAR_NOT_CONFIGURED";
        }

        // Every other route takes clinic B's id: it must be invisible. A doctor may be refused by role first.
        return actor == Actor.Doctor && DoctorRejectedByRole.Contains(key) ? response.StatusCode == 403 : response.StatusCode == 404;
    }

    private bool LeaksB(Resp response)
    {
        var body = response.Body.ToString();
        return BIds().Any(x => body.Contains(x.Id.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    private static async Task<Resp> MultipartAsync(Session session, HttpMethod method, string url, byte[] bytes, string name, string contentType)
    {
        using var form = new MultipartFormDataContent();
        var part = new ByteArrayContent(bytes);
        part.Headers.ContentType = new MediaTypeHeaderValue(contentType);
        form.Add(part, "file", name);
        using var request = new HttpRequestMessage(method, url) { Content = form };
        using var response = await session.Client.SendAsync(request);
        var text = await response.Content.ReadAsStringAsync();
        var json = string.IsNullOrWhiteSpace(text) ? default : JsonDocument.Parse(text).RootElement.Clone();
        return new Resp(response.StatusCode, json);
    }

    // A query string can name clinic B too. A collection must answer for the caller's clinic only: the filter finds nothing
    // of B's (200 without any id of B) or the doctor is refused on a route listed in DoctorRejectedByRole, never a row of B.
    [Fact]
    public async Task A_query_string_naming_clinic_B_never_returns_a_row_of_B()
    {
        var day = DateOnly.FromDateTime(_factory.Clock.UtcNow).ToString("yyyy-MM-dd");
        var urls = new[]
        {
            $"/api/v1/dashboard/appointments?doctorId={_doctorB.Id}",
            $"/api/v1/dashboard/appointments?doctorId={_doctorB.Id}&from={day}&to={day}",
            $"/api/v1/dashboard/appointments/queue?doctorId={_doctorB.Id}",
            $"/api/v1/dashboard/payments?doctorId={_doctorB.Id}",
            $"/api/v1/dashboard/payments/plan?doctorId={_doctorB.Id}",
            $"/api/v1/dashboard/waiting-list?doctorId={_doctorB.Id}",
            $"/api/v1/dashboard/reviews?doctorId={_doctorB.Id}",
            $"/api/v1/dashboard/holidays?clinicId={_clinicB.Id}",
            $"/api/v1/dashboard/working-hours-templates?clinicId={_clinicB.Id}",
            $"/api/v1/dashboard/coupons?clinicId={_clinicB.Id}",
            $"/api/v1/dashboard/recall-campaigns?clinicId={_clinicB.Id}",
            $"/api/v1/dashboard/patients?clinicId={_clinicB.Id}",
            $"/api/v1/dashboard/insurance-providers?clinicId={_clinicB.Id}",
            $"/api/v1/dashboard/reports/revenue?from={day}&to={day}&doctorId={_doctorB.Id}&clinicId={_clinicB.Id}",
            $"/api/v1/dashboard/reports/bookings?from={day}&to={day}&doctorId={_doctorB.Id}&clinicId={_clinicB.Id}",
        };

        var before = await SnapshotAsync();
        var failures = new List<string>();
        foreach (var (actor, session) in new[] { (Actor.Reception, _staffA), (Actor.ClinicAdmin, _adminA), (Actor.Doctor, _doctorA) })
        {
            foreach (var url in urls)
            {
                var response = await session.GetAsync(url);
                var route = "GET " + url.Split('?')[0];
                var refusedByRole = actor == Actor.Doctor && DoctorRejectedByRole.Contains(route) && response.StatusCode == 403;
                // The revenue report is the clinic admin's: reception and the doctor are refused before any scope check.
                var refusedAsMoney = actor != Actor.ClinicAdmin && route == "GET /api/v1/dashboard/reports/revenue" && response.StatusCode == 403;
                var emptyForA = response.StatusCode == 200 && !LeaksB(response);
                var notFound = response.StatusCode == 404;
                if (!refusedByRole && !refusedAsMoney && !emptyForA && !notFound)
                {
                    failures.Add($"{actor}: GET {url} -> {(int)response.StatusCode} {response.Code}");
                }
            }
        }

        Assert.True(failures.Count == 0, string.Join("\n", failures));
        Assert.Equal(before, await SnapshotAsync());
    }

    // The routes the doctor role is refused on before any clinic check runs. Spelled out so a route cannot hide behind a
    // blanket "403 is fine for a doctor": every other route must reach the clinic check and answer 404.
    // The doctor's own Google Calendar connection. Only the signed-in doctor reaches it, so every other caller is
    // refused; the callback is anonymous by necessity and refuses a request with no state before it reads anything.
    private static readonly HashSet<string> CalendarRoutes =
    [
        "GET /api/v1/dashboard/calendar",
        "POST /api/v1/dashboard/calendar/connect",
        "DELETE /api/v1/dashboard/calendar",
        "GET /api/v1/dashboard/calendar/callback",
    ];

    private static readonly HashSet<string> DoctorRejectedByRole =
    [
        // The desk's list of visits it never closed, not a doctor's own day.
        "GET /api/v1/dashboard/visits/open",
        // The patients due back are the desk's to book, behind the same admin-or-staff gate.
        "GET /api/v1/dashboard/visits/due-back",
        // The no-show rule is the clinic admin's setting, closed to a doctor by the admin policy.
        "GET /api/v1/dashboard/settings/no-show",
        "PUT /api/v1/dashboard/settings/no-show",
        // The cap on a treatment-plan discount is the clinic admin's setting, closed to a doctor by the admin policy.
        "GET /api/v1/dashboard/settings/plan-discount",
        "PUT /api/v1/dashboard/settings/plan-discount",
        // Blocking is the clinic owner's call, so the doctor is refused like the desk.
        "GET /api/v1/dashboard/patient-blocks",
        "POST /api/v1/dashboard/patient-blocks/{patientUserId}",
        "POST /api/v1/dashboard/patient-blocks/{patientUserId}/unblock",
        "POST /api/v1/dashboard/patient-blocks/{patientUserId}/cancel-upcoming",
        // The price list is the owner's write, and a doctor holds neither permission by default.
        "POST /api/v1/dashboard/procedures",
        "PUT /api/v1/dashboard/procedures/{id}",
        "POST /api/v1/dashboard/expenses",
        // Closing the cash box: a doctor holds no finance.cashClose by default.
        "GET /api/v1/dashboard/finance/cash-close",
        "POST /api/v1/dashboard/finance/cash-close",
        "GET /api/v1/dashboard/finance/cash-close/history",
        "POST /api/v1/dashboard/finance/cash-close/{id}/reopen",
        // The stock is the clinic's, not the doctor's (the owner's decision, 29 Dec 2026): the doctor's role carries the
        // lab and no inventory key, so every stock route is refused by the permission before the clinic check runs.
        "GET /api/v1/dashboard/inventory/items",
        "POST /api/v1/dashboard/inventory/items",
        "PUT /api/v1/dashboard/inventory/items/{id}",
        "POST /api/v1/dashboard/inventory/items/{id}/movements",
        "GET /api/v1/dashboard/inventory/items/{id}/movements",
        "GET /api/v1/dashboard/permissions",
        "GET /api/v1/dashboard/reports/revenue",
        "GET /api/v1/dashboard/patients/{userId}/access-log",
        "PUT /api/v1/dashboard/permissions/roles/{role}",
        "PUT /api/v1/dashboard/permissions/members/{userId}",
        "POST /api/v1/dashboard/expenses/categories",
        "POST /api/v1/dashboard/expenses/{id}/void",
        "DELETE /api/v1/dashboard/coupons/{id}",
        "DELETE /api/v1/dashboard/patients/roster/{rosterId}",
        "POST /api/v1/dashboard/patients/import/preview",
        "POST /api/v1/dashboard/patients/import",
        "GET /api/v1/dashboard/offers",
        "POST /api/v1/dashboard/offers/{couponId}/request-home",
        "DELETE /api/v1/dashboard/holidays/{id}",
        "DELETE /api/v1/dashboard/insurance-providers/{id}",
        "DELETE /api/v1/dashboard/recall-campaigns/{id}",
        "DELETE /api/v1/dashboard/working-hours-templates/{id}",
        "GET /api/v1/dashboard/coupons",
        "GET /api/v1/dashboard/coupons/{id}",
        "GET /api/v1/dashboard/coupons/{id}/redemptions",
        "GET /api/v1/dashboard/expenses",
        "GET /api/v1/dashboard/expenses/categories",
        "GET /api/v1/dashboard/expenses/money-out",
        "GET /api/v1/dashboard/expenses/{id}",
        "GET /api/v1/dashboard/expenses/{id}/receipt",
        "PUT /api/v1/dashboard/expenses/{id}/receipt",
        "GET /api/v1/dashboard/insurance-providers",
        "GET /api/v1/dashboard/messages",
        "GET /api/v1/dashboard/recall-campaigns",
        "GET /api/v1/dashboard/recall-campaigns/{id}",
        "GET /api/v1/dashboard/recall-campaigns/{id}/sends",
        "POST /api/v1/dashboard/coupons",
        "POST /api/v1/dashboard/holidays",
        "POST /api/v1/dashboard/holidays/import-egypt",
        "POST /api/v1/dashboard/insurance-providers",
        "POST /api/v1/dashboard/inventory/items/{id}/purchase",
        "POST /api/v1/dashboard/lab-orders/{id}/expense",
        "POST /api/v1/dashboard/recall-campaigns",
        "POST /api/v1/dashboard/recall-campaigns/{id}/preview",
        "POST /api/v1/dashboard/recall-campaigns/{id}/send-now",
        "POST /api/v1/dashboard/reviews/{id}/hide",
        "POST /api/v1/dashboard/reviews/{id}/publish",
        "POST /api/v1/dashboard/working-hours-templates",
        "PUT /api/v1/dashboard/clinic",
        "PUT /api/v1/dashboard/coupons/{id}",
        "PUT /api/v1/dashboard/insurance-providers/{id}",
        "PUT /api/v1/dashboard/recall-campaigns/{id}",
        "PUT /api/v1/dashboard/working-hours-templates/{id}",
        "GET /api/v1/dashboard/staff",
        "POST /api/v1/dashboard/staff",
        "GET /api/v1/dashboard/staff/linkable",
        "GET /api/v1/dashboard/staff/{id}",
        "PUT /api/v1/dashboard/staff/{id}",
        "POST /api/v1/dashboard/staff/{id}/end",
        "POST /api/v1/dashboard/staff/{id}/reactivate",
        "PUT /api/v1/dashboard/staff/{id}/link",
        "DELETE /api/v1/dashboard/staff/{id}/link",
        "DELETE /api/v1/dashboard/team/{userId}",
        "DELETE /api/v1/dashboard/staff/{id}/membership",
        "GET /api/v1/dashboard/staff/{id}/salary-history",
        "GET /api/v1/dashboard/staff/{id}/audit",
        "GET /api/v1/dashboard/attendance",
        "POST /api/v1/dashboard/attendance/check-in",
        "POST /api/v1/dashboard/attendance/check-out",
        "GET /api/v1/dashboard/attendance/schedule/{staffMemberId}",
        "PUT /api/v1/dashboard/attendance/schedule/{staffMemberId}",
        "GET /api/v1/dashboard/advances",
        "GET /api/v1/dashboard/advances/balances",
        "GET /api/v1/dashboard/advances/{id}",
        "POST /api/v1/dashboard/advances",
        "POST /api/v1/dashboard/advances/{id}/cancel",
        "GET /api/v1/dashboard/payslips",
        "POST /api/v1/dashboard/payslips",
        "GET /api/v1/dashboard/payslips/suggestion",
        "GET /api/v1/dashboard/payslips/{id}",
        "PUT /api/v1/dashboard/payslips/{id}",
        "POST /api/v1/dashboard/payslips/{id}/lines",
        "POST /api/v1/dashboard/payslips/{id}/lines/{lineId}/cancel",
        "POST /api/v1/dashboard/payslips/{id}/finalize",
        "POST /api/v1/dashboard/payslips/{id}/mark-paid",
        "POST /api/v1/dashboard/payslips/{id}/reopen",
        "GET /api/v1/dashboard/payslips/{id}/print",
    ];

    private static readonly string[] AdminPolicies =
    [
        Moonlight.Api.Features.Auth.ClinicAdminPolicy.Name,
        Moonlight.Api.Features.Auth.ClinicAdminOrStaffPolicy.Name,
        Moonlight.Api.Features.Auth.ClinicStaffOrAdminOrPlatformPolicy.Name,
    ];

    [Fact]
    public async Task The_routes_the_doctor_role_is_rejected_on_are_exactly_the_listed_ones()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var source = factory.Services.GetRequiredService<Microsoft.AspNetCore.Routing.EndpointDataSource>();
        var rejected = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var endpoint in source.Endpoints.OfType<Microsoft.AspNetCore.Routing.RouteEndpoint>())
        {
            var pattern = endpoint.RoutePattern.RawText ?? "";
            if (!pattern.StartsWith("api/v1/dashboard", StringComparison.Ordinal))
            {
                continue;
            }

            var methods = endpoint.Metadata.GetMetadata<Microsoft.AspNetCore.Routing.HttpMethodMetadata>()?.HttpMethods ?? [];
            var authorizeData = endpoint.Metadata.GetOrderedMetadata<Microsoft.AspNetCore.Authorization.IAuthorizeData>();
            var roleLists = authorizeData.Select(a => a.Roles).Where(r => !string.IsNullOrWhiteSpace(r)).ToList();
            // A route can be closed to a plain doctor by a role list or by one of the admin policies, which read the
            // membership instead of the role. Both count as refused.
            var policyLists = authorizeData.Select(a => a.Policy).Where(p => !string.IsNullOrWhiteSpace(p)).ToList();
            // A route can also be closed to a plain doctor by the clinic's permission matrix: the gate is the dashboard
            // role plus a permission the doctor does not hold by default, and the server refuses him at runtime.
            var refusedByPermission = endpoint.Metadata
                .GetOrderedMetadata<Moonlight.Api.Features.Permissions.RequirePermissionAttribute>()
                .Any(a => !Moonlight.Api.Features.Permissions.PermissionCatalog.DefaultFor(UserRole.Doctor, a.Permission));
            var doctorAllowed = roleLists.All(r => r!.Split(',').Select(x => x.Trim()).Contains(Roles.Doctor))
                && !policyLists.Any(p => AdminPolicies.Contains(p!))
                && !refusedByPermission;
            if (doctorAllowed)
            {
                continue;
            }

            var path = "/" + System.Text.RegularExpressions.Regex.Replace(pattern, @"\{([^}:]+)(:[^}]*)?\}", "{$1}");
            foreach (var method in methods)
            {
                rejected.Add($"{method} {path}");
            }
        }

        Assert.True(rejected.SetEquals(DoctorRejectedByRole), "ROLE-REJECTED:\n" + string.Join("\n", rejected.Select(r => $"        \"{r}\",")));
    }

    [Fact]
    public async Task Every_dashboard_route_has_an_isolation_case()
    {
        await using var factory = new MoonlightApiFactory(db.ConnectionString);
        var document = factory.Services.GetRequiredService<ISwaggerProvider>().GetSwagger("v1");
        var routes = document.Paths
            .Where(p => p.Key.StartsWith("/api/v1/dashboard", StringComparison.Ordinal))
            .SelectMany(p => p.Value.Operations.Select(o => $"{o.Key.ToString().ToUpperInvariant()} {p.Key}"))
            .ToArray();

        Assert.NotEmpty(routes);
        Assert.Empty(routes.Except(Cases().Keys));
    }
}
