using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Slt.AiBridge;

public sealed class McpServer
{
    public static readonly string[] SupportedProtocolVersions = ["2025-06-18", "2025-03-26", "2024-11-05"];
    private const int MaximumLineBytes = 1024 * 1024;
    private readonly ControllerClient _client;
    private readonly LineReader _reader;
    private readonly StreamWriter _writer;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<string, CancellationTokenSource> _requests = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Task> _tasks = new(StringComparer.Ordinal);
    private volatile bool _initialized;

    public McpServer(ControllerClient client, Stream input, Stream output)
    {
        _client = client;
        _reader = new LineReader(input);
        _writer = new StreamWriter(output, new UTF8Encoding(false), 4096, leaveOpen: true) { AutoFlush = true, NewLine = "\n" };
    }

    public async Task RunAsync(CancellationToken cancellationToken = default)
    {
        try
        {
            while (await _reader.ReadLineAsync(cancellationToken) is string line)
            {
                if (line.Length == 0) continue;
                JsonObject? message;
                try { message = BridgeJson.Parse(line) as JsonObject; }
                catch (JsonException)
                {
                    await WriteAsync(Error(null, -32700, "JSON inválido."), cancellationToken);
                    continue;
                }
                if (message is null)
                {
                    await WriteAsync(Error(null, -32600, "A mensagem JSON-RPC deve ser um objeto."), cancellationToken);
                    continue;
                }
                await DispatchAsync(message, cancellationToken);
            }
        }
        finally
        {
            foreach (var request in _requests.Values) request.Cancel();
            var pending = _tasks.Values.ToArray();
            if (pending.Length > 0) await Task.WhenAll(pending);
            await _writer.FlushAsync(CancellationToken.None);
        }
    }

    private async Task DispatchAsync(JsonObject message, CancellationToken serverCancellation)
    {
        var hasId = message.ContainsKey("id") && message["id"] is not null;
        var id = message["id"];
        if (message["jsonrpc"]?.GetValue<string>() != "2.0" || message["method"]?.GetValue<string>() is not string method ||
            (hasId && id is not JsonValue))
        {
            await WriteAsync(Error(hasId ? id : null, -32600, "JSON-RPC 2.0 inválido."), serverCancellation);
            return;
        }
        if (!hasId)
        {
            if (method == "notifications/initialized") _initialized = true;
            else if (method == "notifications/cancelled") Cancel(message["params"] as JsonObject);
            return;
        }
        var key = id!.ToJsonString();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(serverCancellation);
        if (!_requests.TryAdd(key, linked))
        {
            linked.Dispose();
            await WriteAsync(Error(id, -32600, "ID de requisição já está em uso."), serverCancellation);
            return;
        }
        var task = ExecuteAsync(key, id, method, message["params"] as JsonObject, linked);
        _tasks[key] = task;
        await Task.CompletedTask;
    }

    private async Task ExecuteAsync(string key, JsonNode id, string method, JsonObject? parameters, CancellationTokenSource source)
    {
        try
        {
            JsonObject response;
            try
            {
                response = method switch
                {
                    "initialize" => Result(id, Initialize(parameters)),
                    "ping" => Result(id, []),
                    "tools/list" => Initialized() ? Result(id, ListTools()) : Error(id, -32602, "MCP ainda não foi inicializado."),
                    "tools/call" => Initialized() ? await CallTool(id, parameters, source.Token) : Error(id, -32602, "MCP ainda não foi inicializado."),
                    _ => Error(id, -32601, "Método não encontrado.")
                };
            }
            catch (OperationCanceledException) when (source.IsCancellationRequested) { return; }
            catch (BridgeException error)
            {
                response = Error(id, error.Code == "INVALID_ARGUMENT" ? -32602 : -32603, error.Message);
            }
            catch (Exception)
            {
                response = Error(id, -32603, "Erro interno sanitizado do MCP.");
            }
            if (!source.IsCancellationRequested) await WriteAsync(response, source.Token);
        }
        catch (OperationCanceledException) when (source.IsCancellationRequested) { }
        finally
        {
            _requests.TryRemove(key, out _);
            _tasks.TryRemove(key, out _);
            source.Dispose();
        }
    }

