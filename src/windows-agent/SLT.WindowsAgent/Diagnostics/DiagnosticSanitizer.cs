using System.Text;
using System.Text.RegularExpressions;

namespace SLT.WindowsAgent;

public static partial class DiagnosticSanitizer
{
    public static string Text(string? value, int maxLength = 512)
    {
        if (string.IsNullOrEmpty(value)) return "";
        value = ControlRegex().Replace(value, " ");
        value = UrlRegex().Replace(value, "[URL]");
        value = SecretRegex().Replace(value, "$1[REDACTED]");
        value = Ipv4Regex().Replace(value, "[IP]");
        value = Ipv6Regex().Replace(value, "[IP]");
        value = PathRegex().Replace(value, "[PATH]");
        value = DevicePathRegex().Replace(value, "[DEVICE_PATH]");
        value = EmailRegex().Replace(value, "[IDENTITY]");
        value = AccountRegex().Replace(value, "[IDENTITY]");
        value = WhitespaceRegex().Replace(value, " ").Trim();
        return value.Length <= maxLength ? value : value[..maxLength] + "…";
    }

    public static string Identifier(string? value, int maxLength = 128)
    {
        var sanitized = Text(value, maxLength);
        var builder = new StringBuilder(Math.Min(sanitized.Length, maxLength));
        foreach (var character in sanitized)
        {
            if (builder.Length >= maxLength) break;
            builder.Append(char.IsLetterOrDigit(character) || character is '.' or '_' or '-' ? character : '_');
        }
        return builder.ToString();
    }

    [GeneratedRegex(@"[\x00-\x1F\x7F]+", RegexOptions.CultureInvariant)]
    private static partial Regex ControlRegex();
    [GeneratedRegex(@"(?i)\bhttps?://[^\s<>""']+", RegexOptions.CultureInvariant)]
    private static partial Regex UrlRegex();
    [GeneratedRegex(@"(?i)\b(token|password|passwd|secret|api[_-]?key|authorization)\s*[:=]\s*([^\s,;]+)", RegexOptions.CultureInvariant)]
    private static partial Regex SecretRegex();
    [GeneratedRegex(@"(?i)(?:[a-z]:\\|\\\\)[^\s\r\n<>|""']+", RegexOptions.CultureInvariant)]
    private static partial Regex PathRegex();
    [GeneratedRegex(@"(?i)\\(?:device|globalroot)\\[^\s\r\n<>|""']+", RegexOptions.CultureInvariant)]
    private static partial Regex DevicePathRegex();
    [GeneratedRegex(@"\b[A-Z0-9._%+-]+@[A-Z0-9.-]+\.[A-Z]{2,}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex EmailRegex();
    [GeneratedRegex(@"\b[A-Z0-9._-]+\\[A-Z0-9._$-]+\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex AccountRegex();
    [GeneratedRegex(@"(?<![0-9A-Fa-f:.])(?:\d{1,3}\.){3}\d{1,3}(?![0-9A-Fa-f:.])", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv4Regex();
    [GeneratedRegex(@"(?<![0-9A-Fa-f:])(?:[0-9A-Fa-f]{1,4}:){2,7}[0-9A-Fa-f]{0,4}(?![0-9A-Fa-f:])", RegexOptions.CultureInvariant)]
    private static partial Regex Ipv6Regex();
    [GeneratedRegex(@"\s+", RegexOptions.CultureInvariant)]
    private static partial Regex WhitespaceRegex();
}
