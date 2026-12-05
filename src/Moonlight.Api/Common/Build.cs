using System.Globalization;

namespace Moonlight.Api.Common;

// What this process is actually running, so a deploy can be named instead of guessed. Render puts the commit it built in
// RENDER_GIT_COMMIT; an image can bake both values in as BUILD_COMMIT and BUILD_TIME. Neither being set is not an error,
// it is a build nobody can name, and /health says so.
public static class Build
{
    public static string Commit { get; } = FirstSet("RENDER_GIT_COMMIT", "BUILD_COMMIT") ?? "unknown";

    public static DateTimeOffset? BuiltAt { get; } =
        DateTimeOffset.TryParse(
            Environment.GetEnvironmentVariable("BUILD_TIME"),
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var builtAt)
            ? builtAt
            : null;

    private static string? FirstSet(params string[] names)
    {
        foreach (var name in names)
        {
            var value = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value.Trim();
            }
        }

        return null;
    }
}
