using Moonlight.Api.Common;

namespace Moonlight.Api.Features.Flags;

public static class FeatureKeys
{
    public const string MobileApp = "mobileApp";
    public const string Website = "website";
    public const string GuestBrowsing = "guestBrowsing";
    public const string PatientSelfService = "patientSelfService";
    public const string PushReminders = "pushReminders";
    public const string SmsNotifications = "smsNotifications";
    public const string EnglishLanguage = "englishLanguage";
    public const string MultiBranch = "multiBranch";
    public const string VideoConsultation = "videoConsultation";
    public const string WaitingList = "waitingList";
    public const string FamilyAccounts = "familyAccounts";
    public const string WhatsappReminders = "whatsappReminders";
    public const string WhatsappOtp = "whatsappOtp";
    public const string OnlinePayments = "onlinePayments";
    public const string Insurance = "insurance";
    public const string HolidayCalendar = "holidayCalendar";
    public const string WorkingHoursTemplates = "workingHoursTemplates";
    public const string PatientRecords = "patientRecords";
    public const string Reviews = "reviews";

    // The patient's own list of doctors (F9). On for the whole platform (Ahmed, Dec 23, 2026); a clinic may still turn it
    // off, which stops new saves of its doctors and leaves the patient's list and removal working.
    public const string FavoriteDoctors = "favoriteDoctors";
    // «كيف عرفت بنا» at booking, and the report that counts the answers (F10). Off unless the clinic asks for it: while
    // it is off the pickers stay hidden and an answer that still arrives is dropped, never refused, because a booking
    // must not fail over an optional question.
    public const string ReferralSource = "referralSource";
    public const string Promotions = "promotions";
    public const string RecallCampaigns = "recallCampaigns";
    public const string Reports = "reports";
    public const string LiveQueue = "liveQueue";
    public const string ManualReview = "manualReview";
    public const string PublicPrices = "publicPrices";
    public const string TeamManagement = "teamManagement";

    // A doctor's own days away from the clinic: the switch is off unless the clinic keeps them in the dashboard.
    public const string DoctorLeave = "doctorLeave";

    // The clinic's own list of patients it takes no new bookings from. Off unless the clinic asks for it: while it is off
    // nothing is blocked, the block screens and endpoints answer FEATURE_DISABLED, and booking works for everyone
    // (Ahmed, Dec 21, 2026). The console opens it, like teamManagement.
    public const string PatientBlock = "patientBlock";

    // The clinic's own no-show rule: how many no-shows inside a window put a patient on the red list, and whether the
    // rule blocks the account by itself when the count reaches the limit (Ahmed, Dec 21, 2026). Off unless the clinic
    // asks for it; the console opens it, like patientBlock.
    public const string NoShowRule = "noShowRule";
    // Part of a desk payment refunded without reversing the whole payment (Ahmed, Dec 21, 2026). Off unless the clinic
    // asks for it: while it is off the refund endpoint answers FEATURE_DISABLED and the whole refund works as it did.
    public const string PartialRefund = "partialRefund";

    // A visit can say when the patient comes back: the doctor's follow-up, a clinic-local due date the desk and the
    // patient both read (F4, Ahmed, Dec 23, 2026). Off unless the clinic asks for it: while it is off a complete call
    // that carries a follow-up answers FEATURE_DISABLED and a complete call without one works exactly as it did.
    public const string FollowUpVisits = "followUpVisits";

    // A receipt for a patient's payment: the clinic, the patient, the amount and the way it came in, what it was for,
    // and what is left. One endpoint answers it in both languages, so the print and any later app view read the same
    // numbers (F5, Dec 22, 2026). Off unless the clinic asks for it: while it is off the receipt route answers
    // FEATURE_DISABLED and the payments screen works as it did.
    public const string PaymentReceipts = "paymentReceipts";

