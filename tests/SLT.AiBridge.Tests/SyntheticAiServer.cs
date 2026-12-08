using System.Collections.Concurrent;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json.Nodes;

namespace Slt.AiBridge.Tests;

public sealed record SyntheticRequest(string Method, string Path, string Body, bool Authorized);
public sealed record SyntheticResponse(int Status, string ContentType, byte[] Body, string? Location = null)
{
    public static SyntheticResponse Json(JsonNode? data, string status = "OK", BridgeError? error = null) =>
        new(200, "application/json", Encoding.UTF8.GetBytes(BridgeJson.Serialize(BridgeEnvelope.Ok(data, warnings: [], evidenceIds: []) with { Status = status, Error = error })));
}

public sealed class SyntheticAiServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly X509Certificate2 _certificate;
    private readonly string _token;
    private readonly CancellationTokenSource _stop = new();
    private readonly Task _acceptLoop;

    public SyntheticAiServer(string token, Guid sessionId, Guid deviceId)
    {
        _token = token;
        SessionId = sessionId;
        DeviceId = deviceId;
        using var key = RSA.Create(2048);
        var request = new CertificateRequest("CN=localhost", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, false));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature | X509KeyUsageFlags.KeyEncipherment, false));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid("1.3.6.1.5.5.7.3.1")], false));
        var san = new SubjectAlternativeNameBuilder(); san.AddDnsName("localhost"); san.AddIpAddress(IPAddress.Loopback); san.AddIpAddress(IPAddress.IPv6Loopback);
        request.CertificateExtensions.Add(san.Build());
        using var ephemeral = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(2));
        _certificate = X509CertificateLoader.LoadPkcs12(ephemeral.Export(X509ContentType.Pfx), null, X509KeyStorageFlags.Exportable);
        _listener.Start();
        Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        Pin = Convert.ToHexStringLower(SHA256.HashData(_certificate.Export(X509ContentType.Cert)));
        _acceptLoop = AcceptLoop();
    }

    public Guid SessionId { get; }
    public Guid DeviceId { get; }
    public int Port { get; }
    public string Pin { get; }
    public string Endpoint => $"https://127.0.0.1:{Port}/";
    public ConcurrentQueue<SyntheticRequest> Requests { get; } = new();
    public string[] Scopes { get; set; } = ["inventory:read", "power:read", "sensors:read", "diagnostics:run", "jobs:read", "jobs:cancel", "metrics:read", "processes:read", "events:read", "findings:read", "actions:propose", "reports:read"];
    public TimeSpan DevicesDelay { get; set; }
    public bool FailJob { get; set; }
    public bool RedirectSession { get; set; }
    public bool RawResponses { get; set; }
    public Exception? LastError { get; private set; }

    private async Task AcceptLoop()
    {
        try
        {
            while (!_stop.IsCancellationRequested)
            {
                var socket = await _listener.AcceptTcpClientAsync(_stop.Token);
                _ = Handle(socket);
            }
        }
        catch (Exception error) when (error is OperationCanceledException or ObjectDisposedException or SocketException) { }
    }

    private async Task Handle(TcpClient client)
    {
        try
        {
            using (client)
            {
                await using var tls = new SslStream(client.GetStream());
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions { ServerCertificate = _certificate, ClientCertificateRequired = false }, _stop.Token);
                var (method, path, headers, body) = await ReadRequest(tls, _stop.Token);
                var authorized = headers.TryGetValue("authorization", out var authorization) && authorization == "Bearer " + _token;
                headers.Clear();
                var request = new SyntheticRequest(method, path, Encoding.UTF8.GetString(body), authorized);
                Requests.Enqueue(request);
                var response = await Route(request);
                if (RawResponses && response.ContentType.Contains("json", StringComparison.OrdinalIgnoreCase))
                {
                    var envelope = BridgeJson.Parse(Encoding.UTF8.GetString(response.Body))!.AsObject();
                    var raw = envelope["error"] is JsonObject error ? new JsonObject { ["error"] = error["message"]?.DeepClone() } : envelope["data"]?.DeepClone();
                    response = response with { Body = Encoding.UTF8.GetBytes(raw?.ToJsonString() ?? "null") };
                }
                var head = new StringBuilder($"HTTP/1.1 {response.Status} Status\r\nContent-Type: {response.ContentType}\r\nContent-Length: {response.Body.Length}\r\nConnection: close\r\n");
                if (response.Location is not null) head.Append("Location: ").Append(response.Location).Append("\r\n");
                head.Append("\r\n");
                await tls.WriteAsync(Encoding.ASCII.GetBytes(head.ToString()), _stop.Token);
                await tls.WriteAsync(response.Body, _stop.Token);
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or ObjectDisposedException or SocketException or AuthenticationException) { LastError = error; }
        catch (Exception error) { LastError = error; }
    }

    private async Task<SyntheticResponse> Route(SyntheticRequest request)
    {
        if (!request.Authorized) return new(401, "application/json", EnvelopeError("INVALID_SESSION", "INVALID_SESSION"));
        if (request.Path == "/ai/v1/session")
        {
            if (RedirectSession) return new(302, "text/plain", [], "/ai/v1/devices");
            return SyntheticResponse.Json(new JsonObject
            {
                ["id"] = SessionId.ToString(), ["status"] = "ACTIVE", ["scopes"] = new JsonArray(Scopes.Select(item => (JsonNode)item).ToArray()),
                ["deviceIds"] = new JsonArray(DeviceId.ToString()), ["expiresAtUtc"] = DateTimeOffset.UtcNow.AddHours(1)
            });
        }
        if (request.Path.StartsWith("/ai/v1/devices", StringComparison.Ordinal))
        {
            if (DevicesDelay > TimeSpan.Zero) await Task.Delay(DevicesDelay, _stop.Token);
            if (request.Path == "/ai/v1/devices" || request.Path.StartsWith("/ai/v1/devices?", StringComparison.Ordinal))
                return SyntheticResponse.Json(new JsonObject { ["devices"] = new JsonArray(new JsonObject { ["id"] = DeviceId.ToString(), ["state"] = "ONLINE_WINDOWS" }) });
            return SyntheticResponse.Json(new JsonObject { ["deviceId"] = DeviceId.ToString(), ["available"] = true });
        }
        if (request.Path == "/ai/v1/runs" && request.Method == "POST")
            return SyntheticResponse.Json(new JsonObject { ["runId"] = Guid.NewGuid().ToString(), ["jobId"] = Guid.NewGuid().ToString(), ["estimateSeconds"] = 600 });
        if (request.Path.StartsWith("/ai/v1/jobs/", StringComparison.Ordinal))
        {
            if (FailJob) return SyntheticResponse.Json(null, "FAILED", new("JOB_FAILED", "Falha sintética do job.")) with { Status = 200 };
            return SyntheticResponse.Json(new JsonObject { ["state"] = request.Path.EndsWith("/cancel", StringComparison.Ordinal) ? "CANCEL_REQUESTED" : "RUNNING" });
        }
        if (request.Path.StartsWith("/ai/v1/runs/", StringComparison.Ordinal) && request.Path.Contains("/report", StringComparison.Ordinal))
        {
            if (request.Path.Contains("format=csv", StringComparison.Ordinal)) return new(200, "text/csv", Encoding.UTF8.GetBytes("runId,metricId,value\nfixture,cpu.package.temperature,42\n"));
            if (request.Path.Contains("format=html", StringComparison.Ordinal)) return new(200, "text/html", Encoding.UTF8.GetBytes("<!doctype html><html><body>Relatório sintético</body></html>"));
            return SyntheticResponse.Json(new JsonObject { ["report"] = new JsonObject { ["summary"] = "synthetic", ["limitations"] = new JsonArray("fixture") } });
        }
        if (request.Path.StartsWith("/ai/v1/runs/", StringComparison.Ordinal)) return SyntheticResponse.Json(new JsonObject { ["items"] = new JsonArray(), ["coverage"] = 1 });
        if (request.Path == "/ai/v1/proposals" && request.Method == "POST") return SyntheticResponse.Json(new JsonObject { ["id"] = Guid.NewGuid().ToString(), ["state"] = "AWAITING_APPROVAL" });
        if (request.Path.StartsWith("/ai/v1/proposals/", StringComparison.Ordinal)) return SyntheticResponse.Json(new JsonObject { ["state"] = "AWAITING_APPROVAL", ["rollbackState"] = "NOT_STARTED" });
        return new(404, "application/json", EnvelopeError("UNAVAILABLE", "ERROR"));
    }

    private static byte[] EnvelopeError(string code, string status) => Encoding.UTF8.GetBytes(BridgeJson.Serialize(BridgeEnvelope.Fail(code, "Erro sintético.", status)));

    private static async Task<(string Method, string Path, Dictionary<string, string> Headers, byte[] Body)> ReadRequest(Stream stream, CancellationToken cancellationToken)
    {
        using var input = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken);
            if (read == 0) throw new IOException();
            input.Write(buffer, 0, read);
            if (input.Length > 1024 * 1024 + 65536) throw new IOException();
            var bytes = input.ToArray();
            var marker = Encoding.ASCII.GetString(bytes).IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (marker < 0) continue;
            var head = Encoding.ASCII.GetString(bytes, 0, marker).Split("\r\n");
            var parts = head[0].Split(' ');
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var line in head.Skip(1)) { var split = line.IndexOf(':'); if (split > 0) headers[line[..split]] = line[(split + 1)..].Trim(); }
            var length = headers.TryGetValue("content-length", out var value) ? int.Parse(value) : 0;
            var start = marker + 4;
            if (bytes.Length < start + length) throw new IOException("partial body");
            return (parts[0], parts[1], headers, bytes[start..(start + length)]);
        }
    }

    public async ValueTask DisposeAsync()
    {
        _stop.Cancel(); _listener.Stop();
        try { await _acceptLoop; } catch { }
        _certificate.Dispose(); _stop.Dispose();
    }
}
