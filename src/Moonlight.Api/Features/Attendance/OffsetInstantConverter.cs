using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Moonlight.Api.Features.Attendance;

/// <summary>
/// An instant a client sends to record a correction has to say which clock it means. System.Text.Json fills in the
/// server's own offset for a bare <c>2026-03-02T10:00:00</c>, which silently moves a Cairo morning two hours, so a
/// string without its offset is refused instead. The dashboard sends <c>toISOString()</c>, which carries the <c>Z</c>.
/// </summary>
public sealed class OffsetInstantConverter : JsonConverter<DateTimeOffset?>
{
    public override DateTimeOffset? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return null;
        }

        if (reader.TokenType != JsonTokenType.String)
        {
            throw new JsonException("at must be a date-time string with its offset.");
        }

        var raw = reader.GetString()!;
        if (!HasOffset(raw))
        {
            throw new JsonException("at must carry its offset, for example 2026-03-02T10:00:00Z or 2026-03-02T10:00:00+02:00.");
        }

        // TryParse, not Parse: a client sending an impossible date with an offset is a bad request, not a server fault.
        if (!DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var parsed))
        {
            throw new JsonException("at is not a date-time the clinic can read.");
        }

        return parsed;
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }

        writer.WriteStringValue(value.Value.ToString("O", CultureInfo.InvariantCulture));
    }

    private static bool HasOffset(string raw)
    {
        if (raw.EndsWith('Z') || raw.EndsWith('z'))
        {
            return true;
        }

        // The offset only counts after the time: the date's own dashes are not one.
        var time = raw.IndexOf('T');
        if (time < 0)
        {
            return false;
        }

        var sign = raw.IndexOfAny(['+', '-'], time);
        if (sign < 0)
        {
            return false;
        }

        var rest = raw[(sign + 1)..];
        var colon = rest.IndexOf(':');
        return colon > 0 && rest[..colon].Length == 2 && rest.Length - colon - 1 >= 2;
    }
}
