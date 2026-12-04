namespace Moonlight.Api.Common;

// Only the doctors folder is public, and only a plain file name inside it: a folder such as private-records, a path, or an
// encoded traversal (..%2F) is refused before anything reaches storage.
public static class PhotoRequest
{
    public const string PublicFolder = "doctors";

    public static bool TryResolve(string folder, string file, out string fileName)
    {
        fileName = string.Empty;
        if (!string.Equals(folder, PublicFolder, StringComparison.Ordinal))
        {
            return false;
        }

        var candidate = Uri.UnescapeDataString(file);
        if (string.IsNullOrWhiteSpace(candidate)
            || candidate.Contains("..", StringComparison.Ordinal)
            || candidate.IndexOfAny(['/', '\\', '%', ':']) >= 0
            || !string.Equals(Path.GetFileName(candidate), candidate, StringComparison.Ordinal))
        {
            return false;
        }

        fileName = candidate;
        return true;
    }
}
