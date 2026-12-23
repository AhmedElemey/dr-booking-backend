namespace Moonlight.Api.Domain;

/// <summary>
/// The fixed answers to «كيف عرفت بنا» at booking (F10). The client shows its own labels and sends the code; the server
/// keeps one spelling of each, so a report can count them without normalising free text.
/// </summary>
public static class ReferralSources
{
    public const string Google = "google";
    public const string Facebook = "facebook";
    public const string Instagram = "instagram";
    public const string TikTok = "tiktok";
    public const string Friend = "friend";
    public const string Doctor = "doctor";
    public const string WalkIn = "walk_in";
    public const string Other = "other";

    public static readonly IReadOnlyList<string> All =
    [
        Google, Facebook, Instagram, TikTok, Friend, Doctor, WalkIn, Other,
    ];

    /// <summary>The code as it is stored, or null when the answer is not one of the fixed list.</summary>
    public static string? TryNormalize(string? answer) =>
        answer is null ? null : All.FirstOrDefault(a => string.Equals(a, answer.Trim(), StringComparison.OrdinalIgnoreCase));
}
