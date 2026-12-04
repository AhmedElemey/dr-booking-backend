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

    // Maps a photo URL the doctor row already stores (absolute, or just the path) back to the plain file name in the doctors
    // folder, so a replaced photo can be deleted. Anything else, another folder, a traversal, a query string or a host that
    // does not carry this API's uploads path, resolves to nothing and the caller leaves storage alone.
    public static bool TryResolvePublicPath(string requestPath, string publicPath, out string fileName)
    {
        fileName = string.Empty;
        if (string.IsNullOrWhiteSpace(requestPath) || string.IsNullOrWhiteSpace(publicPath))
        {
            return false;
        }

        var trimmed = publicPath.Trim();
        var path = Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute) ? absolute.AbsolutePath : trimmed;
        var prefix = requestPath.TrimEnd('/') + "/" + PublicFolder + "/";
        return path.StartsWith(prefix, StringComparison.Ordinal) && TryResolve(PublicFolder, path[prefix.Length..], out fileName);
    }
}
