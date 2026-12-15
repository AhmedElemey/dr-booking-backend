# dr-booking-backend

.NET 8 Web API for Dr booking, a dentist reservation platform. The MVP spec for all four Dr booking repos is in [docs/SPEC.md](docs/SPEC.md). This repo implements milestones M0 to M2: auth, catalog, schedule management, slots, appointments and notifications.

## Run locally

```bash
docker compose up -d          # Postgres on localhost:5432 (user/password postgres)
dotnet run --project src/Moonlight.Api
curl http://localhost:5267/health
```

In **Development** the API migrates the `moonlight` database on startup and seeds demo data (see below). Swagger UI is at `/swagger`, the raw document at `/swagger/v1/swagger.json`. Nothing is migrated or seeded in any other environment; production runs `dotnet ef database update` as an explicit CI/CD step.

### Demo data and accounts (Development only)

Everything logs in with phone OTP. In Development and Staging the fixed code **`123456`** is accepted (`Auth:FixedOtp`); the API refuses to start in Production if that setting is present, and in Production the code is simply rejected. The SMS sender is a stub: it writes the message to the log with the six-digit code masked to its last two digits (`123456` appears as `****56`), so the code cannot be read back from the log.

Every demo number below works in either form, the `+20…` international one or the 11-digit local one that starts with `0`; the API accepts both and stores the `+20…` form. Type one of those two: dropping the `+` from the international number leaves 12 digits, which is the mistake that has been costing login attempts.

| Role | Name | Phone | Notes |
|---|---|---|---|
| `PlatformAdmin` | `<clinic name> Admin` (Dr booking Admin by default) | `+201000000001` (`01000000001`) | admin endpoints |
| `ClinicStaff` | Mona Reception | `+201000000002` (`01000000002`) | Smile Care Clinic |
| `Doctor` | Dr. Amr Hassan | `+201000000011` (`01000000011`) | General Dentistry, slug `dr-amr-hassan` |
| `Doctor` | Dr. Sara Mahmoud | `+201000000012` (`01000000012`) | Orthodontics, slug `dr-sara-mahmoud` |
| `Doctor` | Dr. Youssef Nabil | `+201000000013` (`01000000013`) | Pediatric Dentistry, slug `dr-youssef-nabil` |
| `Patient` | any other Egyptian mobile | e.g. `01011112222` | created on first OTP login |

The seed creates the six specialties (also shipped by the migration), the demo clinic *Smile Care Clinic* in Cairo (`Africa/Cairo`), three published doctors with services, and 30-minute open slots (10:00-14:00 and 17:00-20:00, Saturday to Thursday) for the next 14 clinic-local days. Restarting the API tops the slots up again.

```bash
# log in as a patient
curl -X POST localhost:5267/api/v1/auth/otp/request -H 'content-type: application/json' -d '{"phone":"01011112222"}'
curl -X POST localhost:5267/api/v1/auth/otp/verify  -H 'content-type: application/json' -d '{"phone":"01011112222","code":"123456"}'
```

## Configuration

Environment variables use `__` for nesting (`Jwt__Key`).

