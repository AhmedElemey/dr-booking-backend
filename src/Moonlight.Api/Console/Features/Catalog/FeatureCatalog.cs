namespace Moonlight.Api.Console.Features.Catalog;

public sealed record FeatureDefinition(
    string Key,
    string NameAr,
    string NameEn,
    string DescriptionAr,
    string DescriptionEn,
    string Group,
    bool Available,
    bool DefaultEnabled,
    string? SetupNoteAr = null,
    string? SetupNoteEn = null);

public static class FeatureCatalog
{
    private static readonly List<FeatureDefinition> Entries =
    [
        new("mobileApp", "تطبيق الموبايل", "Mobile app", "تطبيق للمرضى على أندرويد وآيفون.", "A patient app for Android and iOS.", "Channels", true, true),
        new("website", "الموقع الإلكتروني", "Website", "موقع للحجز عبر الإنترنت.", "A public website with online booking.", "Channels", true, true),
        new("guestBrowsing", "التصفح كزائر", "Guest browsing", "السماح بتصفح الأطباء والمواعيد قبل تسجيل الدخول.", "Let visitors browse doctors and slots before signing in.", "Booking", true, true),
        new("patientSelfService", "تعديل الحجز بواسطة المريض", "Patient self-service", "يستطيع المريض إلغاء الحجز أو تغيير موعده بنفسه.", "Patients can cancel or reschedule their own bookings.", "Booking", true, true),
        new("pushReminders", "تذكيرات الإشعارات", "Push reminders", "إرسال إشعارات التأكيد والتذكير بالمواعيد.", "Send booking confirmations and appointment reminders as push notifications.", "Notifications", true, true),
        new("smsNotifications", "رسائل SMS", "SMS notifications", "إرسال الإشعارات عبر رسائل SMS.", "Send notifications by SMS.", "Notifications", true, false),
        new("englishLanguage", "اللغة الإنجليزية", "English language", "إتاحة الواجهة بالإنجليزية بجانب العربية.", "Offer the English interface alongside Arabic.", "Language", true, true),
        new("multiBranch", "تعدد الفروع", "Multiple branches", "إدارة أكثر من فرع للعيادة.", "Manage more than one clinic branch.", "Organisation", true, true),
        new("onlinePayments", "الدفع الإلكتروني", "Online payments", "دفع رسوم الكشف عبر الإنترنت.", "Collect consultation fees online.", "Payments", true, false,
            "يتطلب إعداد مزود الدفع في الخادم: Payments:Provider=Paymob مع مفاتيح Paymob. بدونها تعمل صفحة دفع تجريبية.",
            "Needs setup in the clinic backend: Payments:Provider=Paymob plus the Paymob keys. Without them a mock checkout is used."),
        new("whatsappReminders", "تذكيرات واتساب", "WhatsApp reminders", "إرسال التذكيرات عبر واتساب.", "Send reminders over WhatsApp.", "Notifications", true, false,
            "يتطلب إعدادا في الخادم: WhatsApp:Provider=Meta مع مفاتيح واتساب. بدونها تُسجَّل الرسائل فقط دون إرسال.",
            "Needs setup in the clinic backend: WhatsApp:Provider=Meta plus the WhatsApp keys. Without them messages are only logged, not sent."),
        new("whatsappOtp", "رموز الدخول عبر واتساب", "WhatsApp login codes", "إرسال رمز الدخول عبر واتساب بدل SMS، مع الرجوع إلى SMS عند الفشل.", "Send login codes over WhatsApp instead of SMS, falling back to SMS if it fails.", "Notifications", true, false),
        new("waitingList", "قائمة الانتظار", "Waiting list", "تسجيل المرضى في قائمة انتظار للمواعيد الممتلئة.", "Let patients join a waiting list for full slots.", "Booking", true, false),
        new("liveQueue", "قائمة الانتظار الحية", "Live queue", "متابعة وصول المرضى وترتيبهم في العيادة لحظة بلحظة.", "Track patient arrivals and the in-clinic queue in real time.", "Booking", true, false),
        new("manualReview", "تأكيد الحجز يدويا", "Manual booking review", "تبقى الحجوزات بانتظار تأكيد العيادة قبل أن تصبح مؤكدة.", "Bookings wait for the clinic to confirm them before they are final.", "Booking", true, false),
        new("publicPrices", "إظهار الأسعار للجميع", "Public prices", "إظهار أسعار الكشف للمرضى والزوار.", "Show consultation prices to patients and visitors.", "Booking", true, true),
        new("holidayCalendar", "تقويم الإجازات", "Holiday calendar", "إغلاق العيادة في الإجازات الرسمية تلقائيا.", "Close the clinic automatically on public holidays.", "Organisation", true, false),
        new("workingHoursTemplates", "قوالب ساعات العمل", "Working hours templates", "قوالب جاهزة لجداول عمل الأطباء.", "Reusable working-hours templates for doctors.", "Organisation", true, false),
        new("patientBlock", "حظر المرضى", "Patient blocking", "منع حساب مريض من الحجز في العيادة، بسبب مسجل في السجل، مع إمكانية فك الحظر في أي وقت.", "Stop a patient's account from booking at this clinic, with a reason that is recorded, and lift the block at any time.", "Booking", true, false),
        new("noShowRule", "قاعدة الغياب", "No-show rule", "تنبيه أحمر على المريض الذي يتغيب، وحظر تلقائي عند الحد الذي تحدده العيادة.", "A red alert on the patient who keeps not turning up, and an automatic block when the clinic's limit is reached.", "Booking", true, false),
        new("followUpVisits", "زيارة المتابعة", "Follow-up visits", "يحدد الطبيب للمريض موعد عودته بعد عدد من الأيام، ويظهر الموعد في الحجز وفي ملف المريض.", "The doctor says when the patient comes back, and the due date shows on the visit and on the patient's own booking.", "Booking", true, false),
        new("doctorVerification", "توثيق الأطباء", "Doctor verification", "يرفع الطبيب أو مدير العيادة رقم النقابة وصورة بطاقة النقابة، ويوافق الكونسول أو يرفض مع ذكر السبب، وتظهر الشارة في الموقع والتطبيق ما دامت بيانات الطبيب دون تغيير.", "The doctor or the clinic admin sends the syndicate number and a photo of the card, the console approves or refuses it with a reason, and the badge shows on the site and in the app while the doctor's data stays as it was.", "Records", true, false),
        new("clinicReports", "بلاغات المرضى", "Patient reports", "يبلّغ المريض عن عيادة من الموقع أو التطبيق، ويصل البلاغ إلى الكونسول فقط: لا تعرف العيادة من أبلغ ولا بوجود البلاغ.", "A patient reports a clinic from the site or the app. The report reaches the console only: the clinic never learns who reported it or that a report exists.", "Insight", true, false),
        new("partialRefund", "استرداد جزء من الدفعة", "Partial refund", "استرداد جزء من دفعة نقدية أو إنستاباي أو محفظة، بسبب مسجل، دون إلغاء الدفعة كاملة.", "Give part of a cash, InstaPay or wallet payment back, with a recorded reason, without reversing the whole payment.", "Payments", true, false),
        new("patientImport", "قائمة مرضى العيادة", "Clinic patient list", "العيادة تحتفظ بقائمة مرضاها الخاصة (الاسم والرقم) بجانب مرضاها الذين زاروها، دون فتح أي ملف طبي.", "The clinic keeps its own list of patients (a name and a phone) next to the patients it has seen, without opening any medical file.", "Records", true, false),
        new("paymentReceipts", "إيصال دفع للمريض", "Payment receipt", "إيصال دفع للمريض: المبلغ والطريقة والمتبقي، ومكتوب عليه أنه ليس فاتورة ضريبية.", "A payment receipt for the patient: the amount, the way it came in and what is left, marked as not a tax invoice.", "Payments", true, false),
        new("teamManagement", "إدارة فريق العيادة", "Team management", "سجلات الموظفين والرواتب وتاريخ التغييرات.", "Staff records, salaries and their history.", "Organisation", true, false),
        new("clinicFinance", "حسابات العيادة", "Clinic finance", "تسجيل المصروفات وتقرير المبالغ الخارجة من العيادة.", "Record expenses and read what left the clinic.", "Payments", true, false),
        new("customPermissions", "صلاحيات مخصصة", "Custom permissions", "يمكن لصاحب العيادة تحديد ما يراه كل دور وكل عضو وما يعدله، والخادم هو من يتحقق من ذلك.", "The clinic's owner sets what each role and each member sees and edits, and the server enforces it.", "Organisation", true, false),
        new("clinicSignup", "تسجيل العيادات", "Clinic signup", "بانر «هل أنت طبيب؟ سجّل عيادتك معنا» على الموقع والتطبيق، ونموذج طلب يراجعه الكونسول قبل إنشاء أي عيادة أو حساب.", "The «are you a doctor? register your clinic» banner on the site and the app, and a request form the console reviews before any clinic or account exists.", "Channels", true, false),
        new("clinicQrCode", "رابط العيادة ورمز QR", "Clinic link and QR", "نسخ رابط العيادة وتحميل رمز QR للطباعة، من صفحة العيادة.", "Copy the clinic's link and download its QR for printing, from the clinic page.", "Channels", true, false),
        new("dentalPlans", "خطة علاج الأسنان", "Dental treatment plans", "خطة علاج على مراحل، بأسعار من قائمة إجراءات العيادة.", "Staged treatment plans, priced from the clinic's own list.", "Dental", true, false),
        new("dentalInstallments", "أقساط خطة العلاج", "Treatment plan installments", "تقسيم خطة العلاج إلى أقساط ومتابعة المدفوع والمتبقي.", "Split a treatment plan into installments and track what is paid and what is left.", "Dental", true, false),
        new("treatmentPlanDiscount", "خصم على خطة العلاج", "Treatment plan discount", "يخصم مدير العيادة نسبة من خطة العلاج بحد أقصى تحدده العيادة وبسبب مسجل، ويُطرح الخصم من الأقساط التي لم تُدفع بعد.", "The clinic admin takes a percentage off a treatment plan, up to a cap the clinic sets and with a recorded reason; it comes off the unpaid installments.", "Dental", true, false),
        new("patientRecords", "ملفات المرضى", "Patient records", "سجل طبي لكل مريض.", "A medical record for every patient.", "Records", true, false),
        new("reviews", "تقييمات المرضى", "Reviews", "تقييمات وآراء المرضى عن الأطباء.", "Patient ratings and reviews for doctors.", "Growth", true, false),
        new("favoriteDoctors", "الأطباء المفضلون", "Favourite doctors", "يحفظ المريض الطبيب في قائمته، ويجده في التطبيق والموقع.", "A patient saves a doctor to his own list and finds him again in the app and on the site.", "Growth", true, true),
        new("referralSource", "كيف عرفت بنا", "How did you hear about us", "سؤال اختياري عند الحجز، وتقرير لمدير العيادة بعدد الإجابات.", "An optional question at booking, and a report for the admin counting the answers.", "Growth", true, false),
        new("reports", "التقارير", "Reports", "تقارير الحجوزات والإيرادات.", "Booking and revenue reports.", "Insight", true, false),
        new("promotions", "العروض والخصومات", "Promotions", "عروض وكوبونات خصم.", "Offers and discount coupons.", "Growth", true, false),
        new("recallCampaigns", "حملات الاستدعاء", "Recall campaigns", "تذكير المرضى بالزيارات الدورية.", "Remind patients about routine visits.", "Growth", true, false),
        new("videoConsultation", "الاستشارة بالفيديو", "Video consultation", "استشارات طبية عن بعد.", "Remote video consultations.", "Channels", true, false,
            "يعمل مباشرة عبر Jitsi دون مفاتيح.",
            "Works out of the box with Jitsi; no keys needed."),
        new("familyAccounts", "حسابات العائلة", "Family accounts", "حجز مواعيد لأفراد العائلة من حساب واحد.", "Book for family members from one account.", "Booking", true, false),
        new("doctorLeave", "إجازة الطبيب", "Doctor leave", "أيام يكون فيها الطبيب خارج العيادة: لا يمكن حجز مواعيده في تلك الأيام، وتظهر حجوزات الفترة لمدير العيادة ليُلغيها أو ينقلها.", "The doctor's own days away: his times cannot be booked on them, and the bookings inside them are listed for the admin to cancel or move.", "Booking", true, false),
        new("dentalChart", "مخطط الأسنان", "Dental chart", "مخطط أسنان المريض داخل ملفه. يمكن لصاحب العيادة فتحه وإغلاقه لعيادته، ويمكن للكونسول إغلاقه على مستوى المنصة.", "The patient's dental chart inside the file. The clinic owner opens or closes it for his clinic; the console can still close it platform-wide.", "Records", true, false),
        new("cashClose", "إغلاق صندوق اليوم", "Cash close", "عدّ النقد في الدرج في نهاية اليوم وإغلاق الصندوق، ومقارنته بما توقعه النظام، مع توضيح أي فرق في ملاحظة.", "Count the drawer at the end of the day, close it against what the system expected, and explain any gap in a note.", "Payments", true, false),
        new("prescriptionTemplates", "قوالب الروشتة", "Prescription templates", "يحفظ الطبيب الأدوية والجرعات التي يكررها ويضيفها إلى الروشتة بضغطة واحدة، والقوالب خاصة به وحده.", "A doctor saves the drugs and doses he repeats and adds them to a prescription in one tap. The templates are his own.", "Records", true, false),
        new("inventory", "المخزون", "Inventory", "الخامات والكميات وحد التنبيه والصرف.", "Materials, quantities, a low-stock threshold and what was used.", "Records", true, false),
        new("labOrders", "طلبات المعمل", "Lab orders", "طلبات العمل للمعامل: نوع الشغل والسن والمعمل وتاريخ التسليم والحالة والتكلفة.", "Send work to a dental lab: what it is, which tooth, which lab, when it is due, its state and cost.", "Records", true, false),
        new("doctorCalendarSync", "تقويم جوجل للطبيب", "Doctor's Google Calendar", "تظهر مواعيد الطبيب في تقويم جوجل الخاص به وحده، باتجاه واحد من جانبنا: يُكتب الحجز، ويُحذف عند الإلغاء، دون اسم المريض أو سبب الزيارة.", "The doctor's visits appear in his own Google Calendar, one direction only: a booking is written, a cancellation removes it, and the patient's name and reason are never part of it.", "Channels", true, false,
            "يتطلب إعدادا في الخادم: Calendar:ClientId وCalendar:ClientSecret وCalendar:RedirectUri من مشروع Google Cloud الخاص بصاحب المنصة. بدونها تعرض شاشة الطبيب أن الخدمة لم تُضبط بعد.",
            "Needs setup in the clinic backend: Calendar:ClientId, Calendar:ClientSecret and Calendar:RedirectUri from the owner's Google Cloud project. Without them the doctor's screen says the server is not set up yet."),
        new("insurance", "التأمين الطبي", "Insurance", "قبول شركات التأمين الطبي.", "Accept insurance providers.", "Payments", true, false),
    ];

    public static IReadOnlyList<FeatureDefinition> All => Entries;

    // Test hook: lets tests add a synthetic entry (e.g. an unavailable one) to exercise the coming-soon path.
    internal static void RegisterForTesting(FeatureDefinition definition) => Entries.Add(definition);

    public static FeatureDefinition? Find(string key) => All.FirstOrDefault(f => f.Key == key);

    public static IEnumerable<FeatureDefinition> Available => All.Where(f => f.Available);
}
