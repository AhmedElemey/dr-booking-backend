using System.Text.Json;

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Dashboard;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Calendar;

/// <summary>What the doctor's account page shows about his calendar. There is no token field here, and there never will be.</summary>
public sealed record DoctorCalendarStatusDto(
    bool Configured,
    bool Connected,
    bool SyncEnabled,
    string? CalendarId,
    DateTime? ConnectedAt,
    DateTime? LastSyncedAt,
    string? LastError);

/// <summary>Where to send the doctor's browser, and when that link stops working.</summary>
public sealed record DoctorCalendarConnectDto(string AuthorizationUrl, DateTime ExpiresAt);

/// <summary>The answer a callback gives when no dashboard redirect is configured.</summary>
public sealed record DoctorCalendarCallbackDto(bool Connected, string? Error);

/// <summary>
/// A doctor's own Google Calendar (doctorCalendarSync). Only the signed-in doctor touches his own connection: there is
/// no doctor id in any request body, so no caller can connect, read or disconnect on another doctor's behalf.
/// The switch is read for the doctor's own clinic after he is resolved, so another clinic's doctor answers 404 like
/// every other scoped route rather than FEATURE_DISABLED.
/// </summary>
public sealed class DoctorCalendarService(
    MoonlightDbContext db,
    CurrentUser current,
    DashboardScope scope,
    FeatureService features,
    CalendarSecretProtector protector,
    IGoogleCalendarClient google,
    IOptions<CalendarOptions> options,
    TimeProvider clock,
    ILogger<DoctorCalendarService> logger)
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<DoctorCalendarStatusDto> StatusAsync(CancellationToken ct)
    {
        var doctor = await RequireOwnDoctorAsync(ct);
        var row = await db.DoctorCalendarConnections.AsNoTracking()
            .FirstOrDefaultAsync(c => c.ClinicId == doctor.ClinicId && c.DoctorId == doctor.Id, ct);
        return ToStatus(doctor, row);
    }

    /// <summary>
    /// Starts a connection: the URL the doctor's browser goes to, and a signed state that names him so the callback can
    /// be answered without a session (a browser navigation carries no bearer token).
    /// </summary>
    public async Task<DoctorCalendarConnectDto> ConnectAsync(CancellationToken ct)
    {
        var doctor = await RequireOwnDoctorAsync(ct);
        var settings = options.Value;
        if (!settings.IsConfigured)
        {
            throw new ApiException(
                ErrorCodes.CalendarNotConfigured,
                "The doctor's calendar is not set up on this server yet: Calendar:ClientId, Calendar:ClientSecret and Calendar:RedirectUri have to be set.",
                "لم يُعدّ تقويم الطبيب على هذا الخادم بعد: يجب ضبط Calendar:ClientId وCalendar:ClientSecret وCalendar:RedirectUri.")
            {
                StatusOverride = 409,
            };
        }

        var expiresAt = Now.AddMinutes(settings.StateMinutes);
        var state = WriteState(doctor.Id, doctor.ClinicId, current.Id, expiresAt);

        var query = new Dictionary<string, string?>
        {
            ["client_id"] = settings.ClientId,
            ["redirect_uri"] = settings.RedirectUri,
            ["response_type"] = "code",
            ["scope"] = settings.Scope,
            ["access_type"] = "offline",
            // Without the prompt Google answers a second connection with an access token and no refresh token, and the
            // doctor would look connected while nothing could be written after the first hour.
            ["prompt"] = "consent",
            ["include_granted_scopes"] = "true",
            ["state"] = state,
        };

        var url = settings.AuthorizationEndpoint.TrimEnd('?') + "?" +
            string.Join("&", query.Select(pair => $"{Uri.EscapeDataString(pair.Key)}={Uri.EscapeDataString(pair.Value ?? "")}"));
        return new DoctorCalendarConnectDto(url, expiresAt);
    }

    /// <summary>
    /// The browser's way back from Google. It carries no session, so the signed state is the whole of its authority: it
    /// names the doctor, the clinic and the user who started the flow, and it expires.
    /// </summary>
    public async Task<DoctorCalendarCallbackDto> CallbackAsync(string? code, string? state, string? error, CancellationToken ct)
    {
        if (!TryReadState(state, out var started) || started is null)
        {
            throw new ApiException(
                ErrorCodes.Forbidden,
                "This connection link is not one this server issued, or it has expired. Start again from the doctor's page.",
                "رابط الربط هذا لم يصدر من هذا الخادم، أو انتهت صلاحيته. ابدأ مرة أخرى من صفحة الطبيب.");
        }

        features.Require(FeatureKeys.DoctorCalendarSync, started.ClinicId);

        if (!string.IsNullOrEmpty(error))
        {
            return Answered("denied");
        }

        if (string.IsNullOrWhiteSpace(code))
        {
            return Answered("missing_code");
        }

        var settings = options.Value;
        if (!settings.IsConfigured)
        {
            throw new ApiException(
                ErrorCodes.CalendarNotConfigured,
                "The doctor's calendar is not set up on this server yet.",
                "لم يُعدّ تقويم الطبيب على هذا الخادم بعد.")
            { StatusOverride = 409 };
        }

        // Google refused the code (an expired one, or a redirect that does not match): nothing is stored, and the
        // doctor is told the connection did not happen rather than being left with a row that cannot work.
        var tokens = await google.ExchangeCodeAsync(code, settings.RedirectUri, ct);

        var doctor = await db.Doctors.FirstOrDefaultAsync(d => d.Id == started.DoctorId && d.ClinicId == started.ClinicId, ct);
        if (doctor is null)
        {
            throw ApiException.NotFound();
        }

        var row = await db.DoctorCalendarConnections
            .FirstOrDefaultAsync(c => c.ClinicId == started.ClinicId && c.DoctorId == started.DoctorId, ct);

        if (tokens.RefreshToken is { Length: > 0 } refresh)
        {
            var now = Now;
            if (row is null)
            {
                row = new DoctorCalendarConnection
                {
                    ClinicId = started.ClinicId,
                    DoctorId = started.DoctorId,
                    CreatedAt = now,
                };
                db.DoctorCalendarConnections.Add(row);
            }

            // A second connect replaces the token on the same row: one doctor, one connection.
            row.GoogleSubject = tokens.Subject ?? "";
            row.EncryptedRefreshToken = protector.Protect(refresh);
            row.SyncEnabled = true;
            row.LastError = null;
            row.UpdatedAt = now;
            db.ClinicAuditLog.Add(ClinicAudit.Record(
                started.ClinicId,
                started.UserId,
                ClinicAudit.DoctorCalendarEntity,
                row.Id,
                ClinicAudit.DoctorCalendarConnectedAction,
                now,
                after: new { doctorId = started.DoctorId }));
            await db.SaveChangesAsync(ct);
        }
        else if (row is null)
        {
            // Google handed back no refresh token on a first connection: there is nothing to store, and saying
            // "connected" would be a lie the first booking after an hour would expose.
            logger.LogWarning("The calendar exchange for doctor {DoctorId} returned no refresh token.", started.DoctorId);
            return Answered("no_refresh_token");
        }

        return Answered(null);
    }

    public async Task DisconnectAsync(CancellationToken ct)
    {
        var doctor = await RequireOwnDoctorAsync(ct);
        var row = await db.DoctorCalendarConnections
            .FirstOrDefaultAsync(c => c.ClinicId == doctor.ClinicId && c.DoctorId == doctor.Id, ct);
        if (row is null)
        {
            return;
        }

        // The grant is ended at Google as well, so giving the connection up here really gives it up there. A failure
        // does not keep the row: the doctor asked for it to go, and the next booking simply has nothing to write to.
        if (protector.TryUnprotect(row.EncryptedRefreshToken, out var refresh))
        {
            try
            {
                await google.RevokeAsync(refresh, ct);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "The calendar grant for doctor {DoctorId} could not be revoked at Google; the connection is removed anyway.", doctor.Id);
            }
        }

        db.DoctorCalendarConnections.Remove(row);
        db.ClinicAuditLog.Add(ClinicAudit.Record(
            doctor.ClinicId,
            current.Id,
            ClinicAudit.DoctorCalendarEntity,
            row.Id,
            ClinicAudit.DoctorCalendarDisconnectedAction,
            Now,
            before: new { doctorId = doctor.Id }));
        await db.SaveChangesAsync(ct);
    }

    // The signed-in doctor, and nobody else: a clinic admin or reception is refused, and the switch is read last for
    // the doctor's own clinic.
    private async Task<Doctor> RequireOwnDoctorAsync(CancellationToken ct)
    {
        if (current.Role != UserRole.Doctor || current.DoctorId is not { } doctorId)
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }

        var doctor = await scope.Doctors().FirstOrDefaultAsync(d => d.Id == doctorId, ct) ?? throw ApiException.NotFound();
        features.Require(FeatureKeys.DoctorCalendarSync, doctor.ClinicId);
        return doctor;
    }

    private DoctorCalendarStatusDto ToStatus(Doctor doctor, DoctorCalendarConnection? row) => new(
        options.Value.IsConfigured,
        row is not null,
        row?.SyncEnabled ?? false,
        row is null || row.CalendarId.Length == 0 ? null : row.CalendarId,
        row?.CreatedAt,
        row?.LastSyncedAt,
        row?.LastError);

    // The redirect when the dashboard asked for one, and the same answer as JSON when it did not.
    private DoctorCalendarCallbackDto Answered(string? error)
    {
        var target = options.Value.DashboardRedirectUrl;
        if (!string.IsNullOrWhiteSpace(target))
        {
            var separator = target.Contains('?') ? "&" : "?";
            Redirect = target + separator + "calendar=" + (error is null ? "connected" : error);
        }

        return new DoctorCalendarCallbackDto(error is null, error);
    }

    /// <summary>Set when the callback has to send the browser back to the dashboard instead of answering JSON.</summary>
    public string? Redirect { get; private set; }

    private string WriteState(Guid doctorId, Guid clinicId, Guid userId, DateTime expiresAt)
    {
        var payload = CalendarSecretProtector.Base64Url(JsonSerializer.SerializeToUtf8Bytes(new StatePayload(
            doctorId, clinicId, userId, new DateTimeOffset(expiresAt, TimeSpan.Zero).ToUnixTimeSeconds())));
        return payload + "." + protector.Sign(payload);
    }

    private bool TryReadState(string? state, out StatePayload? payload)
    {
        payload = null;
        if (string.IsNullOrEmpty(state))
        {
            return false;
        }

        var separator = state.IndexOf('.');
        if (separator <= 0 || separator == state.Length - 1)
        {
            return false;
        }

        var body = state[..separator];
        if (!protector.Verify(body, state[(separator + 1)..]))
        {
            return false;
        }

        try
        {
            var read = JsonSerializer.Deserialize<StatePayload>(CalendarSecretProtector.FromBase64Url(body));
            if (read is null || read.ExpiresAt < DateTimeOffset.UtcNow.ToUnixTimeSeconds())
            {
                return false;
            }

            payload = read;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException)
        {
            return false;
        }
    }

    private sealed record StatePayload(Guid DoctorId, Guid ClinicId, Guid UserId, long ExpiresAt);
}
