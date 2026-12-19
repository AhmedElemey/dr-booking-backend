namespace Moonlight.Api.Domain;

/// <summary>
/// A treatment the clinic prices once for the whole clinic: a check-up, a filling, an extraction, a root canal. The
/// price list belongs to the clinic and not to one doctor, so two doctors in the same clinic quote the same price for
/// the same treatment. The doctor reads it; only the clinic admin changes it (Ahmed, Dec 19, 2026), and the tooth
/// entry keeps the price it was recorded with so a later change never rewrites an old visit.
/// </summary>
public class ClinicProcedure
{
    public const int MaxNameLength = 100;
    public const decimal MaxPriceEgp = 1_000_000m;

    public Guid Id { get; set; } = Guid.NewGuid();

    // The clinic this row belongs to: the query filter reads it, so no query can see another clinic's prices.
    public Guid ClinicId { get; set; }

    public required string NameAr { get; set; }

    public required string NameEn { get; set; }

    public decimal PriceEgp { get; set; }

    /// <summary>False when the clinic stopped offering the treatment: the row stays so old visits keep their name.</summary>
    public bool IsActive { get; set; } = true;

    /// <summary>The order the clinic wants its own list read in; the name breaks a tie.</summary>
    public int SortOrder { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
