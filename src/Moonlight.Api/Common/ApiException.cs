namespace Moonlight.Api.Common;

public sealed class ApiException : Exception
{
    /// <summary>A refusal with the code's own sentence, in the request's language.</summary>
    public ApiException(string code, IDictionary<string, string[]>? errors = null, IDictionary<string, object?>? extensions = null)
        : base(code)
    {
        Code = code;
        Errors = errors;
        Extensions = extensions;
    }

    /// <summary>
    /// A refusal with a sentence of its own. Both languages are required, so a sentence that exists only in English does
    /// not compile: the clients show <c>detail</c> as it is, and an Arabic answer must not carry an English sentence.
    /// </summary>
    public ApiException(string code, string detail, string detailAr, IDictionary<string, string[]>? errors = null, IDictionary<string, object?>? extensions = null)
        : base(detail)
    {
        Code = code;
        Detail = detail;
        DetailAr = detailAr;
        Errors = errors;
        Extensions = extensions;
    }

    public string Code { get; }

    /// <summary>The sentence in English, which is also what the logs carry.</summary>
    public string? Detail { get; }

    /// <summary>The same sentence in Arabic; set whenever <see cref="Detail"/> is.</summary>
    public string? DetailAr { get; }

    public IDictionary<string, string[]>? Errors { get; }

    /// <summary>
    /// The same field messages in Arabic, for a business refusal. The plain field checks are for whoever writes the
    /// client and stay in English; the clients show their own sentence for them.
    /// </summary>
    public IDictionary<string, string[]>? ErrorsAr { get; private init; }

    /// <summary>The sentence of its own in the request's language, or null for the code's own sentence.</summary>
    public string? DetailIn(string lang) => lang == "en" ? Detail : DetailAr;

    public IDictionary<string, string[]>? ErrorsIn(string lang) => lang == "en" ? Errors : ErrorsAr ?? Errors;

    /// <summary>Extra top-level members of the problem body (e.g. <c>feature</c>).</summary>
    public IDictionary<string, object?>? Extensions { get; }

    /// <summary>Overrides the HTTP status of the code (e.g. 422 for a VALIDATION_FAILED about a business rule).</summary>
    public int? StatusOverride { get; init; }

    public static ApiException FeatureDisabled(string feature) =>
        new(ErrorCodes.FeatureDisabled, extensions: new Dictionary<string, object?> { ["feature"] = feature });

    public static ApiException NotFound() => new(ErrorCodes.NotFound);

    /// <summary>
    /// A booking over a cap, naming which cap: <c>clinicLimit</c> (three upcoming in one clinic),
    /// <c>accountLimit</c> (six upcoming across the platform) or <c>sameDoctorDay</c> (already booked with this doctor
    /// that day). The patient cannot act on one combined sentence, so the client is told which rule it hit.
    /// </summary>
    public static ApiException BookingLimit(string reason) =>
        new(ErrorCodes.BookingLimit, extensions: new Dictionary<string, object?> { ["reason"] = reason });

    /// <summary>A well-formed request that breaks a business rule: VALIDATION_FAILED with status 422.</summary>
    public static ApiException Unprocessable(string field, string message, string messageAr) =>
        new(ErrorCodes.ValidationFailed, errors: new Dictionary<string, string[]> { [field] = [message] })
        {
            StatusOverride = 422,
            ErrorsAr = new Dictionary<string, string[]> { [field] = [messageAr] },
        };

    public static ApiException Validation(string field, string message) =>
        new(ErrorCodes.ValidationFailed, errors: new Dictionary<string, string[]> { [field] = [message] });
}

public static class ErrorCodes
{
    public const string ValidationFailed = "VALIDATION_FAILED";
    public const string StatsRangeTooLong = "STATS_RANGE_TOO_LONG";
    public const string OtpInvalid = "OTP_INVALID";
    public const string OtpExpired = "OTP_EXPIRED";
    public const string Unauthorized = "UNAUTHORIZED";
    public const string SessionExpired = "SESSION_EXPIRED";
    public const string AccountDeleteRequiresSupport = "ACCOUNT_DELETE_REQUIRES_SUPPORT";
    public const string AccountDeleteRetry = "ACCOUNT_DELETE_RETRY";
    public const string PatientImportRetry = "PATIENT_IMPORT_RETRY";

    /// <summary>
    /// The uploaded list could not be read at all: not UTF-8 text, or not a workbook a reader can open. Its own code,
    /// because the desk can only act on "save it again and upload it", not on a field being wrong (B11, Dec 23, 2026).
    /// </summary>
    public const string PatientImportFileUnreadable = "PATIENT_IMPORT_FILE_UNREADABLE";

    /// <summary>The file has a header and nothing under it, or only blank lines: there is no patient in it to import (D6).</summary>
    public const string PatientImportFileEmpty = "PATIENT_IMPORT_FILE_EMPTY";

    /// <summary>
    /// The doctor already has a template with this name. Its own code, so the dashboard answers in the doctor's language
    /// instead of passing on an English field message (B16, Dec 23, 2026).
    /// </summary>
    public const string PrescriptionTemplateNameTaken = "PRESCRIPTION_TEMPLATE_NAME_TAKEN";
    public const string Forbidden = "FORBIDDEN";
    public const string NotFound = "NOT_FOUND";
    public const string SlotTaken = "SLOT_TAKEN";

    /// <summary>
    /// The slot's time has already passed. Its own code, because a desk told SLOT_TAKEN goes looking for whoever took the
    /// slot instead of for a later time, which is the only thing it can act on.
    /// </summary>
    public const string SlotInPast = "SLOT_IN_PAST";
    public const string SlotUnavailable = "SLOT_UNAVAILABLE";

