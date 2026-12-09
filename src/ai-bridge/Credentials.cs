using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Slt.AiBridge;

public sealed record BridgeCredential(string SessionId, string Endpoint, string ServerPin, string Token)
{
    public void Validate()
    {
        if (!Guid.TryParseExact(SessionId, "D", out _))
            throw new BridgeException(ExitCodes.InvalidSession, "CREDENTIAL_ERROR", "O identificador da sessão é inválido.");
        if (!Uri.TryCreate(Endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps ||
            !IsLoopbackHost(uri.Host) || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0 || !string.IsNullOrEmpty(uri.UserInfo))
            throw new BridgeException(ExitCodes.InvalidSession, "CREDENTIAL_ERROR", "O endpoint da credencial deve ser HTTPS loopback, sem caminho, consulta ou dados de usuário.");
        if (ServerPin.Length != 64 || !ServerPin.All(Uri.IsHexDigit))
            throw new BridgeException(ExitCodes.InvalidSession, "CREDENTIAL_ERROR", "O pin SHA-256 do servidor é inválido.");
        if (Token.Length != 70 || !Token.StartsWith("sltai_", StringComparison.Ordinal) || !Token.AsSpan(6).ToString().All(Uri.IsHexDigit))
            throw new BridgeException(ExitCodes.InvalidSession, "CREDENTIAL_ERROR", "A credencial protegida está malformada.");
    }

    public static bool IsLoopbackHost(string host) =>
        host.Equals("localhost", StringComparison.OrdinalIgnoreCase) || host == "127.0.0.1" || host == "[::1]" || host == "::1";
}

public static class CredentialStore
{
    private const int MaxFileBytes = 64 * 1024;
    private static readonly byte[] Entropy = "SLT Disk Manager AI session credential v1"u8.ToArray();

    public static string DefaultPath(string sessionId, string? localApplicationData = null)
    {
        if (!Guid.TryParseExact(sessionId, "D", out var id))
            throw new BridgeException(ExitCodes.InvalidArguments, "INVALID_ARGUMENT", "--session deve ser um GUID.");
        var root = localApplicationData ?? Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(root))
            throw new BridgeException(ExitCodes.InvalidSession, "CREDENTIAL_ERROR", "LocalApplicationData não está disponível.");
        return Path.Combine(root, "SLT Disk Manager", "AI", "sessions", id.ToString("D") + ".json");
    }

    public static string ResolvePath(string sessionId, string? explicitPath, string? localApplicationData = null) =>
        string.IsNullOrWhiteSpace(explicitPath) ? DefaultPath(sessionId, localApplicationData) : Path.GetFullPath(explicitPath);

    public static BridgeCredential Load(string sessionId, string? explicitPath, string? localApplicationData = null, string? endpointOverride = null, string? pinOverride = null)
    {
        if (!OperatingSystem.IsWindows())
            throw new BridgeException(ExitCodes.InvalidSession, "CREDENTIAL_ERROR", "Esta entrega exige DPAPI CurrentUser; o armazenamento protegido não está disponível neste sistema.");
        if (!Guid.TryParseExact(sessionId, "D", out var normalizedSessionId))
            throw new BridgeException(ExitCodes.InvalidArguments, "INVALID_ARGUMENT", "--session deve ser um GUID.");
        var path = ResolvePath(sessionId, explicitPath, localApplicationData);
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= 0 || info.Length > MaxFileBytes)
                throw new BridgeException(ExitCodes.InvalidSession, "CREDENTIAL_ERROR", "Arquivo de credencial ausente ou inválido.");
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var file = JsonSerializer.Deserialize<CredentialFile>(stream, BridgeJson.Options) ??
                throw new BridgeException(ExitCodes.InvalidSession, "CREDENTIAL_ERROR", "Arquivo de credencial inválido.");
            if (file.SchemaVersion != 1 || !Guid.TryParseExact(file.SessionId, "D", out var fileSessionId) || fileSessionId != normalizedSessionId)
                throw new BridgeException(ExitCodes.InvalidSession, "CREDENTIAL_ERROR", "A credencial não corresponde à sessão solicitada.");
            var legacyPanelFormat = !string.IsNullOrWhiteSpace(file.ProtectedCredential);
            if (!legacyPanelFormat && file.Protection != "DPAPI_CURRENT_USER")
                throw new BridgeException(ExitCodes.InvalidSession, "CREDENTIAL_ERROR", "Proteção de credencial desconhecida.");
            var protectedText = legacyPanelFormat ? file.ProtectedCredential! : file.ProtectedPayload;
            if (string.IsNullOrWhiteSpace(protectedText)) throw new FormatException();
            var protectedBytes = Convert.FromBase64String(protectedText);
            try
            {
                var clearBytes = Dpapi.Unprotect(protectedBytes, Entropy);
                try
                {
                    var token = legacyPanelFormat
                        ? Encoding.UTF8.GetString(clearBytes)
                        : JsonSerializer.Deserialize<CredentialPayload>(clearBytes, BridgeJson.Options)?.Token ?? "";
                    var endpoint = endpointOverride ?? file.Endpoint ?? (legacyPanelFormat ? "https://127.0.0.1:7443/" : null);
                    var pin = pinOverride ?? file.ServerPin;
                    if (endpoint is null || pin is null)
                        throw new BridgeException(ExitCodes.InvalidSession, "CREDENTIAL_ERROR", "O arquivo do painel requer os metadados públicos --endpoint e --server-pin; o token continua somente no arquivo protegido.");
                    var credential = new BridgeCredential(sessionId, endpoint, pin, token);
                    credential.Validate();
                    return credential;
                }
                finally { CryptographicOperations.ZeroMemory(clearBytes); }
            }
            finally { CryptographicOperations.ZeroMemory(protectedBytes); }
        }
        catch (BridgeException) { throw; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or CryptographicException or JsonException or FormatException)
        {
            throw new BridgeException(ExitCodes.InvalidSession, "CREDENTIAL_ERROR", "Não foi possível ler e desproteger a credencial local.");
        }
    }

    public static void Save(BridgeCredential credential, string path)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("DPAPI CurrentUser está disponível somente no Windows.");
        credential.Validate();
        var fullPath = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(fullPath)!);
        var clearBytes = JsonSerializer.SerializeToUtf8Bytes(new CredentialPayload(credential.Token), BridgeJson.Options);
        byte[]? protectedBytes = null;
        try
        {
            protectedBytes = Dpapi.Protect(clearBytes, Entropy);
            var file = new CredentialFile(1, credential.SessionId, credential.Endpoint, credential.ServerPin.ToLowerInvariant(),
                "DPAPI_CURRENT_USER", Convert.ToBase64String(protectedBytes), null);
            var temporary = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    JsonSerializer.Serialize(stream, file, BridgeJson.Options);
                    stream.Flush(true);
                }
                File.Move(temporary, fullPath, true);
            }
            finally { if (File.Exists(temporary)) File.Delete(temporary); }
        }
        finally
        {
            CryptographicOperations.ZeroMemory(clearBytes);
            if (protectedBytes is not null) CryptographicOperations.ZeroMemory(protectedBytes);
        }
    }

    private sealed record CredentialFile(int SchemaVersion, string SessionId, string? Endpoint, string? ServerPin, string? Protection, string? ProtectedPayload, string? ProtectedCredential);
    private sealed record CredentialPayload(string Token);
}
