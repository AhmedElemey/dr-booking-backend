namespace Moonlight.Api.Common;

public sealed class BookingOptions
{
    public const string Section = "Booking";

    // Per account, family members included: three upcoming visits in one clinic, six across the platform.
    public int MaxUpcomingPerClinic { get; set; } = 3;

    public int MaxUpcomingPerAccount { get; set; } = 6;

    public int PatientCancelWindowHours { get; set; } = 2;

    public int MinLeadMinutes { get; set; } = 60;
}

public sealed class JwtOptions
{
    public const string Section = "Jwt";

    public string Key { get; set; } = "";

    public string Issuer { get; set; } = "moonlight";

    public string Audience { get; set; } = "moonlight";

    public int AccessTokenMinutes { get; set; } = 15;

    public int RefreshTokenDays { get; set; } = 30;
}

public sealed class AuthOptions
{
    public const string Section = "Auth";

    // Development / staging only. Startup fails when this is set in Production.
    public string? FixedOtp { get; set; }

    /// <summary>
    /// Returns the login code in the OTP request response as <c>devOtp</c>, so a test phone can sign in before a real
    /// SMS provider is wired. Development and staging only: startup fails when this is on in Production.
    /// </summary>
    public bool ShowOtpInResponse { get; set; }

    /// <summary>
    /// The staff numbers that may still see their login code in the response. A number holding a staff, doctor, clinic
    /// admin or platform admin role is refused the code otherwise, because that code opens a clinic. Empty (the default)
    /// means no staff number sees it. Patient numbers are unaffected: they get the code whenever the switch above is on.
    /// </summary>
    public string[] ShowOtpStaffPhones { get; set; } = [];
}

public sealed class ConsoleOptions
{
    public const string Section = "Console";

    /// <summary>The authentication scheme a console session is read with. It has its own key: no fallback to Jwt:Key.</summary>
    public const string Scheme = "Console";

    /// <summary>
    /// The shortest key the console accepts. A key shorter than this is treated as no key at all: the console's routes
    /// are not served, rather than served under something that can be guessed.
    /// </summary>
    public const int MinimumKeyLength = 32;

    /// <summary>
    /// The shortest console password. A console session reaches every clinic's data, so the length is a policy rather
    /// than a convention: the bootstrap and the change-password route both refuse anything shorter.
    /// </summary>
    public const int MinimumPasswordLength = 12;

    // Console:Jwt:Key (Console__Jwt__Key). Without this key the console routes are not served at all, rather than
    // signing sessions with the API's key.
    public string JwtKey { get; set; } = "";

    // Console:SecretKey (Console__SecretKey). Encrypts the authenticator secrets at rest, so rotating the session key
    // does not lock every enrolled admin out of the console. Both keys have to be set before the console is served.
    public string SecretKey { get; set; } = "";

    public string Issuer { get; set; } = "dr-booking-console";

    public string Audience { get; set; } = "dr-booking-console";

    // Short by design: a console session has no refresh token, so it ends and the admin signs in again.
    public int TokenMinutes { get; set; } = 30;

    // How long the sign-in challenge, the QR and the enrolment may take between the code and the authenticator.
    public int ChallengeMinutes { get; set; } = 5;

    // Enrolment is not a code entry: installing the app, scanning the QR and typing the first code is minutes of work,
    // so a challenge minted for an account that still has to enrol gets its own, longer window. Verification keeps the
    // short one.
    public int EnrolmentChallengeMinutes { get; set; } = 30;

    public int MaxTotpAttempts { get; set; } = 5;

    // Wrong passwords lock the account the same way wrong authenticator codes do.
    public int MaxPasswordAttempts { get; set; } = 5;

    public int LockoutMinutes { get; set; } = 15;

    public int RecoveryCodeCount { get; set; } = 10;

    public bool IsConfigured => (JwtKey ?? "").Trim().Length >= MinimumKeyLength
        && (SecretKey ?? "").Trim().Length >= MinimumKeyLength;
}

public sealed class RateLimitOptions
{
    public const string Section = "RateLimits";

    public int OtpPerPhonePerMinute { get; set; } = 1;

