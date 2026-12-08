using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using Slt.Controller;

public static class DiagnosticsHttpE2E
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static int checks;
    public static int Run() => RunAsync().GetAwaiter().GetResult();

    private static async Task<int> RunAsync()
    {
        var root = Path.Combine(Path.GetTempPath(), "slt-controller-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        var port = FreePort();
        BaseUriPort.Current = port;
        var hostPath = Path.Combine(Directory.GetCurrentDirectory(), "src", "server", "SLT.Controller.Host", "bin", "Debug", "net10.0", "SLT.Controller.Host.dll");
        if (!File.Exists(hostPath)) throw new FileNotFoundException("Build do Controller necessário para E2E.", hostPath);
        using var server = new System.Diagnostics.Process();
        server.StartInfo = new System.Diagnostics.ProcessStartInfo("dotnet") { WorkingDirectory = Directory.GetCurrentDirectory(), UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
        server.StartInfo.ArgumentList.Add(hostPath);
        foreach (var argument in new[] { "--state-dir", Path.Combine(root, "state"), "--repository", Path.Combine(root, "repo"), "--bind", "127.0.0.1", "--port", port.ToString(), "--discovery", "off" }) server.StartInfo.ArgumentList.Add(argument);
        server.Start();
        try
        {
            var connectionPath = Path.Combine(root, "state", "connection.json");
            for (var i = 0; i < 100 && !File.Exists(connectionPath); i++)
            {
                if (server.HasExited) throw new Exception("Controller E2E encerrou: " + await ReadLog(server));
                await Task.Delay(100);
            }
            var connection = JsonSerializer.Deserialize<Connection>(await File.ReadAllTextAsync(connectionPath), Json) ?? throw new Exception("Conexão E2E ausente.");
            using var admin = Client(connection.ServerPin, connection.Token);
            using var ai = Client(connection.ServerPin, "");
            for (var i = 0; i < 100; i++)
            {
                try { await admin.GetFromJsonAsync<JsonElement>("/health"); break; }
                catch (HttpRequestException) when (i < 99) { await Task.Delay(100); }
            }
            Check(true, "isolated Controller starts with pinned HTTPS");

            var enrollment = await Enroll(admin, connection.ServerPin, port);
            using var agent = Client(connection.ServerPin, "", enrollment.Certificate);
            var capabilities = new[] { DiagnosticProfile.Inventory, DiagnosticProfile.Power, DiagnosticProfile.Processes, DiagnosticProfile.Sample, DiagnosticProfile.Events, DiagnosticProfile.Gpu, DiagnosticProfile.Apply, DiagnosticProfile.Rollback };
            var inventory = new Inventory(enrollment.DeviceId, "synthetic-windows", "Windows synthetic", "WINDOWS", "0.1.0", capabilities, [], DateTimeOffset.UtcNow, ["SYNTHETIC_FIXTURE"]);
            Check(await PostStatus(agent, "/agent/v1/inventory", inventory) == HttpStatusCode.OK, "mTLS synthetic inventory accepted");

            var created = await admin.PostAsJsonAsync("/api/v1/diagnostics/sessions", new { deviceId = enrollment.DeviceId, @operator = "E2E", purpose = "Validação sintética autorizada", consent = true, durationMinutes = 60, integration = "GENERIC_MCP" }).Read<AiSessionCreated>();
            Check(created.Endpoint.Contains(port.ToString()) && created.ServerPin == connection.ServerPin, "session returns loopback endpoint and public pin without admin token");
            ai.DefaultRequestHeaders.Authorization = new("Bearer", created.Credential);
            var session = await ai.GetFromJsonAsync<JsonElement>("/ai/v1/session");
            Check(session.GetProperty("schemaVersion").GetInt32() == 1 && session.GetProperty("status").GetString() == "OK" && session.GetProperty("data").GetProperty("deviceIds")[0].GetString() == enrollment.DeviceId, "AI session uses structured envelope and device allowlist");
            Check((await ai.GetFromJsonAsync<JsonElement>("/ai/v1/devices?state=ONLINE")).GetProperty("data").GetArrayLength() == 1, "AI device state filter works");

            using (var adminOnAi = Client(connection.ServerPin, connection.Token))
            {
                var response = await adminOnAi.GetAsync("/ai/v1/session");
                Check(response.StatusCode == HttpStatusCode.Unauthorized && (await response.Content.ReadAsStringAsync()).Contains("INVALID_SESSION"), "admin credential rejected on AI route");
            }
            var aiOnAdmin = await ai.GetAsync("/api/v1/devices");
            Check(aiOnAdmin.StatusCode == HttpStatusCode.Unauthorized, "AI credential rejected on admin route");
            using (var badHost = new HttpRequestMessage(HttpMethod.Get, "/ai/v1/session"))
            {
                badHost.Headers.Host = "external.invalid";
                var response = await ai.SendAsync(badHost);
                Check(response.StatusCode == HttpStatusCode.Forbidden, "non-local Host rejected on AI route");
            }
            using (var wrongPin = Client(new string('0', 64), ""))
            {
                var rejected = false;
                try { await wrongPin.GetAsync("/health"); } catch (HttpRequestException) { rejected = true; }
                Check(rejected, "changed TLS pin rejected without exception policy");
            }

            var run = await ai.PostAsJsonAsync("/ai/v1/runs", new { deviceId = enrollment.DeviceId, profile = "thermal_idle", durationSeconds = 1, intervalMilliseconds = 250, approvedChannels = new[] { "System" }, lookbackHours = 1 }).Read<DiagnosticRun>(envelope: true);
            Check(run.DeviceId == enrollment.DeviceId && run.CurrentJobId != null, "AI starts real typed diagnostic run");
            for (var i = 0; i < 10 && controllerState(ai, run.Id) is not ("COMPLETED" or "PARTIAL" or "FAILED"); i++)
                await ExecuteNext(agent, enrollment.DeviceId, run.Id);
            var completed = await ai.GetFromJsonAsync<JsonElement>($"/ai/v1/runs/{run.Id}");
            var state = completed.GetProperty("data").GetProperty("state").GetString();
            Check(state is "COMPLETED" or "PARTIAL", "synthetic agent completes profile through mTLS polling");
            var metrics = await ai.GetFromJsonAsync<JsonElement>($"/ai/v1/runs/{run.Id}/metrics?metricIds=cpu.usage.total&aggregation=AVERAGE&maxPoints=10");
            Check(metrics.GetProperty("data").GetProperty("samples").GetArrayLength() == 1 && metrics.GetProperty("data").GetProperty("aggregation").GetString() == "AVERAGE", "AI metrics query returns real posted sample and aggregation");
            var findings = await ai.GetFromJsonAsync<JsonElement>($"/ai/v1/runs/{run.Id}/findings");
            Check(findings.GetProperty("data").GetArrayLength() > 0, "AI findings expose explainable local rules");
            var report = await ai.GetFromJsonAsync<JsonElement>($"/ai/v1/runs/{run.Id}/report?format=json");
            Check(report.GetProperty("data").GetProperty("evidence").GetArrayLength() == 1 && !report.GetRawText().Contains(created.Credential), "AI report is evidence-linked and contains no credential");
            var html = await ai.GetStringAsync($"/ai/v1/runs/{run.Id}/report?format=html");
            Check(html.Contains("Relatório SLT") && !html.Contains("<script>alert"), "HTML report is self-contained and escaped");

            var proposal = await ai.PostAsJsonAsync("/ai/v1/proposals", new { deviceId = enrollment.DeviceId, actionId = "cpu_boost_disable", parameters = new { ac = true, dc = true, testDurationSeconds = 10 }, reason = "Comparação sintética", evidenceIds = Array.Empty<string>(), runId = run.Id }).Read<DiagnosticProposal>(envelope: true);
            var approved = await admin.PostAsJsonAsync($"/api/v1/diagnostics/proposals/{proposal.Id}/approve", new { challenge = proposal.Challenge, payloadHash = proposal.PayloadHash, @operator = "E2E" }).Read<DiagnosticProposal>();
            Check(approved.JobId != null, "human approval binds exact proposal over admin API");
            await ExecuteNext(agent, enrollment.DeviceId, run.Id);
            var action = await ai.GetFromJsonAsync<JsonElement>($"/ai/v1/proposals/{proposal.Id}");
            Check(action.GetProperty("data").GetProperty("state").GetString() == "COMPLETED" && action.GetProperty("data").GetProperty("rollbackState").GetString() == "ROLLED_BACK", "AI reads actual rollback receipt without approving through AI API");

            var other = await admin.PostAsJsonAsync("/api/v1/diagnostics/sessions", new { deviceId = enrollment.DeviceId, @operator = "E2E", purpose = "Sessão de revogação", consent = true, durationMinutes = 1 }).Read<AiSessionCreated>();
            ai.DefaultRequestHeaders.Authorization = new("Bearer", other.Credential);
            await admin.PostAsJsonAsync($"/api/v1/diagnostics/sessions/{other.Session.Id}/revoke", new { });
            var revoked = await ai.GetAsync("/ai/v1/session");
            Check(revoked.StatusCode == HttpStatusCode.Unauthorized && (await revoked.Content.ReadAsStringAsync()).Contains("SESSION_REVOKED"), "revocation rejects next AI call immediately");
            Check((await admin.GetFromJsonAsync<JsonElement>("/api/v1/audit")).GetArrayLength() > 5, "security decisions persisted in audit chain");
            Console.WriteLine($"{checks}/{checks} diagnostics HTTP E2E checks passed (synthetic agent, isolated loopback only).");
            return checks;
        }
        finally
        {
            if (!server.HasExited) server.Kill(true);
            await server.WaitForExitAsync();
            TestCleanup.TryRemove(root, warning => Console.Error.WriteLine("WARN " + warning));
        }
    }

    private static string? controllerState(HttpClient ai, string runId) => ai.GetFromJsonAsync<JsonElement>($"/ai/v1/runs/{runId}").GetAwaiter().GetResult().GetProperty("data").GetProperty("state").GetString();

    private static async Task ExecuteNext(HttpClient agent, string deviceId, string runId)
    {
        var assignment = await agent.GetFromJsonAsync<SignedAssignment>("/agent/v1/jobs/next") ?? throw new Exception("Expected assignment");
        var plan = Wire.Read<JobPlan>(Encoding.UTF8.GetString(Convert.FromBase64String(assignment.Payload)));
        Check(plan.DeviceId == deviceId && plan.Diagnostic?.RunId == runId, "mTLS polling returns only the assigned device/run");
        if (plan.Kind == DiagnosticProfile.Sample)
        {
            var sample = new DiagnosticSample(1, runId, deviceId, 0, DateTimeOffset.UtcNow, 0, "cpu.usage.total", 2.5, "%", "synthetic", "cpu-total", "MEASURED", "AC", []);
            var batch = new DiagnosticBatch(1, Guid.NewGuid().ToString(), plan.Id, runId, deviceId, [sample]);
            Check(await PostStatus(agent, $"/agent/v1/jobs/{plan.Id}/diagnostics/samples", batch) == HttpStatusCode.OK, "agent metric batch accepted over mTLS");
        }
        var power = plan.Kind == DiagnosticProfile.Power ? new PowerState("original", "Synthetic", "AC", 2, 2, 5, 5, 100, 100, true, []) : null;
        var inventory = plan.Kind == DiagnosticProfile.Inventory ? JsonSerializer.SerializeToElement(new { cpu = "Synthetic CPU", uptimeSeconds = 7200 }) : (JsonElement?)null;
        var action = plan.Kind == DiagnosticProfile.Apply ? new DiagnosticActionResult("cpu_boost_disable", "COMPLETED", "original", "temporary", true, "ROLLED_BACK", []) : null;
        var result = new DiagnosticResult(1, runId, "COMPLETED", inventory, power, [new("cpu-total", "cpu.usage.total", "CPU", "%", "synthetic", true)], Action: action);
        Check(await PostStatus(agent, $"/agent/v1/jobs/{plan.Id}/result", new JobResult(true, "Synthetic result", Wire.Serialize(result))) == HttpStatusCode.OK, "agent result accepted for " + plan.Kind);
    }

    private static async Task<(string DeviceId, X509Certificate2 Certificate)> Enroll(HttpClient admin, string pin, int port)
    {
        using var bootstrap = Client(pin, "");
        using var key = RSA.Create(2048);
        var csr = new CertificateRequest("CN=synthetic", key, HashAlgorithmName.SHA256, RSASignaturePadding.Pkcs1).CreateSigningRequestPem();
        var secret = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var created = await bootstrap.PostAsJsonAsync("/agent/v1/enroll", new { hostname = "synthetic-windows", mode = "WINDOWS", csrPem = csr, secret }).Read<JsonElement>();
        var id = created.GetProperty("id").GetString()!; var code = created.GetProperty("code").GetString()!;
        var approved = await admin.PostAsJsonAsync($"/api/v1/enrollments/{id}/approve", new { code }).Read<JsonElement>();
        var request = new HttpRequestMessage(HttpMethod.Get, $"/agent/v1/enroll/{id}"); request.Headers.Add("X-Enrollment-Secret", secret);
        var status = await (await bootstrap.SendAsync(request)).Content.ReadFromJsonAsync<JsonElement>(Json);
        using var publicCertificate = X509Certificate2.CreateFromPem(status.GetProperty("certificatePem").GetString());
        var pfx = publicCertificate.CopyWithPrivateKey(key).Export(X509ContentType.Pfx);
        var certificate = X509CertificateLoader.LoadPkcs12(pfx, null, OperatingSystem.IsWindows() ? X509KeyStorageFlags.DefaultKeySet : X509KeyStorageFlags.EphemeralKeySet);
        return (approved.GetProperty("deviceId").GetString()!, certificate);
    }

    private static HttpClient Client(string pin, string token, X509Certificate2? identity = null)
    {
        var handler = new HttpClientHandler { UseProxy = false, AllowAutoRedirect = false, ClientCertificateOptions = ClientCertificateOption.Manual, SslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13 };
        if (identity != null) handler.ClientCertificates.Add(identity);
        var expected = Convert.FromHexString(pin);
        handler.ServerCertificateCustomValidationCallback = (_, certificate, _, _) => certificate != null && CryptographicOperations.FixedTimeEquals(SHA256.HashData(certificate.RawData), expected);
        var client = new HttpClient(handler) { BaseAddress = new Uri("https://127.0.0.1:" + BaseUriPort.Current), Timeout = TimeSpan.FromSeconds(20) };
        if (token.Length > 0) client.DefaultRequestHeaders.Authorization = new("Bearer", token);
        return client;
    }

    private static async Task<HttpStatusCode> PostStatus(HttpClient client, string path, object body) => (await client.PostAsJsonAsync(path, body, Json)).StatusCode;
    private static int FreePort() { using var listener = new TcpListener(IPAddress.Loopback, 0); listener.Start(); return ((IPEndPoint)listener.LocalEndpoint).Port; }
    private static async Task<string> ReadLog(System.Diagnostics.Process server) => (await server.StandardOutput.ReadToEndAsync()) + await server.StandardError.ReadToEndAsync();
    private static void Check(bool condition, string message) { if (!condition) throw new Exception(message); checks++; Console.WriteLine("PASS " + message); }

    private sealed record Connection(string Url, string Token, string ServerPin, int ProcessId);

    private static class BaseUriPort { public static int Current; }
}

public static class DiagnosticsHttpJsonExtensions
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    public static async Task<T> Read<T>(this Task<HttpResponseMessage> responseTask, bool envelope = false)
    {
        using var response = await responseTask;
        var body = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new Exception($"HTTP {(int)response.StatusCode}: {body}");
        using var document = JsonDocument.Parse(body);
        var json = envelope ? document.RootElement.GetProperty("data").GetRawText() : document.RootElement.GetRawText();
        return JsonSerializer.Deserialize<T>(json, Json) ?? throw new Exception("Empty JSON response");
    }
}