    /// <summary>
    /// A reschedule asked for a slot of another doctor. Its own code, because the generic VALIDATION_FAILED only says that
    /// some field is wrong, and the desk has to know it picked a slot from the wrong doctor's day.
    /// </summary>
    public const string SlotOtherDoctor = "SLOT_OTHER_DOCTOR";
    public const string SlotReserved = "SLOT_RESERVED";

    /// <summary>
    /// A visit still points at the slot, whatever state the visit is in (cancelled, completed, no-show). The slot stays:
    /// appointments.slot_id is OnDelete(Cascade), so removing it would take the visit with it, and every money view reads
    /// a payment through its visit.
    /// </summary>
    public const string SlotHasVisit = "SLOT_HAS_VISIT";
    public const string SlotOverlap = "SLOT_OVERLAP";
    public const string InvalidTransition = "INVALID_TRANSITION";
    public const string CancelWindowPassed = "CANCEL_WINDOW_PASSED";
    public const string PhoneInUse = "PHONE_IN_USE";
    public const string EmailTaken = "EMAIL_TAKEN";
    public const string PhoneTaken = "PHONE_TAKEN";
    public const string LastAdmin = "LAST_ADMIN";
    public const string MembershipExists = "MEMBERSHIP_EXISTS";

    /// <summary>A booking needs a name the clinic can read: sign-in creates the account with a phone only.</summary>
    public const string PatientNameRequired = "PATIENT_NAME_REQUIRED";

    /// <summary>Removing the membership would leave booked patients with no doctor to answer for them.</summary>
    public const string MemberHasAppointments = "MEMBER_HAS_APPOINTMENTS";

    /// <summary>
    /// The family member still has a booking the clinic is expecting. Removing them would leave that booking on a person
    /// the account can no longer see, so it has to be cancelled first.
    /// </summary>
    public const string FamilyMemberHasAppointments = "FAMILY_MEMBER_HAS_APPOINTMENTS";

    /// <summary>The doctor is off the clinic's team: his row keeps the history, but he cannot go back on the public site.</summary>
    public const string DoctorNotOnClinic = "DOCTOR_NOT_ON_CLINIC";
    /// <summary>
    /// The patient's own list of favourite doctors is full. The row is not written, and the list is not shortened
    /// silently: the patient is told the cap and removes one himself.
    /// </summary>
    public const string FavoritesFull = "FAVORITES_FULL";

    public const string BookingLimit = "BOOKING_LIMIT";
    public const string FeatureDisabled = "FEATURE_DISABLED";

    /// <summary>The doctor's calendar has no OAuth client on this server yet: the owner's Google Cloud project comes first.</summary>
    public const string CalendarNotConfigured = "CALENDAR_NOT_CONFIGURED";

    /// <summary>Google refused the authorization code, so nothing was stored and the connection did not happen.</summary>
    public const string CalendarExchangeFailed = "CALENDAR_EXCHANGE_FAILED";

    /// <summary>Google did not accept a calendar write. The booking is untouched: the write is retried from its own row.</summary>
    public const string CalendarSyncFailed = "CALENDAR_SYNC_FAILED";
    public const string FeatureLocked = "FEATURE_LOCKED";

    /// <summary>
    /// The one answer a patient gets when a clinic will not take their booking. It says nothing about why: a block must
    /// not be distinguishable from any other refusal, so a patient can never learn from a code that they were blocked.
    /// </summary>
    public const string BookingUnavailable = "BOOKING_UNAVAILABLE";

    /// <summary>The desk is told the patient is blocked at this clinic. It never carries the clinic's reason.</summary>
    public const string PatientBlockedAtClinic = "PATIENT_BLOCKED_AT_CLINIC";

    /// <summary>The patient is already blocked at this clinic, so the block is not written twice.</summary>
    public const string PatientAlreadyBlocked = "PATIENT_ALREADY_BLOCKED";

    /// <summary>The patient already reported this clinic this week: one report per patient per clinic per week.</summary>
    public const string ReportAlreadySent = "REPORT_ALREADY_SENT";

    /// <summary>The account reached the five reports a day the platform accepts from it, across every clinic.</summary>
    public const string ReportDailyLimit = "REPORT_DAILY_LIMIT";
    /// <summary>One pending submission per doctor: the console has not decided on the first one yet.</summary>
    public const string DoctorVerificationPending = "DOCTOR_VERIFICATION_PENDING";

    /// <summary>The console already approved or refused this submission; a decision is made once.</summary>
    public const string DoctorVerificationReviewed = "DOCTOR_VERIFICATION_REVIEWED";
    public const string RateLimited = "RATE_LIMITED";
    public const string InternalError = "INTERNAL_ERROR";

    /// <summary>
    /// The request ran out of time in the database (the connection pool had no free connection, or a command ran past its
    /// timeout). It is load rather than a bug, so it is told apart from INTERNAL_ERROR and carries a Retry-After.
    /// </summary>
    public const string ServiceBusy = "SERVICE_BUSY";
    public const string ClinicClosed = "CLINIC_CLOSED";

    /// <summary>A treatment plan that has not started yet takes no payment: the money would be in the cash close and
    /// missing from the patient's balance, which counts active and completed plans only (D8).</summary>
    public const string PlanNotStarted = "PLAN_NOT_STARTED";

    /// <summary>The doctor is away on that day. The patient is told the day is not available and never why.</summary>
    public const string DoctorOnLeave = "DOCTOR_ON_LEAVE";

    /// <summary>A leave that touches one already on: a doctor's calendar is one calendar.</summary>
    public const string LeaveOverlap = "LEAVE_OVERLAP";
    public const string CouponInvalid = "COUPON_INVALID";
    public const string CouponExpired = "COUPON_EXPIRED";
    public const string CouponNotStarted = "COUPON_NOT_STARTED";
    public const string CouponExhausted = "COUPON_EXHAUSTED";
    public const string CouponAlreadyUsed = "COUPON_ALREADY_USED";

