using System.Globalization;
using System.Text;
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

    // Arabic-Indic (٠١٢٣٤٥٦٧٨٩) and Persian (۰۱۲۳۴۵۶۷۸۹) digits are the same number as 0123456789, and they arrive from an
    // Egyptian keyboard and from a spreadsheet alike, so they are folded to Latin digits before anything reads the shape
    // (B9, Dec 23, 2026). Every endpoint that takes a phone goes through here, so the import, the booking and the staff
    // form all accept them.
    private static string Clean(string input)
    {
        var cleaned = LatinDigits(input);
        return cleaned.StartsWith("00", StringComparison.Ordinal) ? "+" + cleaned[2..] : cleaned;
    }

    /// <summary>
    /// The same text with Arabic-Indic (٠١٢٣٤٥٦٧٨٩) and Persian (۰۱۲۳۴۵۶۷۸۹) digits folded to Latin ones and the spaces,
    /// dashes and brackets removed, for fields that are digits only, such as the syndicate number (CS1, Dec 28, 2026).
    /// </summary>
    public static string LatinDigits(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return "";
        }

        var digits = new StringBuilder(input.Length);
        foreach (var c in input.Trim())
        {
            // A number pasted from a WhatsApp message or a spreadsheet arrives with a space the keyboard never types:
            // a non-breaking space, a thin space, a dash that is not the ASCII one, or an invisible right-to-left mark
            // an Arabic screen puts around it. None of them is part of the number, so all of them go before the shape
            // is read (the owner's finding on the test build, 29 Dec 2026). The shapes of a number itself are unchanged
            // by this: +20…, 0020… and 01… are read exactly as they were, and a number that is a digit short is still
            // refused for its length.
            if (char.IsWhiteSpace(c) || char.GetUnicodeCategory(c) == UnicodeCategory.Format)
            {
                continue;
            }

            digits.Append(c switch
            {
                >= '\u0660' and <= '\u0669' => (char)('0' + (c - '\u0660')),
                >= '\u06F0' and <= '\u06F9' => (char)('0' + (c - '\u06F0')),
                // Every dash a phone number is written with is the one the shape check strips: hyphen, non-breaking
                // hyphen, figure dash, en dash, em dash, horizontal bar and the minus sign.
                '\u2010' or '\u2011' or '\u2012' or '\u2013' or '\u2014' or '\u2015' or '\u2212' => '-',
                _ => c,
            });
        }

        return digits.ToString().Replace(" ", "").Replace("-", "").Replace("(", "").Replace(")", "");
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