| Setting | Default | Purpose |
|---|---|---|
| `ConnectionStrings__Default` | dev: local `moonlight` db | Npgsql connection string |
| `Jwt__Key` | dev key in `appsettings.Development.json` | HS256 signing key, at least 32 characters, **required** outside Development |
| `Console__Jwt__Key` | empty | signing key for the platform console, at least 32 characters and different from `Jwt__Key`; empty means the console is not served and no console token is ever accepted |
| `SuperAdmin__Email` | empty | the console's first admin address, used only while no platform admin has a password yet |
| `SuperAdmin__Password` | empty | the console's first admin password, hashed with PBKDF2-SHA256 when it is seeded; used only while no platform admin has a password yet |
| `Console__TokenMinutes` | 30 | console session length; there is no refresh token |
| `Console__SecretKey` | empty | encrypts the admins' authenticator secrets at rest, at least 32 characters and different from the two keys above; empty means the console is not served. Rotating it means every enrolled authenticator has to be set up again |
| `Booking__MaxUpcomingPerClinic` | 3 | upcoming Confirmed appointments one account may hold in one clinic, family members included (also max 1 per doctor per clinic-local day) |
| `Booking__MaxUpcomingPerAccount` | 6 | upcoming Confirmed appointments one account may hold across every clinic, family members included |
| `Booking__PatientCancelWindowHours` | 2 | patients may cancel / reschedule until this long before the visit |
| `Booking__MinLeadMinutes` | 60 | patients cannot book slots starting sooner than this |
| `RateLimits__OtpPerPhonePerMinute` / `PerHour`, `OtpPerIpPerHour` | 1 / 5 / 60 | OTP request limits. The two per-phone numbers are the real protection against a number being spammed; the per-IP one is only an abuse guard, kept loose because a waiting room, an office or a carrier's shared address is one IP for many patients |
| `RateLimits__ConsoleSignInPerIpPerHour` | 30 | console sign-in attempts from one IP per hour, across `/api/v1/console/session*` |
| `Sms__NotificationsEnabled` | false | SMS confirmations/reminders for patients without a device token (OTP SMS is always sent) |
| `Sms__Provider` | `Log` | only the logging stub exists until M6 |
| `Fcm__ServiceAccountJson` | empty | Firebase service account; empty means pushes are only logged |
| `Reminders__Enabled` / `IntervalMinutes` | true / 5 | reminder background service |
| `Storage__Path` | `uploads` | local disk for doctor photos (object storage lands in M6) |
| `Auth__FixedOtp` | dev: `123456` | development bypass, startup fails if set in Production |
| `ClinicConfig__Path` | auto | path of `clinic.config.json`; by default found next to the binaries (copied on build/publish), then the repo root |
| `Console__Url` | `console.url` in `clinic.config.json` | base URL of the super admin console; the runtime pull is off unless Url, ClinicId and ApiKey are all set |
| `Console__ClinicId` | `console.clinicId` in `clinic.config.json` | this clinic's id in the console |
| `Console__ApiKey` | empty | sent as `X-Clinic-Key`; keep it a secret, never put it in the config file |
| `Console__RefreshSeconds` | 300 | how often the console is pulled (at least 1) |
| `Payments__Provider` | `Mock` | `Mock` (backend-served checkout page) or `Paymob`; startup fails if Paymob is chosen without its keys. Outside Development, Mock is refused unless `Payments__AllowMock=true`: payments then answer 409 `PAYMENT_NOT_ALLOWED` ("not configured") |
| `Payments__AllowMock` | `false` | staging demos only: allows the unsigned Mock provider outside Development |
| `Payments__PublicBaseUrl` | empty | public URL of this API for checkout links; **required outside Development** (the request host is only used in Development) |
| `Storage__RecordsPath` | `private-records` | private folder of patient record attachments (never served statically; downloads are authorized endpoints) |
| `Storage__PublicBaseUrl` | empty | prefix of attachment URLs; empty gives relative paths |
| `Payments__ReturnUrlHosts__0..` | empty | web hosts a pay `returnUrl` may point to (the clinic website domain and the mobile app scheme from `clinic.config.json` are always allowed) |
| `Payments__Paymob__ApiKey`, `IntegrationId`, `IframeId`, `HmacSecret`, `BaseUrl` | empty (`BaseUrl` `https://accept.paymob.com`) | Paymob Accept credentials; **secrets, never commit** |
| `WhatsApp__Provider` | `Mock` | `Mock` (delivers nothing, masked log + outbox) or `Meta` (WhatsApp Cloud API); startup fails if Meta is chosen without its keys. Outside Development, Mock is refused unless `WhatsApp__AllowMock=true`: sends are then recorded `Failed` ("not configured") |
| `WhatsApp__AllowMock` | `false` | staging demos only |
| `WhatsApp__PhoneNumberId`, `WhatsApp__AccessToken` | empty | Meta Cloud API sender and token (**secret**) |
| `WhatsApp__ApiBaseUrl`, `LanguageCodeAr`, `LanguageCodeEn` | `https://graph.facebook.com/v21.0`, `ar`, `en` | Cloud API base and template language codes |
| `WhatsApp__Templates__confirmed`, `cancelled`, `reminder`, `waitlist`, `review`, `recall` | empty (built-in names such as `appointment_confirmed`) | approved template name per message kind; body parameters are `{{1}}` patient, `{{2}}` doctor, `{{3}}` date/time |
| `Video__Provider` | `Jitsi` | `Jitsi` or `Mock` |
| `Video__Jitsi__BaseUrl` | `https://meet.jit.si` | Jitsi server; rooms get unguessable names. **The public meet.jit.si is for demos only (no moderator role, no expiry): production needs a self-hosted Jitsi or JaaS.** The join link is only handed out inside the 15 min before to 30 min after window; JWT-based moderation (a signed token per join) is not built yet |
| `Jobs__Enabled` | `true` | runs the maintenance jobs (waiting-list expiry, review prompts, recall) in their own service, independent of `Reminders__Enabled` |
| `Jobs__ReviewPromptDelayMinutes` | 30 | delay after Completed before the "rate your visit" message |
| `Jobs__RecallHour` | 10 | clinic-local hour the daily recall runner starts |

