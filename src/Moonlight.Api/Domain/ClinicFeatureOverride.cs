namespace Moonlight.Api.Domain;

// Platform-admin switch: one row per (clinic, feature key) the super admin overrode. No row means the
// deployment default (clinic.config.json or the console pull) applies.
public class ClinicFeatureOverride
{
    public Guid ClinicId { get; set; }

    public Clinic? Clinic { get; set; }

    public required string Key { get; set; }

    public bool Enabled { get; set; }

    /// <summary>
    /// True when the platform admin set this row for the clinic. A pinned row is the platform's decision, so the clinic's
    /// own settings screen cannot change it; the platform clears it by sending a null value (the row goes away).
    /// </summary>
    public bool Pinned { get; set; }

    public DateTime UpdatedAt { get; set; }
}