    public int OtpPerPhonePerHour { get; set; } = 5;

    // The per-phone limits above are what protects a number from being spammed. The per-IP limit is only an abuse
    // guard: a clinic waiting room, an office or a family on one router all share one address, and mobile carriers in
    // Egypt put many subscribers behind the same one, so a tight per-IP cap locks out patients who each asked once.
    // 60 an hour still stops a single address from working through the numbers in bulk, while a waiting room or a
    // carrier's shared address is nowhere near it.
    public int OtpPerIpPerHour { get; set; } = 60;

    // Verifying a code is unauthenticated and touches the database, and a wrong code costs nothing to send. Five wrong
    // tries retire the code, so the code itself is safe; these keep one phone, or one address, from working through
    // codes in bulk. They are separate from the request limits above: asking for a code must not spend the budget for
    // checking one.
    public int OtpVerifyPerPhonePerMinute { get; set; } = 10;

    public int OtpVerifyPerIpPerHour { get; set; } = 60;

    // The console's sign-in is a password plus an authenticator code, and the account locks itself after a few wrong
    // attempts. The per-IP limit is what stops one address from working through many accounts.
    public int ConsoleSignInPerIpPerHour { get; set; } = 30;

    // The ceiling for the whole platform per UTC day, whatever the phone or address. Per-phone and per-IP limits stop one
    // source; this bounds the day if a real SMS or WhatsApp provider is switched on. 0 turns the ceiling off.
    public int OtpDailyTotal { get; set; } = 2000;

    // The public "register your clinic" form. The per-phone limits are the anti-spam guard: one request a minute and three
    // an hour per number, and one request under review per number. The address limit is only a ceiling on bulk work
    // through one connection, and it is loose on purpose: the website calls this API from its own server, so every
    // visitor can arrive from one address, and a tight cap there would lock out real doctors (CS1, issue #290).
    public int ClinicSignupPerPhonePerMinute { get; set; } = 1;

    public int ClinicSignupPerPhonePerHour { get; set; } = 3;

    public int ClinicSignupPerIpPerHour { get; set; } = 200;
}

public sealed class SmsOptions
{
    public const string Section = "Sms";

    // "Log" is the stub that writes the message to the log; a real provider lands with M6.
    public string Provider { get; set; } = "Log";

    // Confirmations / reminders by SMS for patients without a device token. OTP delivery is independent of this.
    public bool NotificationsEnabled { get; set; }
}

public sealed class FcmOptions
{
    public const string Section = "Fcm";

    public string? ServiceAccountJson { get; set; }
}

public sealed class NotificationsOptions
{
    public const string Section = "Notifications";

    // A person keeps the phones they actually use. Every registration beyond the cap drops the oldest device, so a
    // reinstall or a lost phone never leaves a token behind that keeps receiving the account's notifications.
    public int MaxDevicesPerAccount { get; set; } = 5;
}

public sealed class StorageOptions
{
    public const string Section = "Storage";

    public string Path { get; set; } = "uploads";

    public string RequestPath { get; set; } = "/uploads";

    // Private folder for patient record attachments. Never served as static files; only through the authorized endpoints.
    public string RecordsPath { get; set; } = "private-records";

    // Patient record attachments in a private S3-compatible bucket. Leave all four empty to keep them on local disk
    // (development and the hosted demo); set all four to use the bucket. Region defaults to "auto" (Cloudflare R2).
    public string RecordsBucket { get; set; } = "";

    public string RecordsEndpoint { get; set; } = "";

    public string RecordsAccessKeyId { get; set; } = "";

    public string RecordsSecretAccessKey { get; set; } = "";

    public string RecordsRegion { get; set; } = "auto";

    // A doctor's syndicate card lives in a folder of the patient-files bucket above: no bucket of its own and no second
    // key (Ahmed, Dec 21, 2026). The folder name is configuration so a deployment can move it without a code change.
    public string VerificationFolder { get; set; } = "doctor-verification";

    // Doctor photos in an S3-compatible bucket, streamed back through the API. Leave all four empty to keep them on local
    // disk, which is wiped on every deploy; set all four to use the bucket. Region defaults to "auto" (Cloudflare R2).
    public string PhotosBucket { get; set; } = "";