### The console's first account, and its password

The console is the platform admin's only door: an email and a password, then a code from an authenticator. There is no
phone-code sign-in and no refresh token; a console session lasts `Console__TokenMinutes` (thirty minutes by default).

**The first account.** At startup, in every environment and not only where demo data is seeded, the API checks whether
any platform admin has a password. If none does, it takes `SuperAdmin__Email`, `SuperAdmin__Password` and
`SuperAdmin__Phone` and fills the account: an existing platform admin without a password gets the email and the
password, and when there is no platform admin at all the phone creates one. It never touches an account that already
has a password, so a password changed in the console survives every restart. A password shorter than twelve characters
is refused with a logged error rather than seeded.

**Changing the password.** `POST /api/v1/console/session/password`, with the console session token, answers `204`:

```json
{ "currentPassword": "what the account has now", "totpCode": "123456", "newPassword": "at least twelve characters" }
```

The current password must be right and the code must come from the authenticator (a recovery code is not accepted
here); a wrong current password counts against the account exactly as a wrong sign-in does, and a wrong code exactly as
a wrong code at sign-in. Sessions already open end by themselves within `Console__TokenMinutes`, because there is
nothing to refresh.

**When the password is lost.** There is no reset endpoint on purpose: an emailed reset link would be a second, weaker
door into every clinic's data. Recovery is done by whoever runs the database:

```sql
UPDATE users
SET password_hash = NULL, password_failed_attempts = 0, password_locked_until = NULL
WHERE email = 'admin@example.com';
```

The next start finds a platform admin with no password and seeds `SuperAdmin__Password` into it, and that password is
then changed from the console. The same idea applies to a lost authenticator: clearing `totp_secret`,
`totp_enabled_at`, `totp_last_step`, `totp_failed_attempts` and `totp_locked_until` on that row makes the next sign-in
enrol a new one, and the recovery codes are reissued with it.

**Limits.** `/api/v1/console/session*` is limited per IP (`RateLimits__ConsoleSignInPerIpPerHour`, 30 by default), on
top of the account locking itself after five wrong passwords or five wrong codes.

## Clinic config and features

Each clinic's identity lives in one file, [`clinic.config.json`](clinic.config.json) at the repo root (validated by [`clinic.config.schema.json`](clinic.config.schema.json), logo in `branding/`). The API loads it at startup and **refuses to start** with a message listing every problem if it is missing or invalid. It is copied next to the binaries on build and into the Docker image on publish. The same file is used by the website, mobile app and console repos.

It sets the clinic name (Arabic and English), tagline, colours, logo, support phone, app ids and the **default feature switches**. The clinic name replaces "Dr booking" everywhere users see it: the OTP SMS, the Swagger title and the dev admin account name. To rebrand a copy of this repo for a clinic, edit `clinic.config.json` and replace `branding/logo.svg`; no code changes.

Public endpoints (anonymous):

- `GET /api/v1/features` returns `{ features: { ... }, source, updatedAt }`, never cached (`Cache-Control: no-store`). `source` is `override` (the platform admin set switches for the clinic that was asked about), `console` (pulled live), `cache` (last copy of a console pull, used after a restart while the console is unreachable) or `defaults` (`clinic.config.json`). `?clinicId=` answers for that clinic; a signed-in patient gets the switches of the clinic that last saw them, because a patient's token carries no clinic and the deployment value would hide a switch their own clinic turned on.
- `GET /api/v1/branding` returns `{ slug, name, tagline, colors, supportPhone, logoUrl }`; `GET /api/v1/branding/logo` serves the logo file.

