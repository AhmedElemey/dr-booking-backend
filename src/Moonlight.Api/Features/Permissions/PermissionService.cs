using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Common;
using Moonlight.Api.Domain;
using Moonlight.Api.Features.Flags;
using Moonlight.Api.Features.Team;
using Moonlight.Api.Infrastructure;

namespace Moonlight.Api.Features.Permissions;

/// <summary>One permission as the owner set it for a role of his clinic, with the role's own default beside it.</summary>
public sealed record RolePermissionDto(string Role, IReadOnlyDictionary<string, bool> Permissions, IReadOnlyDictionary<string, bool> Defaults);

/// <summary>One member's own rows. A key that is absent (null) means the member follows his role.</summary>
public sealed record MemberPermissionDto(
    Guid UserId,
    string? FullName,
    string? Phone,
    string Role,
    bool IsClinicAdmin,
    IReadOnlyDictionary<string, bool?> Permissions);

/// <summary>Everything the permissions screen draws: the catalog, what each role gets, and each member's own rows.</summary>
public sealed record PermissionMatrixDto(
    bool Enabled,
    IReadOnlyList<PermissionDefinition> Catalog,
    IReadOnlyList<RolePermissionDto> Roles,
    IReadOnlyList<MemberPermissionDto> Members);

public sealed record SetRolePermissionsDto(IReadOnlyDictionary<string, bool>? Permissions);

public sealed record SetMemberPermissionsDto(IReadOnlyDictionary<string, bool?>? Permissions);

/// <summary>
/// The clinic's own permissions: the catalog, the rows the owner set per role and per member, and the one resolution every
/// endpoint asks for. The order is fixed and the server is the only judge: an admin holds everything; otherwise the
/// member's own row wins over the clinic's role row, which wins over the role's built-in default. With the
/// customPermissions switch off the rows are ignored and the defaults stand, so a clinic that never turned it on runs on
/// exactly the rules it had. Ahmed, Dec 19, 2026.
/// </summary>
public sealed class PermissionService(MoonlightDbContext db, CurrentUser current, FeatureService features, TimeProvider clock)
{
    private IReadOnlySet<string>? _resolved;

    /// <summary>The caller's permissions in the clinic of his token, resolved once per request.</summary>
    public async Task<IReadOnlySet<string>> ForCurrentAsync(CancellationToken ct)
    {
        if (_resolved is not null)
        {
            return _resolved;
        }

        var clinicId = current.ClinicId ?? throw new ApiException(ErrorCodes.Forbidden);
        _resolved = await ResolveAsync(current.Id, clinicId, ct);
        return _resolved;
    }

    public async Task<bool> HasAsync(string permission, CancellationToken ct) =>
        (await ForCurrentAsync(ct)).Contains(permission);

    /// <summary>403 unless the caller holds the permission. Endpoints call this so the rule sits beside the code it guards.</summary>
    public async Task RequireAsync(string permission, CancellationToken ct)
    {
        if (!await HasAsync(permission, ct))
        {
            throw new ApiException(ErrorCodes.Forbidden);
        }
    }

    /// <summary>One member's permissions in one clinic, resolved the one way.</summary>
    public async Task<IReadOnlySet<string>> ResolveAsync(Guid userId, Guid clinicId, CancellationToken ct)
    {
        var membership = await db.Memberships.AsNoTracking()
            .FirstOrDefaultAsync(m => m.UserId == userId && m.ClinicId == clinicId, ct)
            ?? throw new ApiException(ErrorCodes.Forbidden);

        var enabled = features.IsEnabled(FeatureKeys.CustomPermissions, clinicId);
        var roleRows = enabled
            ? await db.ClinicRolePermissions.AsNoTracking()
                .Where(r => r.ClinicId == clinicId && r.Role == membership.Role)
                .ToDictionaryAsync(r => r.Permission, r => r.Allowed, ct)
            : new Dictionary<string, bool>();
        // An admin's own rows are never written, and never read: what he holds comes from his role and from the floor.
        var memberRows = enabled && !membership.IsClinicAdmin
            ? await db.MembershipPermissions.AsNoTracking()
                .Where(m => m.MembershipId == membership.Id)
                .ToDictionaryAsync(m => m.Permission, m => m.Allowed, ct)
            : new Dictionary<string, bool>();

        var effective = new HashSet<string>(StringComparer.Ordinal);
        foreach (var definition in PermissionCatalog.All)
        {
            var allowed = memberRows.TryGetValue(definition.Key, out var memberValue)
                ? memberValue
                : roleRows.TryGetValue(definition.Key, out var roleValue)
                    ? roleValue
                    : PermissionCatalog.DefaultFor(membership.Role, definition.Key);
            if (allowed)
            {
                effective.Add(definition.Key);
            }
        }

        // The floor, on top of what his role gives him: the clinic's owner keeps every right, and a doctor who owns his
        // clinic keeps his doctor's own rights too, so he still writes in the medical file (Ahmed, Dec 19, 2026). Custom
        // permissions narrow what the others may do; they never take the admin's rights away. The floor is today's admin
        // rights, not every key in the catalog (Ahmed, Dec 13, 2026).
        if (membership.IsClinicAdmin)
        {
            effective.UnionWith(PermissionCatalog.AdminFloor());
        }

        return effective;
    }