    private JsonObject Initialize(JsonObject? parameters)
    {
        var requested = parameters?["protocolVersion"]?.GetValue<string>();
        var selected = requested is not null && SupportedProtocolVersions.Contains(requested, StringComparer.Ordinal)
            ? requested : SupportedProtocolVersions[0];
        return Result(new JsonObject
        {
            ["protocolVersion"] = selected,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = "slt-ai", ["title"] = "SLT AI Bridge", ["version"] = "1.0.0" },
            ["instructions"] = "Use somente as tools tipadas da sessão. Não aprove ações, execute shell ou solicite credenciais; aprovação humana ocorre no painel SLT."
        });
    }

    private static JsonObject ListTools() => new()
    {
        ["tools"] = new JsonArray(ToolCatalog.All.Select(tool => (JsonNode)tool.ToMcp()).ToArray())
    };

    private async Task<JsonObject> CallTool(JsonNode id, JsonObject? parameters, CancellationToken cancellationToken)
    {
        if (parameters?["name"]?.GetValue<string>() is not string name)
            return Error(id, -32602, "tools/call exige name.");
        if (parameters.ContainsKey("arguments") && parameters["arguments"] is not JsonObject && parameters["arguments"] is not null)
            return Error(id, -32602, "arguments deve ser um objeto.");
        var arguments = parameters["arguments"] as JsonObject ?? [];
        BridgeEnvelope envelope;
        try { envelope = await _client.InvokeAsync(name, arguments, cancellationToken); }
        catch (BridgeException error) { envelope = BridgeEnvelope.Fail(error.Code, error.Message, error.Status); }
        var json = BridgeJson.Serialize(envelope);
        return Result(id, new JsonObject
        {
            ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = json }),
            ["structuredContent"] = BridgeJson.Parse(json),
            ["isError"] = envelope.Error is not null
        });
    }

    private bool Initialized() => _initialized;
    private void Cancel(JsonObject? parameters)
    {
        var id = parameters?["requestId"];
        if (id is not null && _requests.TryGetValue(id.ToJsonString(), out var request)) request.Cancel();
    }

    private async Task WriteAsync(JsonObject response, CancellationToken cancellationToken)
    {
        await _writeLock.WaitAsync(cancellationToken);
        try { await _writer.WriteLineAsync(response.ToJsonString()); }
        finally { _writeLock.Release(); }
    }

    private static JsonObject Result(JsonNode? id, JsonObject result) => new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };
    private static JsonObject Result(JsonObject result) => new() { ["protocolVersion"] = result["protocolVersion"]?.DeepClone(), ["capabilities"] = result["capabilities"]?.DeepClone(), ["serverInfo"] = result["serverInfo"]?.DeepClone(), ["instructions"] = result["instructions"]?.DeepClone() };
    private static JsonObject Error(JsonNode? id, int code, string message) => new()
    {
        ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message }
    };

    private sealed class LineReader(Stream stream)
    {
        private readonly byte[] _one = new byte[1];

        public async Task<string?> ReadLineAsync(CancellationToken cancellationToken)
        {
            using var line = new MemoryStream();
            while (true)
            {
                var read = await stream.ReadAsync(_one, cancellationToken);
                if (read == 0) return line.Length == 0 ? null : Decode(line);
                if (_one[0] == (byte)'\n') return Decode(line);
                line.WriteByte(_one[0]);
                if (line.Length > MaximumLineBytes) throw new IOException("MCP line exceeds limit");
            }
        }

        private static string Decode(MemoryStream line)
        {
            var bytes = line.ToArray();
            var length = bytes.Length > 0 && bytes[^1] == (byte)'\r' ? bytes.Length - 1 : bytes.Length;
            return new UTF8Encoding(false, true).GetString(bytes, 0, length);
        }
    }
}