    /// <summary>
    /// A code that only works for a first booking, offered to an account that has booked before. Its own code because the
    /// patient can act on it: the code is real, it is simply not for this account (Ahmed, Dec 22, 2026).
    /// </summary>
    public const string CouponFirstBookingOnly = "COUPON_FIRST_BOOKING_ONLY";

    /// <summary>A code is one code across the platform: a clinic and a platform coupon cannot share it.</summary>
    public const string CouponCodeTaken = "COUPON_CODE_TAKEN";
    public const string AlreadyReviewed = "ALREADY_REVIEWED";
    public const string NotReviewable = "NOT_REVIEWABLE";
    public const string PaymentStillPaid = "PAYMENT_STILL_PAID";
    public const string PaymentNotAllowed = "PAYMENT_NOT_ALLOWED";

    /// <summary>Cash is collected at the desk once the patient is in the clinic, not against a booking nobody arrived for.</summary>
    public const string PaymentBeforeVisit = "PAYMENT_BEFORE_VISIT";
    public const string OnlineRefundDisabled = "ONLINE_REFUND_DISABLED";

    /// <summary>A partial refund is never more than what is left on the payment or what was paid for that visit.</summary>
    public const string RefundExceedsPaid = "REFUND_EXCEEDS_PAID";
    public const string VideoNotOpen = "VIDEO_NOT_OPEN";

    /// <summary>Access and the visit start on the appointment day, and no more than an hour before the slot.</summary>
    public const string VisitNotOpen = "VISIT_NOT_OPEN";
    public const string AlreadyWaiting = "ALREADY_WAITING";

    /// <summary>The day still has a slot the patient can book, so there is nothing to wait for.</summary>
    public const string DayHasOpenSlots = "DAY_HAS_OPEN_SLOTS";
    public const string ProviderError = "PROVIDER_ERROR";
    public const string RecordLocked = "RECORD_LOCKED";
    public const string StaffLinkExists = "STAFF_LINK_EXISTS";
    public const string AdvanceExceedsSalary = "ADVANCE_EXCEEDS_SALARY";
    public const string AdvanceNotOpen = "ADVANCE_NOT_OPEN";
    public const string AdvanceHasRepayments = "ADVANCE_HAS_REPAYMENTS";
    public const string PayslipExists = "PAYSLIP_EXISTS";
    public const string PayslipNotDraft = "PAYSLIP_NOT_DRAFT";
    public const string PayslipNotFinalized = "PAYSLIP_NOT_FINALIZED";
    /// <summary>
    /// Money is recorded against the plan, so the plan cannot be deleted. A recorded payment is cancelled, never deleted:
    /// deleting the plan would cascade its installments and their payments away.
    /// </summary>
    public const string PlanHasPayments = "PLAN_HAS_PAYMENTS";

    /// <summary>Money is recorded against the installment, whatever the payment's state, so the installment cannot be removed.</summary>
    public const string InstallmentHasPayments = "INSTALLMENT_HAS_PAYMENTS";

    /// <summary>
    /// A desk payment is allocated to the plan, so the plan cannot be deleted: the allocation would go with its
    /// installments. The money is cancelled with its payment, never deleted.
    /// </summary>
    public const string PlanHasAllocations = "PLAN_HAS_ALLOCATIONS";

    /// <summary>A desk payment is allocated to the installment, so the installment cannot be removed.</summary>
    public const string InstallmentHasAllocations = "INSTALLMENT_HAS_ALLOCATIONS";

    /// <summary>The discount is more than the plan still has unpaid: paid money never moves, so the discount cannot reach it.</summary>
    public const string DiscountExceedsRemaining = "DISCOUNT_EXCEEDS_REMAINING";

    /// <summary>The plan is cancelled, completed or fully paid, so it takes no discount.</summary>
    public const string PlanNotDiscountable = "PLAN_NOT_DISCOUNTABLE";

    /// <summary>
    /// The payment never took money: it is pending, failed or cancelled, so there is nothing to receipt. Its own code
    /// because the desk has to tell the patient to pay first, not that the address was wrong (F5, Dec 23, 2026).
    /// </summary>
    public const string ReceiptNotAvailable = "RECEIPT_NOT_AVAILABLE";

    /// <summary>The plan carries a discount, so its lines cannot change until the discount is cleared: the discount is a percentage of the lines it was given on.</summary>
    public const string PlanHasDiscount = "PLAN_HAS_DISCOUNT";

    public const string ExpenseCategoryExists = "EXPENSE_CATEGORY_EXISTS";

    /// <summary>
    /// Two requests tried to create the same clinic's subscription at once and the unique index refused the second. The
    /// caller has nothing to correct, only to read the row that now exists, so this is a 409 and not a 500 (F12.1, Dec 23, 2026).
    /// </summary>
    public const string SubscriptionExists = "SUBSCRIPTION_EXISTS";

    /// <summary>
    /// A desk payment larger than the column can hold: the row could not be written and the caller got a 500 that said
    /// nothing about the amount. Its own code so the desk is told the number, not that something broke (B26, Dec 24, 2026).
    /// </summary>
    public const string PaymentAmountTooLarge = "PAYMENT_AMOUNT_TOO_LARGE";
    /// <summary>
    /// A patient session cannot become a clinic session: the app's session answers for the patient alone, so
    /// /auth/clinic refuses it instead of trading it for a staff token (CS0, Dec 28, 2026).
    /// </summary>
    public const string SessionNotStaff = "SESSION_NOT_STAFF";

    /// <summary>
    /// The account also runs a clinic, so the app cannot delete it: the clinic, its history and its money belong to the
    /// same account. Its own code so the app can say so instead of answering 401 (CS0, Dec 28, 2026).
    /// </summary>
    public const string StaffAccountInPatientSession = "STAFF_ACCOUNT_IN_PATIENT_SESSION";

