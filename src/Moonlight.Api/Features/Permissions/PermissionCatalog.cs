using Moonlight.Api.Domain;

namespace Moonlight.Api.Features.Permissions;

/// <summary>
/// One permission the clinic's owner can set: what it guards, and who holds it before he changes anything. The two
/// defaults are the rule the dashboard runs on today (reception's split, the money staying with the admin), so a clinic
/// that never opens the permissions screen keeps exactly the rules it has.
/// </summary>
public sealed record PermissionDefinition(
    string Key,
    string Group,
    string NameAr,
    string NameEn,
    string DescriptionAr,
    string DescriptionEn,
    bool DoctorDefault,
    bool StaffDefault,
    bool AdminHas = true,
    // A key only a doctor's own account may hold: it is the doctor's work, so the owner cannot hand it to reception.
    bool DoctorOnly = false);

/// <summary>The permission keys. A key is a stable string: the database, the API and the dashboard all use this spelling.</summary>
public static class PermissionKeys
{
    public const string PatientsView = "patients.view";
    // The patient's own number, apart from opening the file: the WhatsApp reminder reads it, and the owner may let a
    // member open the file without handing the number over (Ahmed, Dec 23, 2026, F1).
    public const string PatientsPhone = "patients.phone";
    public const string MedicalInfoEdit = "medicalInfo.edit";
    public const string RecordsWrite = "records.write";
    public const string AccessLogView = "accessLog.view";
    public const string ChartView = "chart.view";
    public const string ChartEdit = "chart.edit";
    public const string PaymentsView = "payments.view";
    public const string PaymentsRecord = "payments.record";
    public const string PaymentsRefund = "payments.refund";
    public const string ExpensesView = "expenses.view";
    public const string ExpensesEdit = "expenses.edit";
    public const string ReportsBookings = "reports.bookings";
    public const string ReportsRevenue = "reports.revenue";
    public const string TeamView = "team.view";
    public const string TeamEdit = "team.edit";
    public const string ProceduresView = "procedures.view";
    public const string ProceduresEdit = "procedures.edit";
    public const string LabView = "lab.view";
    public const string LabEdit = "lab.edit";
    public const string InventoryView = "inventory.view";
    public const string InventoryEdit = "inventory.edit";

    // Closing the day's cash box: the money in the drawer counted against what the system expected.
    public const string FinanceCashClose = "finance.cashClose";
}