    // Patient reports about a clinic. Off unless the clinic asks for it: while it is off the site and the app show no
    // report link and the POST answers FEATURE_DISABLED, and the reports already sent stay readable in the console. The
    // console opens it, and only the console: a report is read by the platform, never by the clinic it is about
    // (Ahmed, Dec 21, 2026).
    public const string ClinicReports = "clinicReports";
    // The doctor's papers: his syndicate number and card photo, reviewed by the console, and the badge the public site
    // and the app show while they hold. Off unless the clinic asks for it, and the console opens it (Ahmed, Dec 21, 2026).
    public const string DoctorVerification = "doctorVerification";

    // The clinic's own patient list: people it wrote down (an uploaded file, later by hand) next to the patients it has
    // seen. Off unless the clinic asks for it; the roster never opens a medical file (Ahmed, Dec 22, 2026).
    public const string PatientImport = "patientImport";

    // Dental labs: the work a clinic sends out. Off unless the clinic asks for it.
    public const string LabOrders = "labOrders";

    // A doctor's own Google Calendar (Ahmed, Dec 22, 2026): one direction, us to his calendar, and the event never names
    // the patient or the reason. Off unless the clinic asks for it, and it needs the deployment's Google OAuth client.
    public const string DoctorCalendarSync = "doctorCalendarSync";

    // What the clinic keeps on the shelf. Off unless the clinic asks for it.
    public const string Inventory = "inventory";

    // The dental parts of the clinic, each switched on by its owner: the chart, the treatment plan and its installments
    // (Ahmed, Dec 19, 2026). A clinic that does not do dental work leaves them off.
    public const string DentalPlans = "dentalPlans";
    public const string DentalInstallments = "dentalInstallments";
    // The clinic admin's discount on a treatment plan, capped by the clinic's own percentage. Off unless the clinic asks.
    public const string TreatmentPlanDiscount = "treatmentPlanDiscount";
    // The dental chart is the clinic's own part of patientRecords: the clinic opens and closes it for itself.
    public const string DentalChart = "dentalChart";

    // Closing the day's cash box: the drawer counted against what the system expected. Off unless the clinic asks for it;
    // while it is off the screen is hidden and the endpoints answer FEATURE_DISABLED (Ahmed, Dec 22, 2026).
    public const string CashClose = "cashClose";
    // The doctor's own prescription templates: the drug lines he repeats, saved so one tap adds them to a prescription.
    // Off unless the clinic asks for it: while it is off the screen is hidden and the endpoints answer FEATURE_DISABLED
    // (Ahmed, Dec 22, 2026).
    public const string PrescriptionTemplates = "prescriptionTemplates";

    // The clinic's own money: expenses and the money-out view. A clinic's books are its own, so this is not a platform key.
    public const string ClinicFinance = "clinicFinance";

    // The clinic's own permissions: what each role and each member may see and do. Off by default, and while it is off the
    // built-in defaults stand, so a clinic that never turns it on runs on exactly the rules it had.
    public const string CustomPermissions = "customPermissions";

    // The clinic's printed link and its QR: a card on the clinic's own page that copies the link and downloads the code
    // for printing. Off until the real website domain is live, because a code printed against a test domain is wasted
    // paper on a clinic's wall (Ahmed, Dec 22, 2026).
    public const string ClinicQrCode = "clinicQrCode";

    // «سجّل عيادتك»: the public form that asks the platform to open a clinic. A platform key, because the form belongs to
    // the platform's own site and app and not to any clinic; off until the owner turns it on (CS1, issue #290).
    public const string ClinicSignup = "clinicSignup";

    // Platform keys answer for the whole deployment: a clinic override cannot change them. The family list belongs to
    // the patient's account, so it is a platform key; booking for a family member still uses the booking clinic's value.
    // onlinePayments is a platform key because a single Paymob account cannot sit behind several clinics: it is one
    // switch for the whole deployment, never a clinic's own.
    public static readonly IReadOnlyList<string> Platform =
    [
        MobileApp,
        Website,
        GuestBrowsing,
        EnglishLanguage,
        WhatsappOtp,
        FamilyAccounts,
        OnlinePayments,
        ClinicSignup,
    ];