    /// <summary>A clinic signup request that is not under review cannot be approved or rejected twice (CS1, Dec 28, 2026).</summary>
    public const string ClinicRequestNotPending = "CLINIC_REQUEST_NOT_PENDING";

    /// <summary>
    /// The number already books as a patient. Approving it turns that account into the doctor account, so the admin has to
    /// confirm the number by phone first: the form's number is not verified (owner decision, Dec 28, 2026).
    /// </summary>
    public const string PatientAccountConfirmationRequired = "PATIENT_ACCOUNT_CONFIRMATION_REQUIRED";

    public const string MethodNotAllowed = "METHOD_NOT_ALLOWED";
    public const string WebsiteDomainNotSet = "WEBSITE_DOMAIN_NOT_SET";

    private sealed record Entry(int Status, string TitleEn, string TitleAr, string DetailEn, string DetailAr);

    private static readonly Dictionary<string, Entry> Catalog = new()
    {
        [SubscriptionExists] = new(409, "This clinic already has a subscription", "لهذه العيادة باقة بالفعل.", "Another request created this clinic's subscription at the same moment. Read it back and change it instead of creating it again.", "أنشأ طلب آخر باقة هذه العيادة في اللحظة نفسها. أعد قراءتها وعدّلها بدلًا من إنشائها مرة أخرى."),
        [ValidationFailed] = new(400, "Validation failed", "فشل التحقق من البيانات", "One or more fields are invalid.", "بعض الحقول غير صحيحة."),
        [PaymentAmountTooLarge] = new(400, "Amount too large", "المبلغ أكبر من الحد المسموح", "A single payment can be at most 1,000,000 EGP. Split the amount or check what was typed.", "لا يمكن أن يتجاوز مبلغ الدفعة الواحدة 1,000,000 جنيه. راجع المبلغ المدخل أو قسّمه على دفعات."),
        [OtpInvalid] = new(400, "Invalid code", "رمز غير صحيح", "The verification code is incorrect.", "رمز التحقق غير صحيح."),
        [OtpExpired] = new(400, "Code expired", "انتهت صلاحية الرمز", "The verification code has expired. Request a new one.", "انتهت صلاحية رمز التحقق. اطلب رمزا جديدا."),
        [Unauthorized] = new(401, "Unauthorized", "غير مصرح", "Authentication is required or the token has expired.", "المصادقة مطلوبة أو انتهت صلاحية الجلسة."),
        [SessionExpired] = new(401, "Sign-in step expired", "انتهت خطوة تسجيل الدخول", "This sign-in step expired. Enter your email and password again.", "انتهت صلاحية خطوة تسجيل الدخول. أدخل بريدك وكلمة المرور مرة أخرى."),
        [AccountDeleteRequiresSupport] = new(409, "Account needs review", "الحساب يحتاج إلى مراجعة", "This account has clinic history. Contact support for help deleting it.", "لهذا الحساب سجل لدى العيادة. تواصل مع الدعم للمساعدة في حذفه."),
        [PatientImportFileEmpty] = new(400, "The file has no patients", "الملف لا يحتوي على مرضى", "No patient rows were found in the file. Add at least one row with a name and a phone, then upload it again.", "لا توجد في الملف أي صفوف لمرضى. أضف صفًا واحدًا على الأقل بالاسم ورقم الهاتف، ثم ارفعه مرة أخرى."),
        [PatientImportFileUnreadable] = new(400, "The file could not be read", "تعذّرت قراءة الملف", "The file could not be read as text or as a workbook. Save it again as a CSV or an .xlsx file and upload it.", "تعذّرت قراءة الملف كنص أو كملف Excel. احفظه مرة أخرى بصيغة CSV أو xlsx ثم ارفعه."),
        [PrescriptionTemplateNameTaken] = new(409, "This name is already used", "الاسم مستخدم بالفعل", "A template with this name already exists. Choose another name.", "يوجد قالب بهذا الاسم بالفعل. اختر اسمًا آخر."),
        [PatientImportRetry] = new(409, "Import conflicted", "تعارض الاستيراد", "Another import changed the list while this one was being saved. Please try again.", "غيّر استيراد آخر القائمة أثناء الحفظ. حاول مرة أخرى."),
        [AccountDeleteRetry] = new(409, "Account changed", "تغير الحساب", "Your account changed while it was being deleted. Please try again.", "تغير حسابك أثناء الحذف. حاول مرة أخرى."),
        [Forbidden] = new(403, "Forbidden", "ممنوع", "Your account is not allowed to perform this action.", "حسابك غير مسموح له بتنفيذ هذا الإجراء."),
        [NotFound] = new(404, "Not found", "غير موجود", "The requested resource was not found.", "المورد المطلوب غير موجود."),
        [SlotTaken] = new(409, "Slot no longer available", "الموعد لم يعد متاحا", "Someone just booked this time. Please pick another slot.", "تم حجز هذا الموعد للتو. من فضلك اختر موعدا آخر."),
        [SlotInPast] = new(409, "Slot time has passed", "انقضى وقت الموعد", "This slot's time has already passed. Please pick a later slot.", "وقت هذا الموعد قد مضى. من فضلك اختر موعدا لاحقا."),
        [SlotUnavailable] = new(409, "Slot unavailable", "الموعد غير متاح", "This time is too close to now to be booked. Please pick a later slot.", "هذا الموعد قريب جدا من الوقت الحالي. من فضلك اختر موعدا لاحقا."),
        [SlotOtherDoctor] = new(409, "Slot belongs to another doctor", "الموعد لطبيب آخر", "This slot belongs to another doctor. Pick a slot of the doctor this appointment is with.", "هذا الموعد لطبيب آخر. يرجى اختيار موعد من مواعيد طبيب هذا الحجز."),
        [SlotReserved] = new(409, "Slot is reserved", "الموعد محجوز", "This slot has an appointment. Cancel the appointment first.", "هذا الموعد محجوز. ألغِ الحجز أولا."),
        [SlotHasVisit] = new(409, "Slot holds a visit", "على هذه الفترة زيارة", "A visit still points at this slot, so the slot cannot be deleted: deleting it would erase the visit and its payments and refunds. Only a slot with no visit at all can be removed.", "على هذه الفترة زيارة، فلا يمكن حذفها: حذفها يحذف الزيارة ومدفوعاتها واسترداداتها. الفترات التي ليس عليها زيارة هي فقط التي تُحذف."),
        [SlotOverlap] = new(409, "Slot overlaps", "تداخل في المواعيد", "The slot overlaps another slot of this doctor.", "الموعد يتداخل مع موعد آخر لهذا الطبيب."),
        [InvalidTransition] = new(409, "Invalid status change", "تغيير حالة غير مسموح", "The appointment cannot move to that status.", "لا يمكن نقل الحجز إلى هذه الحالة."),
        [CancelWindowPassed] = new(409, "Cancellation window passed", "انتهت مهلة الإلغاء", "It is too late to change this appointment. Please call the clinic.", "فات وقت تعديل الحجز. من فضلك اتصل بالعيادة."),
        [PhoneInUse] = new(409, "Phone number in use", "رقم الهاتف مستخدم", "This phone number belongs to another account type.", "رقم الهاتف مرتبط بنوع حساب آخر."),
        [EmailTaken] = new(409, "Email already used", "البريد الإلكتروني مستخدم", "An account with this email address already exists.", "يوجد حساب بهذا البريد الإلكتروني بالفعل."),
        [PhoneTaken] = new(409, "Phone already used", "رقم الهاتف مستخدم", "An account with this phone number already exists.", "يوجد حساب بهذا الرقم بالفعل."),
        [LastAdmin] = new(409, "Last super admin", "آخر مشرف عام", "You cannot deactivate yourself or the last active super admin.", "لا يمكنك تعطيل نفسك أو آخر مشرف عام نشط."),
        [MembershipExists] = new(409, "Already on this clinic", "موجود في هذه العيادة بالفعل", "This person is already on this clinic's team.", "هذا الشخص موجود في فريق هذه العيادة بالفعل."),
        [StatsRangeTooLong] = new(400, "Range is too long", "المدة أطول من المسموح", "The range can cover at most 366 days. Narrow it and ask again.", "لا يمكن أن تغطي المدة أكثر من 366 يوماً. قلّل المدة ثم أعد المحاولة."),
        [PatientNameRequired] = new(400, "Your name is required", "الاسم مطلوب", "Add your name before booking: the clinic reads it on its list.", "من فضلك اكتب اسمك قبل الحجز، لأن العيادة تراه في قائمة المواعيد."),
        [MemberHasAppointments] = new(409, "Appointments still booked", "لا تزال هناك مواعيد محجوزة", "This doctor still has appointments booked. Cancel or move them first.", "لا يزال لدى هذا الطبيب مواعيد محجوزة. ألغِها أو انقلها أولا."),
        [FamilyMemberHasAppointments] = new(409, "Upcoming booking still open", "لا يزال هناك حجز قادم", "This family member still has an upcoming booking. Cancel it first, then remove them.", "لا يزال لدى هذا الفرد من العائلة حجز قادم. ألغِ الحجز أولًا، ثم احذف الفرد."),
        [DoctorNotOnClinic] = new(409, "Doctor is off the clinic", "الطبيب خارج العيادة", "This doctor is no longer on the clinic's team, so he cannot be published. Add him back to the clinic first.", "هذا الطبيب لم يعد ضمن فريق العيادة، لذلك لا يمكن نشره. أضفه إلى العيادة أولا."),
        [FavoritesFull] = new(409, "Favourites list is full", "قائمة الأطباء المفضلين ممتلئة", "You can save up to 100 doctors. Remove one to save another.", "يمكنك حفظ 100 طبيب كحد أقصى. احذف أحد الأطباء لحفظ طبيب آخر."),
        [BookingLimit] = new(409, "Booking limit reached", "تم الوصول إلى الحد الأقصى للحجوزات", "You have reached the booking limit. Cancel an upcoming booking or pick another day.", "وصلت إلى الحد الأقصى للحجوزات. ألغِ حجزًا قادمًا أو اختر يومًا آخر."),
        [FeatureLocked] = new(409, "Switch set by the platform", "المفتاح محدد من المنصة", "The platform set this switch for your clinic, so it cannot be changed from the clinic settings. Ask the platform admin to change it.", "حددت المنصة هذا المفتاح لعيادتك، فلا يمكن تغييره من إعدادات العيادة. اطلب من مدير المنصة تغييره."),
        [FeatureDisabled] = new(403, "Feature unavailable", "الخدمة غير متاحة", "This feature is turned off for this clinic. Please call the clinic.", "هذه الخدمة غير مفعلة لدى العيادة. من فضلك اتصل بالعيادة."),
        [WebsiteDomainNotSet] = new(409, "Website domain not set", "نطاق الموقع غير مضبوط", "The website's own domain is not set for this deployment yet, so a printed link would not work.", "لم يُضبط نطاق الموقع لهذه النسخة بعد، لذلك لا يمكن طباعة الرابط."),
        [BookingUnavailable] = new(403, "Booking not available", "الحجز غير متاح", "Booking is not available at this clinic right now. You can contact the clinic or try another clinic.", "الحجز غير متاح في هذه العيادة الآن. يمكنك التواصل مع العيادة أو تجربة عيادة أخرى."),
        [PatientBlockedAtClinic] = new(409, "Patient is blocked here", "المريض محظور في العيادة", "This patient is blocked at this clinic, so a new booking cannot be made here. Lift the block first.", "هذا المريض محظور في هذه العيادة، فلا يمكن إنشاء حجز جديد له هنا. ألغِ الحظر أولًا."),
        [PatientAlreadyBlocked] = new(409, "Already blocked", "المريض محظور بالفعل", "This patient is already blocked at this clinic.", "هذا المريض محظور في هذه العيادة بالفعل."),
        [ReportAlreadySent] = new(409, "Report already sent", "تم إرسال البلاغ بالفعل", "You have already reported this clinic this week. It is one report per clinic per week.", "لقد أبلغت عن هذه العيادة هذا الأسبوع بالفعل. يُسمح ببلاغ واحد لكل عيادة في الأسبوع."),
        [ReportDailyLimit] = new(429, "Too many reports today", "بلاغات كثيرة اليوم", "You have sent five reports today. You can report again tomorrow.", "أرسلت خمسة بلاغات اليوم. يمكنك الإبلاغ مرة أخرى غدًا."),
        [DoctorVerificationPending] = new(409, "Verification already waiting", "طلب التوثيق بانتظار القرار بالفعل", "This doctor already has papers waiting for the console to decide. Wait for the decision before sending again.", "لدى هذا الطبيب أوراق توثيق تنتظر قرار المنصة. انتظر القرار قبل الإرسال مرة أخرى."),
        [DoctorVerificationReviewed] = new(409, "Verification already decided", "تم اتخاذ قرار في التوثيق بالفعل", "This submission was already approved or refused, so it cannot be decided again. Send the papers again for a new review.", "تمت الموافقة على هذا الطلب أو رفضه من قبل، فلا يمكن اتخاذ قرار فيه مرة أخرى. أرسل الأوراق من جديد لمراجعة جديدة."),
        [RateLimited] = new(429, "Too many requests", "طلبات كثيرة", "Too many requests. Please try again later.", "طلبات كثيرة جدا. حاول مرة أخرى لاحقا."),
        [ClinicClosed] = new(409, "Clinic closed", "العيادة مغلقة", "The clinic is closed on this date. Please pick another day.", "العيادة مغلقة في هذا اليوم. من فضلك اختر يوما آخر."),
        [PlanNotStarted] = new(409, "The plan has not started", "الخطة لم تبدأ بعد", "Start the treatment plan first, then record the payment.", "ابدأ خطة العلاج أولاً، ثم سجّل الدفعة."),
        [DoctorOnLeave] = new(409, "Doctor is away", "الطبيب في إجازة", "The doctor is away on this date. Please pick another day.", "الطبيب في إجازة في هذا اليوم. من فضلك اختر يومًا آخر."),
        [LeaveOverlap] = new(409, "Leave overlaps another leave", "الإجازة تتداخل مع إجازة أخرى", "These days touch a leave that is already on. Cancel that leave first, or pick other days.", "تتداخل هذه الأيام مع إجازة سارية بالفعل. ألغِ تلك الإجازة أولًا، أو اختر أيامًا أخرى."),
        [CouponInvalid] = new(422, "Coupon not valid", "الكوبون غير صالح", "This coupon cannot be applied to the booking.", "لا يمكن تطبيق هذا الكوبون على الحجز."),
        [CouponExpired] = new(422, "Coupon expired", "انتهت صلاحية الكوبون", "This coupon has expired. Ask the clinic for a current one.", "انتهت صلاحية هذا الكوبون. اسأل العيادة عن كوبون سارٍ."),
        [CouponNotStarted] = new(422, "Coupon not valid yet", "الكوبون لم يبدأ بعد", "This coupon is not valid yet. It works from its first valid day.", "هذا الكوبون غير سارٍ بعد. يعمل من أول يوم صلاحية له."),
        [CouponExhausted] = new(422, "Coupon used up", "انتهى عدد استخدامات الكوبون", "This coupon has reached its limit of uses.", "وصل هذا الكوبون إلى الحد الأقصى من مرات الاستخدام."),
        [CouponAlreadyUsed] = new(422, "Coupon already used", "الكوبون مستخدم بالفعل", "You have already used this coupon the number of times it allows.", "لقد استخدمت هذا الكوبون بالعدد المسموح به بالفعل."),
        [CouponFirstBookingOnly] = new(422, "First booking only", "هذا الكود لأول حجز فقط", "This code is for a first booking only.", "هذا الكود لأول حجز فقط."),
        [CouponCodeTaken] = new(409, "Coupon code already used", "كود الكوبون مستخدم", "This code is already used by another coupon, at a clinic or on the platform.", "هذا الكود مستخدم بالفعل في كوبون آخر، في عيادة أو على المنصة."),
        [AlreadyReviewed] = new(409, "Already reviewed", "تم التقييم مسبقا", "You have already reviewed this visit.", "لقد قمت بتقييم هذه الزيارة من قبل."),
        [NotReviewable] = new(409, "Visit cannot be reviewed", "لا يمكن تقييم الزيارة", "Only completed visits can be reviewed.", "يمكن تقييم الزيارات المكتملة فقط."),
        [PaymentStillPaid] = new(409, "Visit still holds a payment", "لا تزال الزيارة مدفوعة", "This visit still holds a payment. Refund it first, then correct the visit to a no-show.", "لا تزال على هذه الزيارة دفعة مسجلة. استردّ المبلغ أولًا، ثم صحّح الزيارة إلى «لم يحضر»."),
        // The same refusal serves the desk's cash and the patient's online attempt, so it must not say "online": a cash
        // payment was being refused with a message about the internet (the owner's finding on the test build, 29 Dec 2026).
        [PaymentNotAllowed] = new(409, "Payment not allowed", "الدفع غير متاح", "A payment cannot be taken for this booking. It may already be paid, have nothing due, or be in a state that does not allow payment.", "لا يمكن تسجيل دفعة على هذا الحجز: قد يكون مدفوعًا بالفعل، أو لا يوجد عليه مبلغ مستحق، أو أن حالته لا تسمح بالدفع."),
        [PaymentBeforeVisit] = new(409, "Payment not open yet", "الدفع لم يبدأ بعد", "This visit has not been checked in yet. Cash is recorded once the patient is in the clinic.", "لم يتم تسجيل وصول المريض بعد. يتم تسجيل الدفع بعد وصوله إلى العيادة."),
        [RefundExceedsPaid] = new(409, "Refund is more than was paid", "المبلغ أكبر من المدفوع", "The amount is more than what is left on this payment, or more than what was paid for this visit. Lower the amount and try again.", "المبلغ أكبر من المتبقي على الدفعة أو من المدفوع للزيارة. قلّل المبلغ وحاول مرة أخرى."),
        [OnlineRefundDisabled] = new(409, "Online refund unavailable", "استرداد الدفع الإلكتروني غير متاح", "Online payments are switched off for this clinic, so only a cash payment can be refunded here. Turn online payments on to refund this one.", "الدفع الإلكتروني متوقف في هذه العيادة، لذلك لا يمكن هنا إلا استرداد دفعة نقدية. فعّل الدفع الإلكتروني لاسترداد هذه الدفعة."),
        [VideoNotOpen] = new(409, "Video room not open", "غرفة الفيديو غير متاحة", "The video room opens 15 minutes before the visit and closes 30 minutes after it ends.", "تفتح غرفة الفيديو قبل الموعد بـ 15 دقيقة وتغلق بعد انتهائه بـ 30 دقيقة."),
        [VisitNotOpen] = new(409, "Visit not open yet", "الزيارة لم تبدأ بعد", "Access and the visit start no more than an hour before the slot.", "تسجيل الوصول وبدء الكشف متاحان قبل الموعد بساعة على الأكثر."),
        [AlreadyWaiting] = new(409, "Already on the waiting list", "أنت في قائمة الانتظار بالفعل", "You are already waiting for this doctor on that day.", "أنت في قائمة الانتظار لهذا الطبيب في هذا اليوم بالفعل."),
        [DayHasOpenSlots] = new(409, "Day still has open slots", "في هذا اليوم مواعيد متاحة", "This day still has slots you can book. Book one of them instead of waiting for it.", "لا تزال هناك مواعيد متاحة في هذا اليوم. احجز أحدها بدلًا من الانتظار."),
        [RecordLocked] = new(409, "Record is locked", "السجل مغلق", "A signed consent can not be edited, replaced or deleted.", "لا يمكن تعديل الإقرار الموقّع أو استبداله أو حذفه."),
        [StaffLinkExists] = new(409, "Already linked", "مرتبط بالفعل", "That account is already linked to a staff record in this clinic.", "هذا الحساب مرتبط بسجل موظف آخر في هذه العيادة."),
        [AdvanceExceedsSalary] = new(422, "Advance is over the salary", "السلفة أكبر من المرتب الشهري", "An advance cannot be more than the staff member's monthly salary. Lower the amount, or update the salary first.", "لا يمكن أن تكون السلفة أكبر من المرتب الشهري. قلّل المبلغ، أو عدّل المرتب أولًا."),
        [AdvanceNotOpen] = new(409, "Advance already closed", "السلفة مغلقة", "This advance is cancelled or paid back already. It cannot be cancelled again.", "هذه السلفة ملغاة أو مسددة بالفعل. لا يمكن إلغاؤها مرة أخرى."),
        [AdvanceHasRepayments] = new(409, "Advance partly paid back", "تم سداد جزء من السلفة", "Instalments have already been taken off payslips for this advance, so it cannot be cancelled. Cancel or reopen the payslips first.", "تم خصم أقساط من مرتبات لهذه السلفة، فلا يمكن إلغاؤها. ألغِ أو أعد فتح المرتبات أولا."),
        [PayslipExists] = new(409, "Payslip already exists", "كشف المرتب موجود بالفعل", "This person already has a payslip for that month.", "يوجد كشف مرتب لهذا الشخص عن نفس الشهر بالفعل."),
        [PayslipNotDraft] = new(409, "Payslip is not a draft", "كشف المرتب ليس مسودة", "Only a draft can be changed or finalized. Reopen it first.", "لا يمكن تعديل الكشف أو تثبيته إلا وهو مسودة. أعد فتح الكشف أولًا."),
        [PayslipNotFinalized] = new(409, "Payslip is not finalized", "كشف المرتب غير مثبت", "Only a finalized payslip can be marked paid or reopened.", "لا يمكن تسجيل صرف الكشف أو إعادة فتحه إلا وهو مثبت."),
        [ExpenseCategoryExists] = new(409, "Category already exists", "الفئة موجودة بالفعل", "This clinic already has an expense category with that name.", "توجد فئة مصاريف بنفس الاسم في هذه العيادة بالفعل."),
        [PlanHasPayments] = new(409, "Plan has payments recorded", "على الخطة دفعات مسجلة", "Money is recorded against this plan, so it cannot be deleted. Cancel the plan instead: a recorded payment is cancelled, never deleted.", "توجد دفعات مسجلة على هذه الخطة، فلا يمكن حذفها. ألغِ الخطة بدلًا من حذفها؛ الدفعة المسجلة تُلغى ولا تُحذف أبدًا."),
        [InstallmentHasPayments] = new(409, "Installment has payments recorded", "على القسط دفعات مسجلة", "Money is recorded against this installment, so it cannot be removed. Cancel the payment instead: a recorded payment is cancelled, never deleted.", "توجد دفعات مسجلة على هذا القسط، فلا يمكن حذفه. ألغِ الدفعة بدلًا من حذفه؛ الدفعة المسجلة تُلغى ولا تُحذف أبدًا."),
        [PlanHasAllocations] = new(409, "Plan has money allocated", "على الخطة مبالغ مخصصة", "A desk payment is allocated to this plan, so it cannot be deleted. Cancel the plan instead: money that touched the plan is never deleted.", "يوجد مبلغ من دفعة مسجلة مخصص لهذه الخطة، فلا يمكن حذفها. ألغِ الخطة بدلًا من حذفها؛ المبلغ المسجل لا يُحذف أبدًا."),
        [InstallmentHasAllocations] = new(409, "Installment has money allocated", "على القسط مبالغ مخصصة", "A desk payment is allocated to this installment, so it cannot be removed. Cancel the plan instead: money that touched the plan is never deleted.", "يوجد مبلغ من دفعة مسجلة مخصص لهذا القسط، فلا يمكن حذفه. ألغِ الخطة بدلًا من حذفه؛ المبلغ المسجل لا يُحذف أبدًا."),
        [DiscountExceedsRemaining] = new(400, "Discount is more than what is unpaid", "الخصم أكبر من المتبقي", "The discount is more than the plan has left to pay. Money already paid is never changed, so choose a smaller percentage.", "الخصم أكبر من المبلغ المتبقي على الخطة. المبالغ المدفوعة لا تتغير، لذا اختر نسبة أصغر."),
        [PlanNotDiscountable] = new(409, "This plan takes no discount", "الخطة لا تقبل خصما", "A cancelled, completed or fully paid plan cannot be discounted.", "لا يمكن تطبيق خصم على خطة ملغاة أو مكتملة أو مدفوعة بالكامل."),
        [ReceiptNotAvailable] = new(409, "No receipt for this payment", "لا يمكن إصدار إيصال لهذه الدفعة", "Only money the clinic actually took has a receipt. A payment that is pending, failed or cancelled, and a cancelled plan payment, have none.", "لا يمكن إصدار إيصال لدفعة لم تُحصَّل."),
        [PlanHasDiscount] = new(409, "Plan has a discount", "على الخطة خصم مطبّق", "The plan's lines cannot change while it carries a discount. Clear the discount first, change the lines, then apply it again.", "لا يمكن تعديل بنود الخطة وعليها خصم. أزل الخصم أولًا، ثم عدّل البنود، ثم طبّق الخصم من جديد."),
        [CalendarNotConfigured] = new(409, "Calendar is not set up", "تقويم Google غير مُعدّ", "The doctor's Google Calendar is not set up on this server yet: the platform admin has to add the Google OAuth client first.", "لم يُعدّ تقويم Google للطبيب على هذا الخادم بعد. يجب أن يضيف مدير المنصة بيانات Google OAuth أولًا."),
        [CalendarSyncFailed] = new(502, "Calendar write failed", "فشلت الكتابة في التقويم", "Google did not accept the calendar write. It is retried on its own and the booking is unaffected.", "لم تقبل Google الكتابة في التقويم. تُعاد المحاولة تلقائيًا، ولم يتأثر الحجز."),
        [CalendarExchangeFailed] = new(502, "Google refused the connection", "رفضت Google الربط", "Google did not accept this connection. Start it again from the doctor's page.", "لم تقبل Google هذا الربط. ابدأه مرة أخرى من صفحة الطبيب."),
        [ProviderError] = new(502, "Provider error", "خطأ في مزود الخدمة", "The external provider failed. Please try again later.", "تعذر الاتصال بمزود الخدمة الخارجي. حاول مرة أخرى لاحقا."),
        [SessionNotStaff] = new(403, "Not a clinic session", "هذه ليست جلسة عيادة", "This session answers for the patient app. Sign in to the dashboard to work on a clinic.", "هذه الجلسة خاصة بتطبيق المرضى. سجّل الدخول إلى لوحة التحكم للعمل على العيادة."),
        [StaffAccountInPatientSession] = new(409, "Clinic account", "حساب عيادة", "This number also runs a clinic, so the account cannot be deleted from the app. Contact support.", "هذا الرقم يدير عيادة أيضًا، فلا يمكن حذف الحساب من التطبيق. تواصل مع الدعم."),
        [ClinicRequestNotPending] = new(409, "Request already decided", "الطلب تمت مراجعته بالفعل", "This request was approved or rejected already. Reload the list to see its state.", "تمت الموافقة على هذا الطلب أو رفضه بالفعل. أعد تحميل القائمة لمعرفة حالته."),
        [PatientAccountConfirmationRequired] = new(409, "Confirm the number first", "أكّد الرقم أولًا", "This number already books as a patient. Confirm by phone that it belongs to the doctor, then approve.", "هذا الرقم مسجل كمريض بالفعل. أكّد بمكالمة أنه يخص الطبيب، ثم وافق."),
        [MethodNotAllowed] = new(405, "Method not allowed", "العملية غير متاحة", "This operation is not available at this address.", "هذه العملية غير متاحة على هذا العنوان."),
        [InternalError] = new(500, "Internal error", "خطأ داخلي", "Something went wrong.", "حدث خطأ ما."),
        [ServiceBusy] = new(503, "Service is busy", "الخدمة مشغولة", "The service is busy right now. Please try again in a few seconds.", "الخدمة مشغولة الآن. حاول مرة أخرى بعد ثوانٍ."),
    };

    public static int StatusOf(string code) => Catalog[code].Status;

    public static string TitleOf(string code, string lang) => lang == "en" ? Catalog[code].TitleEn : Catalog[code].TitleAr;

    public static string DetailOf(string code, string lang) => lang == "en" ? Catalog[code].DetailEn : Catalog[code].DetailAr;

    public static string FromStatus(int status) => status switch
    {
        401 => Unauthorized,
        403 => Forbidden,
        404 => NotFound,
        405 => MethodNotAllowed,
        429 => RateLimited,
        503 => ServiceBusy,
        >= 500 => InternalError,
        _ => ValidationFailed,
    };
}
