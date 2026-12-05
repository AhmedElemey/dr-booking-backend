namespace Moonlight.Api.Domain;

/// <summary>
/// One person's place in one clinic: the clinic they may act for and the role they hold there. A person can hold a
/// membership in more than one clinic (a doctor who works in two, reception covering two branches), and the account's own
/// <see cref="User.Role"/> stays the account-level role the login reads.
/// </summary>
public class Membership
{
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid UserId { get; set; }

    public User? User { get; set; }

    public Guid ClinicId { get; set; }

    public Clinic? Clinic { get; set; }

    /// <summary>Doctor or ClinicStaff: the role this person holds in this clinic.</summary>
    public UserRole Role { get; set; }

    /// <summary>True for the clinic's own admin (the dashboard's admin screens); doctors are never clinic admins.</summary>
    public bool IsClinicAdmin { get; set; }

    public DateTime CreatedAt { get; set; }
}