    public string PhotosEndpoint { get; set; } = "";

    public string PhotosAccessKeyId { get; set; } = "";

    public string PhotosSecretAccessKey { get; set; } = "";

    public string PhotosRegion { get; set; } = "auto";

    // Public base URL of this API, prefixed to attachment links. Empty: links are relative paths (the Host header is never trusted).
    public string PublicBaseUrl { get; set; } = "";
}

public sealed class RemindersOptions
{
    public const string Section = "Reminders";

    public bool Enabled { get; set; } = true;

    public int IntervalMinutes { get; set; } = 5;
}

public sealed class PaymobOptions
{
    public string BaseUrl { get; set; } = "https://accept.paymob.com";

    public string ApiKey { get; set; } = "";

    public string IntegrationId { get; set; } = "";

    public string IframeId { get; set; } = "";

    // Used to verify transaction callbacks (HMAC-SHA512). Never commit it; set Payments__Paymob__HmacSecret.
    public string HmacSecret { get; set; } = "";
}

public sealed class PaymentsOptions
{
    public const string Section = "Payments";

    // "Mock" (default; a backend-served checkout page) or "Paymob". Outside Development the Mock provider is only usable
    // when AllowMock is true; otherwise online payments answer 409 PAYMENT_NOT_ALLOWED ("not configured").
    public string Provider { get; set; } = "Mock";

    // Staging demos only: lets the unsigned Mock provider run outside Development. Never set it in production.
    public bool AllowMock { get; set; }

    // Public base URL of this API, used to build checkout links. Required outside Development (Mock only falls back to the request host in Development).
    public string PublicBaseUrl { get; set; } = "";

    // Hosts a returnUrl may point to (in addition to the clinic website domain and the mobile app scheme).
    public string[] ReturnUrlHosts { get; set; } = [];

    public PaymobOptions Paymob { get; set; } = new();
}

public sealed class WhatsAppOptions
{
    public const string Section = "WhatsApp";

    // "Mock" (default; delivers nothing) or "Meta" (WhatsApp Cloud API). Outside Development the Mock sender is only usable
    // when AllowMock is true; otherwise every WhatsApp message is recorded in the outbox as Failed ("not configured").
    public string Provider { get; set; } = "Mock";

    // Staging demos only: lets the Mock sender run outside Development.
    public bool AllowMock { get; set; }

    public string ApiBaseUrl { get; set; } = "https://graph.facebook.com/v21.0";

    public string PhoneNumberId { get; set; } = "";

    public string AccessToken { get; set; } = "";

    // Meta language codes of the approved templates.
    public string LanguageCodeAr { get; set; } = "ar";

    public string LanguageCodeEn { get; set; } = "en";

    // Approved template name per message kind (keys confirmed, cancelled, reminder, waitlist, review, recall; empty keeps the built-in default name).
    public Dictionary<string, string> Templates { get; set; } = [];

    // Approved authentication template for login codes, used only while the whatsappOtp feature is on. Its single body parameter is the code.
    public string OtpTemplate { get; set; } = "otp_code";
}

public sealed class JitsiOptions
{
    // The public meet.jit.si server is for demos only: rooms have no moderator role and no expiry. Production needs a
    // self-hosted Jitsi server (with JWT auth) or JaaS; set Video:Jitsi:BaseUrl to it.
    public string BaseUrl { get; set; } = "https://meet.jit.si";
}

public sealed class VideoOptions
{
    public const string Section = "Video";

    // "Jitsi" (default) or "Mock".
    public string Provider { get; set; } = "Jitsi";

    public JitsiOptions Jitsi { get; set; } = new();
}

public sealed class BackgroundJobsOptions
{
    public const string Section = "Jobs";

    // The "rate your visit" prompt goes out this long after an appointment is marked Completed.
    public int ReviewPromptDelayMinutes { get; set; } = 30;

    // Recurring recall campaigns run once a day at this clinic-local hour.
    public int RecallHour { get; set; } = 10;

    // Runs waiting-list expiry, review prompts and recurring recall independently of Reminders:Enabled.
    public bool Enabled { get; set; } = true;
}
