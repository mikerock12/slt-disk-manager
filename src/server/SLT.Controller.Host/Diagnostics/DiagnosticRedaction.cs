using System.Text.Json;
using System.Text.RegularExpressions;

namespace Slt.Controller;

public static partial class DiagnosticRedaction
{
    private static readonly string[] ForbiddenKeys = ["commandline", "command", "arguments", "path", "filename", "username", "user", "password", "token", "secret", "privatekey", "certificate", "serial", "serialnumber", "ssid", "ipaddress", "macaddress"];

    public static string Text(string? value, int maximum = 512)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        var text = ControlCharacters().Replace(value, " ");
        text = WindowsUserPath().Replace(text, @"C:\Users\<redigido>");
        text = UnixHomePath().Replace(text, "/home/<redigido>");
        text = ExternalAddress().Replace(text, "<endereço-redigido>");
        text = HexSecret().Replace(text, "<segredo-redigido>");
        return text.Length <= maximum ? text : text[..maximum] + "…";
    }

    public static JsonElement SanitizeJson(JsonElement element)
    {
        var value = Sanitize(element, "");
        return JsonSerializer.SerializeToElement(value, Wire.Json);
    }

    private static object? Sanitize(JsonElement element, string key)
    {
        if (ForbiddenKeys.Any(forbidden => key.Replace("_", "").Replace("-", "").Equals(forbidden, StringComparison.OrdinalIgnoreCase))) return "<redigido>";
        return element.ValueKind switch
        {
            JsonValueKind.Object => element.EnumerateObject().ToDictionary(p => p.Name, p => Sanitize(p.Value, p.Name)),
            JsonValueKind.Array => element.EnumerateArray().Select(item => Sanitize(item, key)).ToArray(),
            JsonValueKind.String => Text(element.GetString(), 1024),
            JsonValueKind.Number => element.TryGetDouble(out var number) && double.IsFinite(number) ? number : null,
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            _ => null
        };
    }

    public static TechnicalEvent Event(TechnicalEvent item) => item with
    {
        Channel = Text(item.Channel, 128), EventId = Text(item.EventId, 64), Level = Text(item.Level, 32),
        Provider = Text(item.Provider, 160), Message = Text(item.Message)
    };

    [GeneratedRegex(@"[\x00-\x08\x0B\x0C\x0E-\x1F\x7F]")]
    private static partial Regex ControlCharacters();
    [GeneratedRegex(@"[A-Za-z]:\\Users\\[^\\\s]+", RegexOptions.IgnoreCase)]
    private static partial Regex WindowsUserPath();
    [GeneratedRegex(@"/home/[^/\s]+", RegexOptions.IgnoreCase)]
    private static partial Regex UnixHomePath();
    [GeneratedRegex(@"\b(?:\d{1,3}\.){3}\d{1,3}\b")]
    private static partial Regex ExternalAddress();
    [GeneratedRegex(@"\b(?:[A-Fa-f0-9]{48,}|sltai_[A-Za-z0-9_-]+|Bearer\s+\S+)\b")]
    private static partial Regex HexSecret();
}
