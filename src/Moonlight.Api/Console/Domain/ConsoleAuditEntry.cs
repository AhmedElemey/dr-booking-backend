namespace Moonlight.Api.Console.Domain;

/// <summary>One thing a platform administrator did in the console, kept next to the data it changed.</summary>
public sealed class ConsoleAuditEntry
{
    public Guid Id { get; set; }

    public DateTime At { get; set; }

    public string Actor { get; set; } = "";

    public string Action { get; set; } = "";

    public Guid? ClinicId { get; set; }

    public string DetailsJson { get; set; } = "{}";
}
