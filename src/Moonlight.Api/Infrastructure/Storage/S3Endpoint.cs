namespace Moonlight.Api.Infrastructure.Storage;

// One rule for every S3 endpoint the app accepts: a single absolute https URL with a host and no path, query, fragment or
// credentials. A corrupted value (another host glued in front of it, a stray space, a path) still parses as a URL and then
// fails at the first request, far from the deploy that caused it, so it is refused at startup instead.
public static class S3Endpoint
{
    public static bool IsUsable(string value, out string problem)
    {
        problem = string.Empty;
        if (!string.Equals(value, value.Trim(), StringComparison.Ordinal))
        {
            problem = "The configured value has leading or trailing whitespace.";
            return false;
        }

        if (value.Any(char.IsWhiteSpace))
        {
            problem = "The configured value contains whitespace inside it.";
            return false;
        }

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
        {
            problem = "The configured value is not an absolute https URL.";
            return false;
        }

        if (string.IsNullOrEmpty(uri.Host) || !string.IsNullOrEmpty(uri.UserInfo))
        {
            problem = "The configured value has no usable host or carries credentials.";
            return false;
        }

        if (uri.AbsolutePath.Trim('/').Length > 0 || !string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            problem = "The configured value must be the service root, with no path, query or fragment.";
            return false;
        }

        return true;
    }
}