| Feature | When off |
|---|---|
| `mobileApp`, `website`, `englishLanguage` | reported to clients only; they hide or replace their UI |
| `guestBrowsing` | doctor search, profile and slots answer 401 to anonymous callers (specialties and cities stay public) |
| `patientSelfService` | patient cancel and reschedule answer 403 `FEATURE_DISABLED`; clinic staff can still cancel |
| `pushReminders` | confirmation and reminder pushes are skipped (a clinic cancellation is still pushed) |
| `smsNotifications` | when on, patients without a device token (or with pushes off) get SMS, in addition to `Sms__NotificationsEnabled` |
| `multiBranch` | admin cannot create a second clinic: 403 `FEATURE_DISABLED` (the first is allowed) |
| `holidayCalendar` | holiday endpoints 403; no slots are hidden, booking is never blocked, `closedDates` is empty |
| `workingHoursTemplates` | template CRUD and `slots/apply-template` 403 |
| `waitingList` | waiting-list endpoints 403; no waiting-list notifications |
| `familyAccounts` | `/me/family` 403; `familyMemberId` on booking is ignored |
| `whatsappOtp` | Login codes are sent by SMS (with it on, by WhatsApp, falling back to SMS if that fails) |
| `whatsappReminders` | `dashboard/messages` 403; nothing is sent over WhatsApp (the outbox still logs push and SMS) |
| `onlinePayments` | pay, payment and webhook endpoints 403; price fields stay in the DTOs |
| `insurance` | insurance endpoints 403; `insurance` on booking ignored; `insuranceProviders` is `[]` |
| `patientRecords` | patients and records endpoints 403 |
| `reviews` | review endpoints 403; `rating` is `null`, `canReview` false; no review prompt job |
| `promotions` | promotion and coupon endpoints 403; `couponCode` on booking ignored |
| `recallCampaigns` | campaign endpoints 403; the daily runner does nothing |
| `reports` | report endpoints 403 |
| `videoConsultation` | video endpoints 403; `mode` on booking ignored (always `InPerson`) |

A disabled feature returns `application/problem+json` with `code: "FEATURE_DISABLED"`, `feature: "<key>"` and a title localized by `Accept-Language`.

**Who signs in where.** A platform admin has no door through `/api/v1/auth`: the ordinary sign-in refuses that role whatever code it was given, and a refresh token for it is refused with its whole family revoked. `/api/v1/admin` answers to a console session only: the admin's email and password first, then a code from the authenticator, which is enrolled through a QR on the first sign-in and has recovery codes shown once. No phone code opens the console, so nothing about it depends on an SMS provider being configured. Wrong passwords and wrong authenticator codes both count against the account and lock it for a while. The first admin is seeded from `SuperAdmin__Email` and `SuperAdmin__Password` while no platform admin has a password yet; after that, the password changed in the console is the one that counts.

**Console pull.** When `Console__Url`, `Console__ClinicId` and `Console__ApiKey` are all set, a background service calls `GET {Url}/api/v1/clinics/{clinicId}/runtime-config` (header `X-Clinic-Key`) every `Console__RefreshSeconds` and expects `{ "features": { ... }, "updatedAt": "..." }`. Unknown keys are ignored and missing keys take the `clinic.config.json` default. Each good response is saved in the single-row `feature_state` table, so a restart while the console is down keeps the last switches. A failing console (timeout, error status, bad JSON) is logged and never affects the API: the previous switches stay in force. This build's console does not serve that route yet, so the pull stays off.

**A stack with the pull unconfigured** (any of the three settings missing) is a deliberate state, and the test stack is left that way: the deployment-wide switches are the `feature_state` row when one exists, otherwise `clinic.config.json`, and they do not change between restarts. Per-clinic overrides live in the database (`clinic_feature_overrides`) and are loaded at startup. A signed-in patient's `/api/v1/features` answer follows the clinic of their latest appointment by slot date (`PatientClinic.OfAsync`), falling back to the clinic of their latest record entry, so a new booking at another clinic changes what that patient's app shows.

## Phase 2 features

The 13 Phase 2 features are specified in [docs/FEATURES-PHASE2.md](docs/FEATURES-PHASE2.md) (shared API contract; the "Deviations and notes" section at its end lists where this backend differs or clarifies). All are off by default and every endpoint is gated with `[RequireFeature]`; feature-only booking fields are ignored while a feature is off.

**Providers.** Each external integration is an interface with a config-selected implementation (typed `HttpClient`, no secrets in the repo, unknown or incomplete settings fail at startup):