    /// <summary>The whole matrix of the caller's clinic: the catalog, each role's rows, each member's own rows.</summary>
    public async Task<PermissionMatrixDto> MatrixAsync(CancellationToken ct)
    {
        var clinicId = current.ClinicId ?? throw new ApiException(ErrorCodes.Forbidden);

        var roleRows = await db.ClinicRolePermissions.AsNoTracking()
            .Where(r => r.ClinicId == clinicId)
            .ToListAsync(ct);
        var memberRows = await db.MembershipPermissions.AsNoTracking()
            .Where(m => m.ClinicId == clinicId)
            .ToListAsync(ct);
        var memberships = await db.Memberships.AsNoTracking()
            .Include(m => m.User)
            .Where(m => m.ClinicId == clinicId)
            .OrderBy(m => m.Role)
            .ThenBy(m => m.CreatedAt)
            .ToListAsync(ct);

        var roles = new[] { UserRole.Doctor, UserRole.ClinicStaff }
            .Select(role =>
            {
                var set = roleRows.Where(r => r.Role == role).ToDictionary(r => r.Permission, r => r.Allowed);
                var effective = PermissionCatalog.All.ToDictionary(
                    p => p.Key,
                    p => set.TryGetValue(p.Key, out var value) ? value : PermissionCatalog.DefaultFor(role, p.Key));
                var defaults = PermissionCatalog.All.ToDictionary(p => p.Key, p => PermissionCatalog.DefaultFor(role, p.Key));
                return new RolePermissionDto(role.ToString(), effective, defaults);
            })
            .ToList();

        var members = memberships
            .Select(m => new MemberPermissionDto(
                m.UserId,
                m.User?.FullName,
                m.User?.Phone,
                m.Role.ToString(),
                m.IsClinicAdmin,
                memberRows.Where(r => r.MembershipId == m.Id).ToDictionary(r => r.Permission, r => (bool?)r.Allowed)))
            .ToList();

        return new PermissionMatrixDto(features.IsEnabled(FeatureKeys.CustomPermissions, clinicId), PermissionCatalog.All, roles, members);
    }

