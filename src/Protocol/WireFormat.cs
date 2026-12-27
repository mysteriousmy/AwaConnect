namespace AwaConnect;

// Shared by the ASP.NET Core center and the NativeAOT / browser clients.
// The agent independently enforces these constraints at the trust boundary.
internal static class WireFormat
{
    internal static bool IsHex(string? text, int digits) =>
        text?.Length == digits && text.AsSpan().IndexOfAnyExcept("0123456789abcdef") < 0;

    internal static bool NameAllowed(string? name) =>
        name is { Length: >= 1 and <= 48 } && name.Trim() == name &&
        name.All(c => char.IsLetterOrDigit(c) || " ._-()".Contains(c));

    internal static Uri? Origin(string? endpoint)
    {
        const string scheme = "https://";
        if (endpoint is null or { Length: > 512 } ||
            !endpoint.StartsWith(scheme, StringComparison.OrdinalIgnoreCase) ||
            endpoint.Any(c => char.IsWhiteSpace(c) || char.IsControl(c)))
            return null;
        // Reject input that Uri might otherwise normalize, including a dot
        // path, backslashes, a userinfo delimiter or an IPv6 scope identifier.
        var authority = endpoint.AsSpan(scheme.Length);
        if (authority.EndsWith('/')) authority = authority[..^1];
        if (authority.IsEmpty || authority.ContainsAny("/\\@?#%") || authority.EndsWith(':') ||
            !Uri.TryCreate(endpoint, UriKind.Absolute, out var url) || url.Scheme != "https" ||
            url.HostNameType is not (UriHostNameType.Dns or UriHostNameType.IPv4 or UriHostNameType.IPv6) ||
            url.PathAndQuery != "/" || url.UserInfo.Length != 0 || url.Fragment.Length != 0 || url.Port < 1)
            return null;
        return url;
    }
}
