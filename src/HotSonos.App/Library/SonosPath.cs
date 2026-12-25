namespace HotSonos.App.Library;

/// <summary>Converts Sonos <c>x-file-cifs</c> URIs ↔ Windows UNC paths.</summary>
public static class SonosPath
{
    public const string CifsPrefix = "x-file-cifs://";
    public const string XFileSmbPrefix = "x-file-smb://";
    public const string SmbPrefix = "smb://";

    private static readonly string[] UriPrefixes = [CifsPrefix, XFileSmbPrefix, SmbPrefix];

    public static bool TryToUnc(string? uriOrPath, out string unc)
    {
        unc = "";
        if (string.IsNullOrWhiteSpace(uriOrPath))
            return false;

        var s = uriOrPath.Trim();
        var prefix = UriPrefixes.FirstOrDefault(p => s.StartsWith(p, StringComparison.OrdinalIgnoreCase));
        if (prefix is null)
        {
            if (s.StartsWith(@"\\", StringComparison.Ordinal))
            {
                unc = s.Replace('/', '\\');
                return true;
            }
            return false;
        }

        try
        {
            var rest = s[prefix.Length..];
            // Drop any query string or fragment Sonos may append.
            var cut = rest.IndexOfAny(['?', '#']);
            if (cut >= 0)
                rest = rest[..cut];
            var decoded = Uri.UnescapeDataString(rest);
            decoded = decoded.Replace('/', '\\').TrimStart('\\');
            if (string.IsNullOrWhiteSpace(decoded))
                return false;
            unc = @"\\" + decoded;
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>True when the value is a Sonos library URI (cifs or smb scheme) rather than a UNC path.</summary>
    public static bool IsLibraryUri(string? uriOrPath)
    {
        if (string.IsNullOrWhiteSpace(uriOrPath))
            return false;
        var s = uriOrPath.Trim();
        return UriPrefixes.Any(p => s.StartsWith(p, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// UNC or already-cifs URI → <c>x-file-cifs://host/share/path</c> for Sonos enqueue.
    /// </summary>
    public static bool TryToCifsUri(string? uriOrPath, out string cifsUri)
    {
        cifsUri = "";
        if (string.IsNullOrWhiteSpace(uriOrPath))
            return false;

        var s = uriOrPath.Trim();
        if (s.StartsWith(CifsPrefix, StringComparison.OrdinalIgnoreCase))
        {
            cifsUri = s;
            return true;
        }

        if (!TryToUnc(s, out var unc))
            return false;

        // \\host\share\path → host/share/path (URI-escaped segments)
        var body = unc.TrimStart('\\').Replace('\\', '/');
        var parts = body.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 0)
            return false;

        var encoded = string.Join('/', parts.Select(p => Uri.EscapeDataString(p)));
        cifsUri = CifsPrefix + encoded;
        return true;
    }
}
