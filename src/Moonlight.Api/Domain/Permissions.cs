namespace Moonlight.Api.Domain;

/// <summary>
/// One permission the clinic's owner set for a role of this clinic, on top of that role's built-in defaults. Only the
/// permissions that differ from the default are stored: taking the row away puts the role back on its default, so a
/// clinic that never touched a role carries no rows at all.
/// </summary>
public class ClinicRolePermission
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid ClinicId { get; set; }

    /// <summary>Doctor or ClinicStaff: the membership role this row answers for. The admin flag is not a role, so it is never stored here.</summary>
    public UserRole Role { get; set; }

    public required string Permission { get; set; }

    public bool Allowed { get; set; }

    public Guid UpdatedByUserId { get; set; }

    public DateTime UpdatedAt { get; set; }
}

/// <summary>
/// One permission the clinic's owner set for one member of the clinic, whatever that member's role says. It wins over the
/// clinic's role row and over the role's default, and it can never take an admin's rights away: the admin floor is applied
/// before any of these rows is read.
/// </summary>
public class MembershipPermission
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid MembershipId { get; set; }

    public Membership? Membership { get; set; }

    /// <summary>The clinic of the membership, kept here so the clinic filter covers this table too.</summary>
    public Guid ClinicId { get; set; }

    public required string Permission { get; set; }

    public bool Allowed { get; set; }

    public Guid UpdatedByUserId { get; set; }

    public DateTime UpdatedAt { get; set; }
}
