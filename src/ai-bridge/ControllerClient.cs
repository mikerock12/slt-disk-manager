using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Slt.AiBridge;

public sealed class ControllerClient : IDisposable
{
    private const int MaximumResponseBytes = 16 * 1024 * 1024;
    private readonly BridgeCredential _credential;
    private readonly HttpClient _http;
    private SessionAuthorization? _authorization;

    public ControllerClient(BridgeCredential credential, TimeSpan? timeout = null)
    {
        _credential = credential;
        _credential.Validate();
        var expectedPin = Convert.FromHexString(_credential.ServerPin);
        var handler = new HttpClientHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            AutomaticDecompression = DecompressionMethods.None,
            CheckCertificateRevocationList = false
        };
        handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) =>
        {
            if (certificate is null) return false;
            var actual = SHA256.HashData(certificate.Export(X509ContentType.Cert));
            return CryptographicOperations.FixedTimeEquals(actual, expectedPin);
        };
        _http = new HttpClient(handler, true) { BaseAddress = new Uri(_credential.Endpoint), Timeout = System.Threading.Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _credential.Token);
        _http.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        _http.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("slt-ai", "1.0"));
        Timeout = timeout ?? TimeSpan.FromSeconds(30);
    }

    public TimeSpan Timeout { get; }

    public async Task<BridgeEnvelope> InvokeAsync(string toolName, JsonObject? arguments, CancellationToken cancellationToken = default)
    {
        var invocation = ToolCatalog.Prepare(toolName, arguments);
        if (toolName == "slt_session_info")
        {
            var session = await SendEnvelopeAsync(invocation, cancellationToken);
            _authorization = SessionAuthorization.FromEnvelope(session);
            return session;
        }
        _authorization ??= SessionAuthorization.FromEnvelope(await SendEnvelopeAsync(ToolCatalog.Prepare("slt_session_info", null), cancellationToken));
        _authorization.Require(invocation.Definition.Scope, invocation.DeviceId);
        var response = await SendAsync(invocation, cancellationToken);
        var envelope = NormalizeData(invocation, ParseEnvelope(response.Content, _credential.Token));
        ValidateReturnedDevices(invocation, envelope);
        envelope = FilterDevices(invocation, envelope);
        if (invocation.Advisory is not null) envelope = envelope with { Warnings = [.. envelope.Warnings, invocation.Advisory] };
        ThrowEnvelopeError(envelope);
        ThrowJobFailure(invocation, envelope);
        return envelope;
    }

    public async Task<BridgeEnvelope> ExportReportAsync(string runId, string format, CancellationToken cancellationToken = default)
    {
        var arguments = new JsonObject { ["runId"] = runId };
        var invocation = ToolCatalog.Prepare("slt_get_report", arguments);
        _authorization ??= SessionAuthorization.FromEnvelope(await SendEnvelopeAsync(ToolCatalog.Prepare("slt_session_info", null), cancellationToken));
        _authorization.Require(invocation.Definition.Scope);
        var normalized = format.ToUpperInvariant();
        if (normalized is not ("JSON" or "CSV" or "HTML"))
            throw new BridgeException(ExitCodes.InvalidArguments, "INVALID_ARGUMENT", "--format deve ser JSON, CSV ou HTML.");
        var path = invocation.Path + "?format=" + normalized.ToLowerInvariant();
        var response = await SendAsync(invocation with { Path = path, ReportFormat = normalized }, cancellationToken);
        if (normalized == "JSON" || response.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            var envelope = ParseEnvelope(response.Content, _credential.Token);
            ThrowEnvelopeError(envelope);
            return envelope;
        }
        var content = Encoding.UTF8.GetString(response.Content);
        return BridgeEnvelope.Ok(new JsonObject
        {
            ["format"] = normalized,
            ["mediaType"] = response.ContentType,
            ["fileName"] = $"slt-report-{runId}.{normalized.ToLowerInvariant()}",
            ["content"] = content,
            ["bytesWritten"] = response.Content.Length,
            ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(response.Content))
        });
    }

    private async Task<BridgeEnvelope> SendEnvelopeAsync(ToolInvocation invocation, CancellationToken cancellationToken)
    {
        var response = await SendAsync(invocation, cancellationToken);
        var envelope = ParseEnvelope(response.Content, _credential.Token);
        if (invocation.Definition.Name == "slt_session_info" && envelope.Status is "ERROR" or "SESSION_EXPIRED" or "SESSION_REVOKED")
            ThrowEnvelopeError(envelope);
        return envelope;
    }

    private async Task<HttpResponseData> SendAsync(ToolInvocation invocation, CancellationToken cancellationToken)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(Timeout);
        try
        {
            using var request = new HttpRequestMessage(new HttpMethod(invocation.Method), invocation.Path);
            if (invocation.Body is not null)
            {
                request.Content = new ByteArrayContent(Encoding.UTF8.GetBytes(invocation.Body.ToJsonString()));
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
            }
            using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            var content = await ReadBoundedAsync(response.Content, timeout.Token);
            var contentType = response.Content.Headers.ContentType?.MediaType ?? "application/octet-stream";
            if (!response.IsSuccessStatusCode)
                throw HttpError(response.StatusCode, content, contentType);
            return new(content, contentType);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new BridgeException(ExitCodes.Timeout, "TIMEOUT", "A chamada ao Controller excedeu o tempo limite.", "TIMEOUT");
        }
        catch (HttpRequestException)
        {
            throw new BridgeException(ExitCodes.Unavailable, "UNAVAILABLE", "Não foi possível estabelecer uma conexão HTTPS loopback com pin válido.", "UNAVAILABLE");
        }
        catch (IOException)
        {
            throw new BridgeException(ExitCodes.Unavailable, "UNAVAILABLE", "A resposta do Controller foi interrompida ou excedeu o limite.", "UNAVAILABLE");
        }
    }

    private static async Task<byte[]> ReadBoundedAsync(HttpContent content, CancellationToken cancellationToken)
    {
        if (content.Headers.ContentLength > MaximumResponseBytes)
            throw new IOException("Response too large");
        await using var stream = await content.ReadAsStreamAsync(cancellationToken);
        var buffer = new byte[81920];
        using var output = new MemoryStream();
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) break;
            if (output.Length + read > MaximumResponseBytes) throw new IOException("Response too large");
            output.Write(buffer, 0, read);
        }
        return output.ToArray();
    }

    private BridgeException HttpError(HttpStatusCode statusCode, byte[] content, string contentType)
    {
        if (contentType.Contains("json", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                var raw = JsonNode.Parse(content);
                if (raw is JsonObject rawObject && rawObject["error"] is JsonValue rawError && rawError.TryGetValue<string>(out var rawMessage))
                {
                    var code = (int)statusCode switch { 400 or 422 => "INVALID_REQUEST", 401 => "INVALID_SESSION", 403 => "FORBIDDEN", 408 or 504 => "TIMEOUT", 409 => "JOB_FAILED", _ => "HTTP_ERROR" };
                    var exit = (int)statusCode switch { 400 or 422 => ExitCodes.InvalidArguments, 401 => ExitCodes.InvalidSession, 403 => ExitCodes.Forbidden, 408 or 504 => ExitCodes.Timeout, 409 => ExitCodes.JobFailed, _ => ExitCodes.Unavailable };
                    return new(exit, code, rawMessage[..Math.Min(rawMessage.Length, 2000)].Replace(_credential.Token, "[REDACTED]", StringComparison.Ordinal));
                }
                var envelope = ParseEnvelope(content, _credential.Token);
                var error = envelope.Error;
                if (error is not null)
                {
                    var code = error.Code;
                    var exit = (int)statusCode switch
                    {
                        400 or 422 => ExitCodes.InvalidArguments,
                        401 => ExitCodes.InvalidSession,
                        403 => ExitCodes.Forbidden,
                        408 or 504 => ExitCodes.Timeout,
                        _ => ExitCodes.ForError(code)
                    };
                    return new(exit, code, error.Message, envelope.Status == "OK" ? "ERROR" : envelope.Status);
                }
            }
            catch (BridgeException error) when (error.Code == "INVALID_RESPONSE") { }
        }
        var (exitCode, defaultCode, message) = (int)statusCode switch
        {
            400 or 422 => (ExitCodes.InvalidArguments, "INVALID_REQUEST", "O Controller rejeitou os parâmetros."),
            401 => (ExitCodes.InvalidSession, "INVALID_SESSION", "A credencial ou sessão não é válida."),
            403 => (ExitCodes.Forbidden, "FORBIDDEN", "A sessão não autoriza esta operação."),
            404 => (ExitCodes.Unavailable, "UNAVAILABLE", "O recurso não foi encontrado ou a rota AI ainda não está disponível."),
            408 or 504 => (ExitCodes.Timeout, "TIMEOUT", "O Controller atingiu o tempo limite."),
            409 => (ExitCodes.JobFailed, "JOB_FAILED", "O Controller recusou a operação pelo estado atual do job."),
            _ => (ExitCodes.Unavailable, "HTTP_ERROR", "O Controller respondeu com erro HTTP " + (int)statusCode + ".")
        };
        return new(exitCode, defaultCode, message);
    }

    private static BridgeEnvelope ParseEnvelope(byte[] bytes, string token)
    {
        try
        {
            var parsed = JsonNode.Parse(bytes, null, new JsonDocumentOptions { MaxDepth = 64, AllowTrailingCommas = false, CommentHandling = JsonCommentHandling.Disallow });
            if (parsed is not JsonObject root || !root.ContainsKey("requestId") || !root.ContainsKey("status"))
            {
                var rawEvidence = parsed is JsonObject rawRoot && rawRoot["evidenceIds"] is JsonArray ids ? StringArray(ids) : [];
                var rawWarnings = parsed is JsonObject warningRoot && warningRoot["warnings"] is JsonArray warningArray ? StringArray(warningArray) : [];
                return BridgeEnvelope.Ok(parsed, warnings: rawWarnings, evidenceIds: rawEvidence);
            }
            if (root["schemaVersion"]?.GetValue<int>() != 1 || root["requestId"]?.GetValue<string>() is not { Length: > 0 and <= 128 } requestId ||
                root["status"]?.GetValue<string>() is not { Length: > 0 and <= 64 } status || !root.ContainsKey("data"))
                throw new JsonException();
            var warnings = StringArray(root["warnings"]);
            var evidenceIds = StringArray(root["evidenceIds"]);
            BridgeError? error = null;
            if (root["error"] is JsonObject errorObject)
            {
                var code = errorObject["code"]?.GetValue<string>();
                var message = errorObject["message"]?.GetValue<string>();
                if (string.IsNullOrWhiteSpace(code) || message is null) throw new JsonException();
                error = new(code[..Math.Min(code.Length, 128)], message[..Math.Min(message.Length, 2000)].Replace(token, "[REDACTED]", StringComparison.Ordinal));
            }
            else if (root["error"] is not null) throw new JsonException();
            return new(1, requestId, status, root["data"]?.DeepClone(), warnings, error, evidenceIds);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException or FormatException)
        {
            throw new BridgeException(ExitCodes.Unavailable, "INVALID_RESPONSE", "O Controller retornou um envelope JSON inválido.", "UNAVAILABLE");
        }
    }

    private static string[] StringArray(JsonNode? node)
    {
        if (node is not JsonArray array || array.Count > 1000) throw new JsonException();
        var values = new string[array.Count];
        for (var i = 0; i < values.Length; i++)
        {
            values[i] = array[i]?.GetValue<string>() ?? throw new JsonException();
            if (values[i].Length > 2000) throw new JsonException();
        }
        return values;
    }

    private static void ThrowEnvelopeError(BridgeEnvelope envelope)
    {
        if (envelope.Error is null && envelope.Status.Equals("OK", StringComparison.OrdinalIgnoreCase)) return;
        var code = envelope.Error?.Code ?? (envelope.Status.Contains("JOB", StringComparison.OrdinalIgnoreCase) || envelope.Status == "FAILED" ? "JOB_FAILED" : "UNAVAILABLE");
        throw new BridgeException(ExitCodes.ForError(code), code, envelope.Error?.Message ?? "A operação não foi concluída.", envelope.Status);
    }

    private void ValidateReturnedDevices(ToolInvocation invocation, BridgeEnvelope envelope)
    {
        if (invocation.Definition.Name != "slt_list_devices" || _authorization is null || envelope.Data is null) return;
        var array = envelope.Data as JsonArray ?? envelope.Data["devices"] as JsonArray;
        if (array is null) return;
        foreach (var item in array)
            if (item is JsonObject device && device["id"]?.GetValue<string>() is string id && !_authorization.DeviceIds.Contains(id, StringComparer.Ordinal))
                throw new BridgeException(ExitCodes.Forbidden, "DEVICE_DENIED", "O Controller retornou um dispositivo fora do escopo da sessão.", "FORBIDDEN");
    }

    private static BridgeEnvelope NormalizeData(ToolInvocation invocation, BridgeEnvelope envelope)
    {
        if (invocation.Definition.Name is not ("slt_start_diagnostics" or "slt_get_process_summary" or "slt_get_event_summary") || envelope.Data is not JsonObject run) return envelope;
        var data = run.DeepClone().AsObject();
        if (data["runId"] is null && data["id"] is JsonNode id) data["runId"] = id.DeepClone();
        if (data["jobId"] is null && data["currentJobId"] is JsonNode jobId) data["jobId"] = jobId.DeepClone();
        if (data["estimateSeconds"] is null && data["durationSeconds"] is JsonNode duration) data["estimateSeconds"] = duration.DeepClone();
        return envelope with { Data = data };
    }

    private static void ThrowJobFailure(ToolInvocation invocation, BridgeEnvelope envelope)
    {
        if (invocation.Definition.Name != "slt_get_job" || envelope.Data is not JsonObject job) return;
        var state = job["state"]?.GetValue<string>();
        if (state is "FAILED" or "INTERRUPTED")
            throw new BridgeException(ExitCodes.JobFailed, "JOB_FAILED", "O job terminou com estado " + state + ".", state);
    }

    private static BridgeEnvelope FilterDevices(ToolInvocation invocation, BridgeEnvelope envelope)
    {
        if (invocation.Definition.Name != "slt_list_devices" || envelope.Data is null || !invocation.Path.Contains("state=", StringComparison.Ordinal)) return envelope;
        var query = invocation.Path[(invocation.Path.IndexOf('?') + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries);
        var state = query.Select(item => item.Split('=', 2)).FirstOrDefault(parts => parts.Length == 2 && parts[0] == "state")?[1];
        if (state is null) return envelope;
        state = Uri.UnescapeDataString(state);
        var array = envelope.Data as JsonArray ?? envelope.Data["devices"] as JsonArray;
        if (array is null) return envelope;
        var filtered = new JsonArray(array.Where(item => item is JsonObject device && MatchesDeviceState(device, state)).Select(item => item!.DeepClone()).ToArray());
        if (envelope.Data is JsonArray) return envelope with { Data = filtered };
        var data = envelope.Data.DeepClone().AsObject(); data["devices"] = filtered;
        return envelope with { Data = data };
    }

    private static bool MatchesDeviceState(JsonObject device, string state)
    {
        if (device["state"]?.GetValue<string>() is string direct && direct.Equals(state, StringComparison.OrdinalIgnoreCase)) return true;
        if (device["mode"]?.GetValue<string>() is string mode && mode.Equals(state, StringComparison.OrdinalIgnoreCase)) return true;
        if (device["trustStatus"]?.GetValue<string>() is string trust && trust.Equals(state, StringComparison.OrdinalIgnoreCase)) return true;
        var onlineState = state.StartsWith("ONLINE", StringComparison.OrdinalIgnoreCase) ? true : state.Equals("OFFLINE", StringComparison.OrdinalIgnoreCase) ? false : (bool?)null;
        if (onlineState is null || !DateTimeOffset.TryParse(device["lastSeenAtUtc"]?.GetValue<string>(), out var lastSeen)) return false;
        var online = lastSeen > DateTimeOffset.UtcNow.AddSeconds(-45);
        if (onlineState.Value && state.Contains('_'))
        {
            var expectedMode = state[(state.IndexOf('_') + 1)..];
            if (!string.Equals(device["mode"]?.GetValue<string>(), expectedMode, StringComparison.OrdinalIgnoreCase)) return false;
        }
        return online == onlineState.Value;
    }

    public void Dispose() => _http.Dispose();

    private sealed record HttpResponseData(byte[] Content, string ContentType);
}
