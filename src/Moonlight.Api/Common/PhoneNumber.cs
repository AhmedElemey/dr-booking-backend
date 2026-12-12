using System.Text.RegularExpressions;

namespace Moonlight.Api.Common;

// Egyptian mobile numbers only (010 / 011 / 012 / 015), normalized to E.164 (+201012345678).
public static partial class PhoneNumber
{
    [GeneratedRegex(@"^(?:\+?20|0)?(1[0125]\d{8})$")]
    private static partial Regex EgyptianMobile();

    // A clinic's own line: a mobile (above) or a landline. Egyptian landlines are an area code that starts 2-9 and
    // the subscriber number, 8 or 9 digits in all (02 21234567, 03 4123456, 040 2123456).
    [GeneratedRegex(@"^(?:\+?20|0)?([2-9]\d{7,8})$")]
    private static partial Regex EgyptianLandline();

    public static bool TryNormalize(string? input, out string e164)
    {
        e164 = "";
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var cleaned = Clean(input);
        var match = EgyptianMobile().Match(cleaned);
        if (!match.Success)
        {
            return false;
        }

        e164 = "+20" + match.Groups[1].Value;
        return true;
    }

    /// <summary>A clinic's line: a mobile or a landline, normalized to E.164. "123" is not a phone number.</summary>
    public static bool TryNormalizeClinic(string? input, out string e164)
    {
        if (TryNormalize(input, out e164))
        {
            return true;
        }

        e164 = "";
        if (string.IsNullOrWhiteSpace(input))
        {
            return false;
        }

        var match = EgyptianLandline().Match(Clean(input));
        if (!match.Success)
        {
            return false;
        }

        e164 = "+20" + match.Groups[1].Value;
        return true;
    }

    public static string Normalize(string? input, string field = "phone") =>
        TryNormalize(input, out var e164)
            ? e164
            : throw ApiException.Validation(field, "Enter a valid Egyptian mobile number, for example 01012345678.");

    private static string Clean(string input)
    {
        var cleaned = input.Trim().Replace(" ", "").Replace("-", "").Replace("(", "").Replace(")", "");
        return cleaned.StartsWith("00", StringComparison.Ordinal) ? "+" + cleaned[2..] : cleaned;
    }

    /// <summary>Hides the middle of a number for logs: +201012345678 becomes +2010****78.</summary>
    public static string Mask(string? phone)
    {
        if (string.IsNullOrEmpty(phone) || phone.Length < 8)
        {
            return "****";
        }

        return phone[..5] + "****" + phone[^2..];
    }
}