    // Kept off whatever any source says: no default, no console value and no clinic override can turn these on. Online
    // payment needs a Paymob account per clinic, so it stays off until that exists. Cash recording, the payments list and
    // a cash refund do not depend on the key and keep working.
    public static readonly IReadOnlyList<string> ForcedOff =
    [
        OnlinePayments,
    ];

    public static readonly IReadOnlyList<string> All =
    [MobileApp,
        Website,
        GuestBrowsing,
        PatientSelfService,
        PushReminders,
        SmsNotifications,
        EnglishLanguage,
        MultiBranch,
        VideoConsultation,
        WaitingList,
        FamilyAccounts,
        WhatsappReminders,
        WhatsappOtp,
        OnlinePayments,
        Insurance,
        HolidayCalendar,
        WorkingHoursTemplates,
        PatientRecords,
        Reviews,
        FavoriteDoctors,
        ReferralSource,
        Promotions,
        RecallCampaigns,
        Reports,
        LiveQueue,
        ManualReview,
        PublicPrices,
        TeamManagement,
        PatientBlock,
        ClinicReports,
        DoctorLeave,
        NoShowRule,
        FollowUpVisits,
        PartialRefund,
        PaymentReceipts,
        DoctorVerification,
        ClinicFinance,
        CustomPermissions,
        LabOrders,
        PatientImport,
        Inventory,
        DentalPlans,
        DentalInstallments,
        TreatmentPlanDiscount,
        DentalChart,
        CashClose,
        ClinicQrCode,
        PrescriptionTemplates,
        DoctorCalendarSync,
        ClinicSignup,
    ];
}

public static class FeatureSources
{
    // Kept for tests only: the host has no console pull any more, so a running server reports defaults or override.
    public const string Console = "console";
    public const string Defaults = "defaults";

    /// <summary>A per-clinic override from the platform admin is in force for the clinic that was asked about.</summary>
    public const string Override = "override";
}

/// <summary>The switches in effect, where they came from, and when the running server read them.</summary>
/// <param name="Features">Every known key with its deployment-wide value (clinic.config.json).</param>
/// <param name="Source">The deployment-wide source: <c>defaults</c> for the clinic.config.json file. A running host reports nothing else.</param>
/// <param name="UpdatedAt">When this server process started, not when a switch last changed: it moves on every restart and deploy, and a switch that changes under a running server does not move it. A clinic's switch changes are in the console audit log (<c>feature.changed</c>).</param>
public sealed record FeatureSnapshot(IReadOnlyDictionary<string, bool> Features, string Source, DateTime UpdatedAt);

/// <summary>
/// The feature switches in effect right now: the clinic.config.json defaults, with the platform admin's per-clinic
/// overrides on top for the clinic of the request (table clinic_feature_overrides). Nothing is pulled from the console
/// while the host runs, so the defaults stand for the life of the process. Thread-safe; readers always see a complete
/// snapshot.
/// </summary>
public sealed class FeatureService
{
    private readonly IReadOnlyDictionary<string, bool> _defaults;
    private readonly ClinicFeatureOverrides? _overrides;
    private readonly AsyncLocal<Guid?> _clinic = new();
    private volatile FeatureSnapshot _current;

    public FeatureService(ClinicConfig config, TimeProvider clock, ClinicFeatureOverrides? overrides = null)
    {
        _overrides = overrides;
        _defaults = Normalize(null, config.Features);
        _current = new FeatureSnapshot(_defaults, FeatureSources.Defaults, clock.GetUtcNow().UtcDateTime);
    }

    public FeatureSnapshot Current => _current;