/// <summary>
/// Every permission there is, with what it guards and who has it by default. A permission is not a role: the four roles
/// stay as they are, and these sit on top of a membership, so one account can be a working doctor and the clinic's owner
/// at the same time. Ahmed, Dec 19, 2026: the owner sets what each member or each role sees and edits, today's rules stay
/// the default, and the server enforces it, not the screen.
/// </summary>
public static class PermissionCatalog
{
    private static readonly List<PermissionDefinition> Entries =
    [
        new(PermissionKeys.PatientsView, "patients", "عرض المرضى", "View patients",
            "فتح قائمة المرضى وملف المريض.", "Open the patient list and a patient's page.", true, true),
        // The number is its own key, not part of patients.view: the reminder is the only thing that needs it, so the
        // owner can keep the file open and the number away (Ahmed, Dec 23, 2026, F1). Both roles hold it by default and
        // the admin always does, so a clinic that never opens the permissions screen sees exactly what it sees today;
        // the server withholds the number itself, the screen does not hide it.
        new(PermissionKeys.PatientsPhone, "patients", "عرض رقم المريض", "View the patient's number",
            "عرض رقم هاتف المريض وزر تذكير واتساب.", "See the patient's phone number and the WhatsApp reminder button.", true, true),
        new(PermissionKeys.MedicalInfoEdit, "records", "تعديل البيانات الطبية", "Edit medical info",
            "حفظ فصيلة الدم والحساسية والحالات المزمنة في ملف المريض.", "Save blood type, allergies and chronic conditions on the patient's file.", true, true),
        new(PermissionKeys.RecordsWrite, "records", "كتابة سجل طبي", "Write record entries",
            "إضافة سجل في الملف الطبي وتعديله وحذفه وإرفاق ملف به.", "Add, edit and delete a medical record entry and attach a file to it.", true, false,
            // Writing in the medical file is the doctor's work and the clinic admin was never allowed it (Ahmed, Dec 13,
            // 2026), so this is the one key the admin floor does not carry. The owner grants it to a doctor and to nobody
            // else (Ahmed, Dec 19, 2026): reception never writes in the medical file.
            AdminHas: false,
            DoctorOnly: true),
        new(PermissionKeys.AccessLogView, "records", "سجل الاطلاع على الملف الطبي", "Read the access log",
            "عرض من فتح الملف الطبي ومتى.", "See who opened the medical file, and when.", false, false),
        new(PermissionKeys.ChartView, "chart", "عرض مخطط الأسنان", "View the dental chart",
            "فتح مخطط الأسنان.", "Open the dental chart.", true, true),
        // The chart is part of the patient's medical record, so recording a tooth is the doctor's own work, the same
        // shape as records.write above: reception never held it by intent and the clinic admin who is not a doctor was
        // never meant to (Ahmed, Dec 21, 2026). Opening the chart is untouched - chart.view above keeps its defaults.
        new(PermissionKeys.ChartEdit, "chart", "تعديل مخطط الأسنان", "Edit the dental chart",
            "تسجيل الأسنان والحالات عليها.", "Record teeth and their conditions.", true, false,
            AdminHas: false,
            DoctorOnly: true),
        new(PermissionKeys.PaymentsView, "payments", "عرض المدفوعات", "View payments",
            "فتح قائمة المدفوعات.", "Open the payments list.", true, true),
        new(PermissionKeys.PaymentsRecord, "payments", "تسجيل دفعة", "Record a payment",
            "تسجيل أن المريض دفع نقدًا أو عبر إنستاباي أو بمحفظة.", "Record that a patient paid, in cash, by InstaPay or by wallet.", true, true),
        new(PermissionKeys.PaymentsRefund, "payments", "رد مبلغ", "Refund a payment",
            "رد مبلغ إلى المريض.", "Give a patient money back.", false, false),
        new(PermissionKeys.ExpensesView, "expenses", "عرض المصاريف", "View expenses",
            "فتح المصاريف وتقرير الخارج من العيادة.", "Open the expenses and the money-out report.", false, false),
        new(PermissionKeys.ExpensesEdit, "expenses", "تسجيل مصروف", "Record an expense",
            "تسجيل مصروف وإلغاؤه.", "Record an expense, and void one.", false, false),
        new(PermissionKeys.ReportsBookings, "reports", "تقرير الحجوزات", "Bookings report",
            "فتح تقرير الحجوزات وتنزيله.", "Open and download the bookings report.", true, true),
        new(PermissionKeys.ReportsRevenue, "reports", "تقرير الإيراد", "Revenue report",
            "فتح تقرير الإيراد وتنزيله.", "Open and download the revenue report.", false, false),
        new(PermissionKeys.TeamView, "team", "عرض الفريق", "View the team",
            "فتح سجلات الموظفين والرواتب.", "Open the staff records and their salaries.", false, false),
        new(PermissionKeys.TeamEdit, "team", "إدارة الفريق", "Manage the team",
            "إضافة موظف وتعديله وإنهاء عمله وربط حسابه.", "Add a staff member, edit one, end one and link an account.", false, false),
        new(PermissionKeys.ProceduresView, "procedures", "عرض أسعار الإجراءات", "View procedure prices",
            "فتح قائمة أسعار الإجراءات.", "Open the procedure price list.", true, true),
        new(PermissionKeys.ProceduresEdit, "procedures", "تعديل أسعار الإجراءات", "Edit procedure prices",
            "إضافة إجراء وتعديل سعره وتعطيله.", "Add a procedure, change its price and switch it off.", false, false),
        // The lab's work is the doctor's own, and the shelf is the clinic's stock, so the defaults split them: a doctor
        // writes and follows his lab orders, and the stock is reception's. The money of either (recording an order's
        // cost, a purchase) stays with expenses.edit below. (The owner's decision, 29 Dec 2026: a doctor has lab orders
        // and no stock.)
        new(PermissionKeys.LabView, "lab", "عرض طلبات المعمل", "View lab orders",
            "فتح طلبات المعامل وحالة كل طلب.", "Open the lab orders and where each one stands.", true, true),
        new(PermissionKeys.LabEdit, "lab", "إدارة طلبات المعمل", "Manage lab orders",
            "كتابة طلب معمل وتعديله وتغيير حالته.", "Write a lab order, change it and move it along.", true, true),
        new(PermissionKeys.InventoryView, "inventory", "عرض المخزون", "View the stock",
            "فتح المخزون وحركته.", "Open the stock and its movements.", false, true),
        new(PermissionKeys.InventoryEdit, "inventory", "إدارة المخزون", "Manage the stock",
            "إضافة صنف وتعديله والصرف منه وتسجيل حركة.", "Add an item, change it, take from it and record a movement.", false, true),
        // Closing the day's cash box. Nobody holds it by default: the owner hands it to whoever counts the drawer, so a
        // receptionist can close a day without being made the clinic admin (Ahmed, Dec 22, 2026).
        new(PermissionKeys.FinanceCashClose, "finance", "إغلاق صندوق اليوم", "Close the cash box",
            "عدّ النقد في الدرج في نهاية اليوم وإغلاق الصندوق، ومقارنته بما توقعه النظام.",
            "Count the drawer at the end of the day, close it, and compare it with what the system expected.", false, false),
    ];

    public static IReadOnlyList<PermissionDefinition> All => Entries;

    public static PermissionDefinition? Find(string key) => Entries.FirstOrDefault(p => p.Key == key);

    public static bool IsKnown(string key) => Find(key) is not null;

    /// <summary>
    /// What a role holds before the clinic's owner changes anything. The admin flag is not a role and is not asked here:
    /// an admin holds every permission, always.
    /// </summary>
    public static bool DefaultFor(UserRole role, string key)
    {
        var definition = Find(key) ?? throw new ArgumentOutOfRangeException(nameof(key), key, "Unknown permission key.");
        return role switch
        {
            UserRole.Doctor => definition.DoctorDefault,
            UserRole.ClinicStaff => definition.StaffDefault,
            _ => false,
        };
    }

    /// <summary>The keys an admin holds whatever the matrix says: the floor he cannot lose.</summary>
    public static IReadOnlyList<string> AdminFloor() => Entries.Where(p => p.AdminHas).Select(p => p.Key).ToList();

    /// <summary>The keys a role holds by default, for the screen that shows what a role inherits.</summary>
    public static IReadOnlyList<string> DefaultsFor(UserRole role) =>
        Entries.Where(p => DefaultFor(role, p.Key)).Select(p => p.Key).ToList();
}