| Interface | Implementations | Selected by |
|---|---|---|
| `IPaymentProvider` | `Mock`, `Paymob` | `Payments__Provider` |
| `IWhatsAppSender` | `Mock`, `Meta` | `WhatsApp__Provider` |
| `IVideoProvider` | `Jitsi`, `Mock` | `Video__Provider` |

*Paymob setup.* In the Paymob dashboard set the transaction **processed callback** to `https://<api>/api/v1/payments/webhook/paymob` (signed with HMAC-SHA512 over the documented 20 fields, sent as the `hmac` query parameter; wrong or missing signatures answer 401) and the transaction **response callback** to `https://<api>/api/v1/payments/return` (redirects the browser to the `returnUrl` given to `POST /appointments/{id}/pay`, adding `paymentId` and `status`). Webhooks are idempotent: a replay or a late failure never changes a Paid or Refunded payment. Cancelling a paid appointment refunds through `void_refund/refund`.

*WhatsApp (Meta).* Create and approve one template per message kind (see the `WhatsApp__Templates__*` keys); the sender posts `type: template` messages to `{ApiBaseUrl}/{PhoneNumberId}/messages`. Every outbound message (push, SMS, WhatsApp) is written to the `outbound_messages` outbox, shown at `GET /api/v1/dashboard/messages`.

*Background jobs* (own service, same interval `Reminders__IntervalMinutes`, switch `Jobs__Enabled`): waiting-list expiry, review prompts (once, `Jobs__ReviewPromptDelayMinutes` after Completed) and the daily recall runner (`Jobs__RecallHour` clinic time). All claim their work with atomic conditional updates, so several API instances never double-send.

*Egyptian holidays.* `POST /dashboard/holidays/import-egypt` uses a built-in table: fixed-date holidays are computed for any year; moveable ones (Islamic, Sham El-Nessim) are bundled for 2026-2028 only. **The moveable dates are estimates** (they depend on moon sighting and government announcements); clinics should review the imported rows and add or delete days manually.

*Records attachments.* Files go through the storage abstraction under `records/` and are served from the public `/uploads` path by an unguessable file name. Treat the link as a bearer secret and keep `Storage__Path` private-bucket-backed when object storage arrives (M6); do not rely on it for strong confidentiality yet.

## Test

```bash
dotnet test
```

Integration tests start a throwaway Postgres with Testcontainers (needs Docker). To use an existing server instead, set `TEST_DATABASE_URL` to an Npgsql connection string, for example `Host=localhost;Port=5432;Database=postgres;Username=postgres;Password=postgres`. Every test class then creates, migrates and drops its own database, so classes never collide. CI does this with a Postgres service container.

CI (`.github/workflows/ci.yml`) runs restore, `dotnet tool restore`, `dotnet format --verify-no-changes`, `dotnet build -warnaserror`, `dotnet test`, exports `openapi.json` with the Swashbuckle CLI and uploads it as the `openapi` artifact, and builds the Docker image on `main`.

## Migrations

```bash
dotnet tool restore
ASPNETCORE_ENVIRONMENT=Staging ConnectionStrings__Default="Host=localhost;Database=moonlight_design;Username=postgres;Password=postgres" \
Jwt__Key=design-time-key-design-time-key-design-time dotnet ef migrations add Name --project src/Moonlight.Api --output-dir Infrastructure/Migrations
```

Use a non-Development environment so the app does not migrate and seed while the tool loads it. The `SlotOverlapConstraint` migration creates `btree_gist` and the `no_overlapping_slots` exclusion constraint with raw SQL.

## Layout

- `src/Moonlight.Api` — the API: `Features/` (Auth, Me, Catalog, Appointments, Dashboard, Admin, Notifications, Flags for features and the console pull, Branding, plus one folder per Phase 2 feature: Holidays, Templates, WaitingList, Family, Payments, Insurance, Records, Reviews, Promotions, Recall, Reports, Video), `Domain/` (entities, `SlotGenerator`, `AppointmentRules`), `Infrastructure/` (DbContext, migrations, JWT, SMS, FCM, WhatsApp, Payments, Video, storage, dev seed), `Common/` (problem details, paging, rate limiting, clinic config)
- `tests/Moonlight.Tests` — unit tests (slot generator, transition rules, phone parsing) and integration tests against Postgres

See [DEPLOYMENT.md](DEPLOYMENT.md) for production steps, including the required Render forwarding settings.