    /// <summary>
    /// The switch for the clinic of this request: the clinic set with <see cref="UseClinic"/> (staff and doctor tokens, or the clinic
    /// of the slot or doctor being read), else the only clinic of a single-clinic deployment, else the deployment-wide value.
    /// </summary>
    public bool IsEnabled(string key)
    {
        if (_overrides is not null && (_clinic.Value ?? _overrides.SoleClinicId) is { } clinicId)
        {
            if (_overrides.Get(clinicId, key) is { } over)
            {
                return over;
            }
        }

        return IsGlobalEnabled(key);
    }

    /// <summary>
    /// The <c>source</c> to report for a clinic: <c>override</c> when the platform admin set any switch for it, else
    /// <c>defaults</c> (the clinic.config.json platform default).
    /// </summary>
    public string SourceFor(Guid? clinicId)
    {
        var id = clinicId ?? _clinic.Value ?? _overrides?.SoleClinicId;
        return id is { } clinic && _overrides?.HasAny(clinic) == true ? FeatureSources.Override : _current.Source;
    }

    // A forced-off key answers false whatever the defaults or a clinic override say.
    private bool IsGlobalEnabled(string key) =>
        !FeatureKeys.ForcedOff.Contains(key) && _current.Features.TryGetValue(key, out var on) && on;

    /// <summary>The platform admin's per-clinic override wins over the deployment-wide value.</summary>
    public bool IsEnabled(string key, Guid clinicId) => _overrides?.Get(clinicId, key) ?? IsGlobalEnabled(key);

    /// <summary>Makes every <see cref="IsEnabled(string)"/> call in this async flow answer for one clinic until the scope is disposed.</summary>
    public IDisposable UseClinic(Guid? clinicId)
    {
        var previous = _clinic.Value;
        _clinic.Value = clinicId;
        return new Scope(() => _clinic.Value = previous);
    }

    /// <summary>All switches as one clinic sees them (the override wins); with no clinic, the only clinic of a single-clinic deployment.</summary>
    public IReadOnlyDictionary<string, bool> EffectiveFor(Guid? clinicId)
    {
        var id = clinicId ?? _clinic.Value ?? _overrides?.SoleClinicId;
        return FeatureKeys.All.ToDictionary(k => k, k => id is { } c ? IsEnabled(k, c) : IsGlobalEnabled(k));
    }

    private sealed class Scope(Action onDispose) : IDisposable
    {
        public void Dispose() => onDispose();
    }

    /// <summary>Known keys only; keys missing from <paramref name="incoming"/> take the clinic.config.json default.</summary>
    public IReadOnlyDictionary<string, bool> Merge(IReadOnlyDictionary<string, bool>? incoming) => Normalize(incoming, _defaults);

    /// <summary>
    /// Replaces the deployment-wide switches and the time they are reported as read. Tests use it to turn a feature on;
    /// the host itself never calls it, so the clinic.config.json defaults stand for the life of the process.
    /// </summary>
    public void Apply(IReadOnlyDictionary<string, bool>? features, string source, DateTime updatedAt) =>
        _current = new FeatureSnapshot(Merge(features), source, updatedAt);

    /// <summary>Throws FEATURE_DISABLED (403) when the feature is off.</summary>
    public void Require(string key)
    {
        if (!IsEnabled(key))
        {
            throw ApiException.FeatureDisabled(key);
        }
    }

    /// <summary>Throws FEATURE_DISABLED (403) when the feature is off for this clinic.</summary>
    public void Require(string key, Guid clinicId)
    {
        if (!IsEnabled(key, clinicId))
        {
            throw ApiException.FeatureDisabled(key);
        }
    }

    private static IReadOnlyDictionary<string, bool> Normalize(IReadOnlyDictionary<string, bool>? incoming, IReadOnlyDictionary<string, bool> fallback)
    {
        var result = new Dictionary<string, bool>();
        foreach (var key in FeatureKeys.All)
        {
            result[key] = !FeatureKeys.ForcedOff.Contains(key)
                && (incoming is not null && incoming.TryGetValue(key, out var on) ? on : fallback.GetValueOrDefault(key));
        }

        return result;
    }
}
