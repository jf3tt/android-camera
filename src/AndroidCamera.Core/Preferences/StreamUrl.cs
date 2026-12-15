using System.Text;

namespace AndroidCamera.Core;

/// <summary>
/// An iPhone stream address. Only network protocols are allowed because the
/// address is handed to ffmpeg, which also understands file:, concat: and
/// similar. A bare "host:port/path" is treated as http.
/// </summary>
public sealed record StreamUrl(string Scheme, string? User, string? Password, string Host, int? Port, string PathAndQuery)
{
    public bool HasUserInfo => User is not null;

    public int EffectivePort => Port ?? Scheme switch { "https" => 443, "rtsp" => 554, _ => 80 };

    public StreamUrl WithoutUserInfo() => this with { User = null, Password = null };

    public StreamUrl WithAuthority(string host, int port) => this with { Host = host, Port = port };

    public static bool TryParse(string? text, out StreamUrl url)
    {
        url = null!;
        var s = text?.Trim() ?? "";
        if (s.Length == 0) return false;
        foreach (var c in s)
            if (char.IsWhiteSpace(c) || char.IsControl(c)) return false;
        if (!s.Contains("://", StringComparison.Ordinal)) s = "http://" + s;

        var schemeEnd = s.IndexOf("://", StringComparison.Ordinal);
        var scheme = s[..schemeEnd].ToLowerInvariant();
        if (scheme is not ("http" or "https" or "rtsp")) return false;
        var rest = s[(schemeEnd + 3)..];

        var hash = rest.IndexOf('#');
        if (hash >= 0)
        {
            if (hash < rest.Length - 1) return false; // a non-empty fragment
            rest = rest[..hash];
        }
        var authEnd = rest.IndexOfAny(['/', '?']);
        var authority = authEnd < 0 ? rest : rest[..authEnd];
        var pathAndQuery = authEnd < 0 ? "" : rest[authEnd..];

        string? user = null, password = null;
        var at = authority.LastIndexOf('@');
        if (at >= 0)
        {
            var info = authority[..at];
            authority = authority[(at + 1)..];
            var colon = info.IndexOf(':');
            if (colon >= 0)
            {
                user = Decode(info[..colon]);
                password = Decode(info[(colon + 1)..]);
            }
            else
            {
                user = Decode(info);
            }
            if (user is null || (colon >= 0 && password is null)) return false;
        }

        string host;
        string portText = "";
        if (authority.StartsWith('['))
        {
            var close = authority.IndexOf(']');
            if (close < 0) return false;
            host = authority[1..close];
            var after = authority[(close + 1)..];
            if (after.Length > 0)
            {
                if (after[0] != ':') return false;
                portText = after[1..];
            }
            foreach (var c in host)
                if (!(Uri.IsHexDigit(c) || c is ':' or '.')) return false;
        }
        else
        {
            var colon = authority.LastIndexOf(':');
            host = colon < 0 ? authority : authority[..colon];
            portText = colon < 0 ? "" : authority[(colon + 1)..];
            foreach (var c in host)
                if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '-' or '_' or '~' or '%')) return false;
        }
        if (host.Length == 0) return false;

        int? port = null;
        if (portText.Length > 0)
        {
            foreach (var c in portText)
                if (!char.IsAsciiDigit(c)) return false;
            if (!int.TryParse(portText, out var n) || n < 1 || n > 65535) return false;
            port = n;
        }
        if (pathAndQuery.Contains('%') && !ValidEscapes(pathAndQuery)) return false;

        url = new StreamUrl(scheme, user, password, host, port, pathAndQuery);
        return true;
    }

    public static StreamUrl Parse(string? text) =>
        TryParse(text, out var url) ? url : throw CameraException.Of(CameraError.BadUrl);

    public override string ToString()
    {
        var sb = new StringBuilder(Scheme).Append("://");
        if (User is not null)
        {
            sb.Append(Escape(User));
            if (Password is not null) sb.Append(':').Append(Escape(Password));
            sb.Append('@');
        }
        sb.Append(Host.Contains(':') ? $"[{Host}]" : Host);
        if (Port is { } p) sb.Append(':').Append(p);
        return sb.Append(PathAndQuery).ToString();
    }

    private static bool ValidEscapes(string s)
    {
        for (var i = 0; i < s.Length; i++)
            if (s[i] == '%' && !(i + 2 < s.Length && Uri.IsHexDigit(s[i + 1]) && Uri.IsHexDigit(s[i + 2])))
                return false;
        return true;
    }

    private static string? Decode(string s)
    {
        if (!s.Contains('%')) return s;
        if (!ValidEscapes(s)) return null;
        try { return Uri.UnescapeDataString(s); } catch (UriFormatException) { return null; }
    }

    /// <summary>Escapes user information like Go's net/url (only unreserved characters and $&amp;+,;= stay).</summary>
    private static string Escape(string s)
    {
        var sb = new StringBuilder();
        foreach (var b in Encoding.UTF8.GetBytes(s))
        {
            var c = (char)b;
            if (b < 0x80 && (char.IsAsciiLetterOrDigit(c) || "-_.~$&+,;=".Contains(c))) sb.Append(c);
            else sb.Append('%').Append(b.ToString("X2"));
        }
        return sb.ToString();
    }
}
