using System.Net;

namespace Moonlight.Api.Infrastructure.Storage;

// One rule for every S3 endpoint the app accepts: a single absolute URL with a host and no path, query, fragment or
// credentials, over https except for a loopback host. A corrupted value (another host glued in front of it, a stray
// space, a path) still parses as a URL and then fails at the first request, far from the deploy that caused it, so it is
// refused at startup instead.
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

        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || !IsSecureOrLoopback(uri))
        {
            problem = "The configured value is not an absolute https URL. Plain http is accepted only for a loopback host, such as a local MinIO at http://127.0.0.1:9000.";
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

    // https everywhere; plain http only when the host is this machine, which is how a local MinIO or the storage test's
    // in-process S3 look-alike is reached. A public host over http is still refused, because that is the TLS failure the
    // endpoint rule exists to prevent.
    private static bool IsSecureOrLoopback(Uri uri)
    {
        if (uri.Scheme == Uri.UriSchemeHttps)
        {
            return true;
        }

        if (uri.Scheme != Uri.UriSchemeHttp)
        {
            return false;
        }

        var host = uri.Host.Trim('[', ']');
        return host is "localhost"
            || (IPAddress.TryParse(host, out var address) && IPAddress.IsLoopback(address));
    }
}