    /// <summary>
    /// Sets what a role of this clinic gets. A key sent back to its built-in default drops its row, so the table only ever
    /// holds what the owner actually changed. Every changed key is written to the clinic's audit log.
    /// </summary>
    public async Task<RolePermissionDto> SetRoleAsync(string role, SetRolePermissionsDto request, CancellationToken ct)
    {
        var clinicId = current.ClinicId ?? throw new ApiException(ErrorCodes.Forbidden);
        var parsed = ParseRole(role);
        var incoming = request.Permissions ?? new Dictionary<string, bool>();
        foreach (var (key, allowed) in incoming)
        {
            RequireKnown(key);
            RequireGrantable(parsed, key, allowed);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var rows = await db.ClinicRolePermissions
            .Where(r => r.ClinicId == clinicId && r.Role == parsed)
            .ToListAsync(ct);

        foreach (var (key, allowed) in incoming)
        {
            var row = rows.FirstOrDefault(r => r.Permission == key);
            var was = row?.Allowed ?? PermissionCatalog.DefaultFor(parsed, key);
            if (was == allowed)
            {
                continue;
            }

            if (row is null)
            {
                row = new ClinicRolePermission
                {
                    ClinicId = clinicId,
                    Role = parsed,
                    Permission = key,
                    Allowed = allowed,
                    UpdatedByUserId = current.Id,
                    UpdatedAt = now,
                };
                db.ClinicRolePermissions.Add(row);
            }
            else
            {
                row.Allowed = allowed;
                row.UpdatedByUserId = current.Id;
                row.UpdatedAt = now;
            }

            db.ClinicAuditLog.Add(ClinicAudit.Record(
                clinicId,
                current.Id,
                ClinicAudit.RolePermissionEntity,
                clinicId,
                ClinicAudit.PermissionChangedAction,
                now,
                before: new { role = parsed.ToString(), permission = key, allowed = was },
                after: new { role = parsed.ToString(), permission = key, allowed }));
        }

        // A key back on its default keeps no row: the default is the rule, and a row that says what the default already
        // says would be a second place to read it from.
        foreach (var row in rows.Where(r => incoming.TryGetValue(r.Permission, out var value) && value == PermissionCatalog.DefaultFor(parsed, r.Permission)))
        {
            db.ClinicRolePermissions.Remove(row);
        }

        await db.SaveChangesAsync(ct);
        return (await MatrixAsync(ct)).Roles.First(r => r.Role == parsed.ToString());
    }

    /// <summary>
    /// Sets one member's own permissions. A null value clears his row for that key, so he follows his role again. An admin's
    /// rows are never stored: he holds every permission whatever the matrix says.
    /// </summary>
    public async Task<MemberPermissionDto> SetMemberAsync(Guid userId, SetMemberPermissionsDto request, CancellationToken ct)
    {
        var clinicId = current.ClinicId ?? throw new ApiException(ErrorCodes.Forbidden);
        var incoming = request.Permissions ?? new Dictionary<string, bool?>();
        foreach (var key in incoming.Keys)
        {
            RequireKnown(key);
        }

        var membership = await db.Memberships
            .Include(m => m.User)
            .FirstOrDefaultAsync(m => m.UserId == userId && m.ClinicId == clinicId, ct)
            ?? throw ApiException.NotFound();

        foreach (var (key, allowed) in incoming)
        {
            RequireGrantable(membership.Role, key, allowed);
        }

        var now = clock.GetUtcNow().UtcDateTime;
        var rows = await db.MembershipPermissions
            .Where(r => r.MembershipId == membership.Id)
            .ToListAsync(ct);

        foreach (var (key, allowed) in incoming)
        {
            var row = rows.FirstOrDefault(r => r.Permission == key);
            var was = row?.Allowed;

            // The admin floor, kept even against a row that says otherwise: nothing is written for him.
            if (membership.IsClinicAdmin)
            {
                continue;
            }

            if (allowed is null)
            {
                if (row is not null)
                {
                    db.MembershipPermissions.Remove(row);
                    db.ClinicAuditLog.Add(ClinicAudit.Record(
                        clinicId,
                        current.Id,
                        ClinicAudit.MemberPermissionEntity,
                        userId,
                        ClinicAudit.PermissionChangedAction,
                        now,
                        before: new { permission = key, allowed = was },
                        after: new { permission = key, allowed = (bool?)null }));
                }

                continue;
            }

            if (was == allowed)
            {
                continue;
            }

            if (row is null)
            {
                db.MembershipPermissions.Add(new MembershipPermission
                {
                    MembershipId = membership.Id,
                    ClinicId = clinicId,
                    Permission = key,
                    Allowed = allowed.Value,
                    UpdatedByUserId = current.Id,
                    UpdatedAt = now,
                });
            }
            else
            {
                row.Allowed = allowed.Value;
                row.UpdatedByUserId = current.Id;
                row.UpdatedAt = now;
            }

            db.ClinicAuditLog.Add(ClinicAudit.Record(
                clinicId,
                current.Id,
                ClinicAudit.MemberPermissionEntity,
                userId,
                ClinicAudit.PermissionChangedAction,
                now,
                before: new { permission = key, allowed = was },
                after: new { permission = key, allowed }));
        }

        await db.SaveChangesAsync(ct);
        return (await MatrixAsync(ct)).Members.First(m => m.UserId == userId);
    }

    // A role the matrix covers: the admin flag is a membership's, not a role, so it is never set here.
    private static UserRole ParseRole(string role)
    {
        if (!Enum.TryParse<UserRole>(role, ignoreCase: true, out var parsed)
            || parsed is not (UserRole.Doctor or UserRole.ClinicStaff))
        {
            throw ApiException.Unprocessable("role", "Role must be Doctor or ClinicStaff.", "يجب أن يكون الدور طبيبًا أو موظف عيادة.");
        }

        return parsed;
    }

    private static void RequireKnown(string key)
    {
        if (!PermissionCatalog.IsKnown(key))
        {
            throw ApiException.Unprocessable("permissions", $"Unknown permission '{key}'.", $"صلاحية غير معروفة: «{key}».");
        }
    }

    // A doctor-only key is the doctor's own work: the owner may give it to a doctor and to nobody else, and taking it
    // away is always allowed (Ahmed, Dec 19, 2026).
    private static void RequireGrantable(UserRole role, string key, bool? allowed)
    {
        if (allowed is not true)
        {
            return;
        }

        var definition = PermissionCatalog.Find(key);
        if (definition is { DoctorOnly: true } && role != UserRole.Doctor)
        {
            throw ApiException.Unprocessable("permissions",
                $"'{key}' can only be given to a doctor.",
                $"لا يمكن منح صلاحية «{definition.NameAr}» إلا لطبيب.");
        }
    }
}
