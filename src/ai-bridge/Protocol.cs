using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Slt.AiBridge;

public static class BridgeJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        WriteIndented = false
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static JsonNode? Parse(string json) => JsonNode.Parse(json, null, new JsonDocumentOptions
    {
        AllowTrailingCommas = false,
        CommentHandling = JsonCommentHandling.Disallow,
        MaxDepth = 64
    });
}

public sealed record BridgeError(string Code, string Message);

public sealed record BridgeEnvelope(
    int SchemaVersion,
    string RequestId,
    string Status,
    JsonNode? Data,
    string[] Warnings,
    BridgeError? Error,
    string[] EvidenceIds)
{
    public const int CurrentSchemaVersion = 1;

    public static BridgeEnvelope Ok(JsonNode? data, string? requestId = null, string[]? warnings = null, string[]? evidenceIds = null) =>
        new(CurrentSchemaVersion, requestId ?? Guid.NewGuid().ToString(), "OK", data, warnings ?? [], null, evidenceIds ?? []);

    public static BridgeEnvelope Fail(string code, string message, string status = "ERROR", string? requestId = null) =>
        new(CurrentSchemaVersion, requestId ?? Guid.NewGuid().ToString(), status, null, [], new(code, message), []);
}

public sealed class BridgeException : Exception
{
    public BridgeException(int exitCode, string code, string message, string status = "ERROR") : base(message)
    {
        ExitCode = exitCode;
        Code = code;
        Status = status;
    }

    public int ExitCode { get; }
    public string Code { get; }
    public string Status { get; }
}

public static class ExitCodes
{
    public const int Success = 0;
    public const int Failure = 1;
    public const int InvalidArguments = 2;
    public const int InvalidSession = 3;
    public const int Forbidden = 4;
    public const int Unavailable = 5;
    public const int Timeout = 6;
    public const int JobFailed = 7;

    public static int ForError(string code) => code switch
    {
        "INVALID_ARGUMENT" or "INVALID_REQUEST" or "INVALID_JSON" => InvalidArguments,
        "INVALID_SESSION" or "SESSION_EXPIRED" or "SESSION_REVOKED" or "CREDENTIAL_ERROR" => InvalidSession,
        "FORBIDDEN" or "SCOPE_DENIED" or "DEVICE_DENIED" => Forbidden,
        "TIMEOUT" => Timeout,
        "JOB_FAILED" => JobFailed,
        "UNAVAILABLE" or "TLS_PIN_MISMATCH" or "HTTP_ERROR" => Unavailable,
        _ => Failure
    };
}

public sealed record SessionAuthorization(string[] Scopes, string[] DeviceIds, string Status)
{
    public void Require(string scope, string? deviceId = null)
    {
        if (Status.Equals("EXPIRED", StringComparison.OrdinalIgnoreCase))
            throw new BridgeException(ExitCodes.InvalidSession, "SESSION_EXPIRED", "A sessão expirou.", "SESSION_EXPIRED");
        if (Status.Equals("REVOKED", StringComparison.OrdinalIgnoreCase))
            throw new BridgeException(ExitCodes.InvalidSession, "SESSION_REVOKED", "A sessão foi revogada.", "SESSION_REVOKED");
        if (!Scopes.Contains(scope, StringComparer.Ordinal))
            throw new BridgeException(ExitCodes.Forbidden, "SCOPE_DENIED", $"A sessão não concede o escopo {scope}.", "FORBIDDEN");
        if (deviceId is not null && !DeviceIds.Contains(deviceId, StringComparer.Ordinal))
            throw new BridgeException(ExitCodes.Forbidden, "DEVICE_DENIED", "O dispositivo não pertence à sessão.", "FORBIDDEN");
    }

    public static SessionAuthorization FromEnvelope(BridgeEnvelope envelope)
    {
        var data = envelope.Data as JsonObject ?? throw new BridgeException(ExitCodes.InvalidSession, "INVALID_SESSION", "Resposta de sessão inválida.");
        var session = data["session"] as JsonObject ?? data;
        var scopes = ReadStrings(session["scopes"]);
        var devices = ReadStrings(session["deviceIds"]);
        var status = session["status"]?.GetValue<string>() ?? "UNKNOWN";
        return new(scopes, devices, status);
    }

    private static string[] ReadStrings(JsonNode? node)
    {
        if (node is not JsonArray array) return [];
        var values = new List<string>();
        foreach (var item in array)
            if (item is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text)) values.Add(text);
        return values.ToArray();
    }
}
