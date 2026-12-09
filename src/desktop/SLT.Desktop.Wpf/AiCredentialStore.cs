using System.IO;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace SLT.Desktop;

public sealed class AiCredentialStore
{
    private static readonly byte[] Entropy = "SLT Disk Manager AI session credential v1"u8.ToArray();
    private readonly string _directory;

    public AiCredentialStore(string? directory = null)
    {
        _directory = directory ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "SLT Disk Manager", "AI", "sessions");
    }

    public string DirectoryPath => _directory;

    public string PathFor(string sessionId)
    {
        if (!Guid.TryParse(sessionId, out var id)) throw new InvalidOperationException("A sessão retornada pelo Controller não possui um ID válido.");
        return Path.Combine(_directory, id.ToString("D") + ".json");
    }

    public string Save(string sessionId, string credential, string endpoint, string serverPin)
    {
        if (string.IsNullOrWhiteSpace(credential)) throw new InvalidOperationException("O Controller não devolveu a credencial da sessão.");
        if (!Uri.TryCreate(endpoint.Trim(), UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !(uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || uri.Host is "127.0.0.1" or "::1" or "[::1]") || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.UserInfo.Length != 0)
            throw new InvalidOperationException("O endpoint da sessão deve ser HTTPS loopback, sem caminho ou consulta.");
        if (serverPin.Length != 64 || !serverPin.All(Uri.IsHexDigit)) throw new InvalidOperationException("O pin público do servidor é inválido.");
        var path = PathFor(sessionId);
        Directory.CreateDirectory(_directory);
        Restrict(new DirectoryInfo(_directory));
        var plain = Encoding.UTF8.GetBytes(credential);
        try
        {
            var encrypted = ProtectedData.Protect(plain, Entropy, DataProtectionScope.CurrentUser);
            var document = JsonSerializer.Serialize(new StoredCredential(1, Guid.Parse(sessionId).ToString("D"), Convert.ToBase64String(encrypted), uri.GetLeftPart(UriPartial.Authority) + "/", serverPin.ToLowerInvariant()), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None)) stream.Write(Encoding.UTF8.GetBytes(document));
            Restrict(new FileInfo(path));
            CryptographicOperations.ZeroMemory(encrypted);
            return path;
        }
        finally { CryptographicOperations.ZeroMemory(plain); }
    }

    public bool IsValid(string sessionId)
    {
        var path = PathFor(sessionId);
        if (!File.Exists(path)) return false;
        try
        {
            var stored = JsonSerializer.Deserialize<StoredCredential>(File.ReadAllText(path), new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (stored is null || stored.SchemaVersion != 1 || !string.Equals(stored.SessionId, Guid.Parse(sessionId).ToString("D"), StringComparison.OrdinalIgnoreCase) ||
                stored.Endpoint is null || stored.ServerPin is not { Length: 64 }) return false;
            var encrypted = Convert.FromBase64String(stored.ProtectedCredential);
            var plain = ProtectedData.Unprotect(encrypted, Entropy, DataProtectionScope.CurrentUser);
            var valid = plain.Length > 0;
            CryptographicOperations.ZeroMemory(plain);
            CryptographicOperations.ZeroMemory(encrypted);
            return valid;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or CryptographicException or FormatException or JsonException) { return false; }
    }

    public void Delete(string sessionId)
    {
        var path = PathFor(sessionId);
        if (File.Exists(path)) File.Delete(path);
    }

    private static void Restrict(DirectoryInfo directory)
    {
        var security = directory.GetAccessControl();
        security.SetAccessRuleProtection(true, false);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules) security.RemoveAccessRuleAll(rule);
        security.AddAccessRule(new FileSystemAccessRule(GetCurrentUser(), FileSystemRights.FullControl, AccessControlType.Allow));
        directory.SetAccessControl(security);
    }

    private static void Restrict(FileInfo file)
    {
        var security = file.GetAccessControl();
        security.SetAccessRuleProtection(true, false);
        var rules = security.GetAccessRules(true, true, typeof(SecurityIdentifier));
        foreach (FileSystemAccessRule rule in rules) security.RemoveAccessRuleAll(rule);
        security.AddAccessRule(new FileSystemAccessRule(GetCurrentUser(), FileSystemRights.FullControl, AccessControlType.Allow));
        file.SetAccessControl(security);
    }

    private static SecurityIdentifier GetCurrentUser() => WindowsIdentity.GetCurrent().User ?? throw new InvalidOperationException("Não foi possível identificar o usuário atual para proteger a credencial.");
    private sealed record StoredCredential(int SchemaVersion, string SessionId, string ProtectedCredential, string? Endpoint = null, string? ServerPin = null);
}
