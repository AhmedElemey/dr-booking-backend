namespace Moonlight.Api.Common;

// Only the doctors and clinics folders are public, and only a plain file name inside them: a folder such as
// private-records, a path, or an encoded traversal (..%2F) is refused before anything reaches storage.
public static class PhotoRequest
{
    public const string PublicFolder = "doctors";

    // A clinic's logo and cover live here, next to the doctor photos and behind the same public path.
    public const string ClinicsFolder = "clinics";

    // An offer's banner lives here too: the console uploads it, and the app and the site draw it on the offer card.
    public const string OffersFolder = "offers";

    private static readonly string[] PublicFolders = [PublicFolder, ClinicsFolder, OffersFolder];

    public static bool TryResolve(string folder, string file, out string fileName)
    {
        fileName = string.Empty;
        if (!PublicFolders.Contains(folder, StringComparer.Ordinal))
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
    public static bool TryResolvePublicPath(string requestPath, string publicPath, string folder, out string fileName)
    {
        fileName = string.Empty;
        if (string.IsNullOrWhiteSpace(requestPath) || string.IsNullOrWhiteSpace(publicPath))
        {
            return false;
        }

        var trimmed = publicPath.Trim();
        var path = Uri.TryCreate(trimmed, UriKind.Absolute, out var absolute) ? absolute.AbsolutePath : trimmed;
        var prefix = requestPath.TrimEnd('/') + "/" + folder + "/";
        return path.StartsWith(prefix, StringComparison.Ordinal) && TryResolve(folder, path[prefix.Length..], out fileName);
    }

    // The doctor photo callers keep the folder they always used.
    public static bool TryResolvePublicPath(string requestPath, string publicPath, out string fileName) =>
        TryResolvePublicPath(requestPath, publicPath, PublicFolder, out fileName);
}
