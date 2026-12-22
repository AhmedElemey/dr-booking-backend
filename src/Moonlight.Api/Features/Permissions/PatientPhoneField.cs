namespace Moonlight.Api.Features.Permissions;

/// <summary>
/// The patient's number as a clinic-facing payload may carry it. Two rules, in this order: a caller who does not hold
/// <see cref="PermissionKeys.PatientsPhone"/> is given nothing, and a deleted account's masked row is never shown as a
/// number. Both answer the empty string, the shape the dashboard already reads as "no number" for an anonymous patient,
/// so no client has to learn a second way of saying it (Ahmed, Dec 23, 2026, F1).
/// </summary>
public static class PatientPhoneField
{
    public static string For(string? phone, bool isActive, bool visible) =>
        !visible || phone is null ? "" : !isActive && phone.StartsWith('~') ? "" : phone;

    /// <summary>The same rule where the payload carries no active flag to read: the caller's permission alone decides.</summary>
    public static string For(string? phone, bool visible) => visible && phone is not null ? phone : "";
}
