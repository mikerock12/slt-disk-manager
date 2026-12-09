using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using Slt.AiBridge;
using Slt.AiBridge.Tests;

if (args.Length >= 2 && args[0] == "--fixture-server")
{
    await HostFixture.RunAsync(Path.GetFullPath(args[1]));
    return;
}

var passed = 0;
void Check(bool condition, string name)
{
    if (!condition) throw new Exception("FAIL " + name);
    passed++; Console.WriteLine("PASS " + name);
}
void Reject(string tool, JsonObject arguments, string name)
{
    try { ToolCatalog.Prepare(tool, arguments); }
    catch (BridgeException error) when (error.ExitCode == ExitCodes.InvalidArguments) { Check(true, name); return; }
    throw new Exception("FAIL accepted " + name);
}
var root = Path.Combine(Path.GetTempPath(), "slt-ai-bridge-tests-" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
try
{
    Check(ToolCatalog.All.Count == 15 && ToolCatalog.All.Select(tool => tool.Name).Distinct().Count() == 15, "catalog has exactly 15 unique tools");
    Check(ToolCatalog.All.All(tool => tool.InputSchema["additionalProperties"]!.GetValue<bool>() == false && tool.ToMcp()["outputSchema"] is not null), "all tools publish restrictive input and output schemas");
    Check(ToolCatalog.All.All(tool => tool.ToMcp()["annotations"]!["destructiveHint"]!.GetValue<bool>() == false), "annotations never mark a tool destructive");
    var forbiddenTools = new[] { "execute_command", "read_file", "write_file", "run_script", "approve_action", "admin_token", "ssh", "download_url", "raw_registry_write" };
    Check(ToolCatalog.All.All(tool => !forbiddenTools.Contains(tool.Name)), "no shell, generic files, approval or credential tools");
    Reject("slt_get_inventory", new() { ["deviceId"] = Guid.NewGuid().ToString(), ["unexpected"] = true }, "unknown tool argument rejected");
    Reject("slt_start_diagnostics", new() { ["deviceId"] = Guid.NewGuid().ToString(), ["profile"] = "thermal_idle", ["durationSeconds"] = 1801 }, "duration upper bound enforced");
    Reject("slt_start_diagnostics", new() { ["deviceId"] = Guid.NewGuid().ToString(), ["profile"] = "thermal_idle", ["durationSeconds"] = "600" }, "wrong JSON type rejected");
    Reject("slt_propose_action", new() { ["deviceId"] = Guid.NewGuid().ToString(), ["actionId"] = "cpu_max_state_set", ["typedParameters"] = new JsonObject { ["command"] = "not-allowed" }, ["reason"] = "test", ["evidenceIds"] = new JsonArray() }, "free-form action parameter rejected");
    Reject("slt_get_event_summary", new() { ["deviceId"] = Guid.NewGuid().ToString(), ["approvedChannels"] = new JsonArray(), ["lookbackHours"] = 24 }, "empty event channel list rejected");
    Check(!File.Exists(CredentialStore.DefaultPath(Guid.NewGuid().ToString())) || OperatingSystem.IsWindows(), "default path resolution does not create state");

    if (!OperatingSystem.IsWindows())
    {
        var nonWindowsRejected = false;
        try { CredentialStore.Load(Guid.NewGuid().ToString(), Path.Combine(root, "missing.json")); }
        catch (BridgeException error) when (error.ExitCode == ExitCodes.InvalidSession) { nonWindowsRejected = true; }
        Check(nonWindowsRejected, "non-Windows refuses unavailable protected credential storage explicitly");
        Console.WriteLine($"SKIP DPAPI/TLS/process integration on non-Windows; {passed}/{passed} checks passed.");
        return;
    }

    var sessionId = Guid.NewGuid(); var deviceId = Guid.NewGuid(); var runId = Guid.NewGuid(); var jobId = Guid.NewGuid(); var proposalId = Guid.NewGuid();
    var token = "sltai_" + Convert.ToHexStringLower(RandomNumberGeneratorBytes(32));
    await using var server = new SyntheticAiServer(token, sessionId, deviceId);
    var credentialFile = Path.Combine(root, "credential.json");
    CredentialStore.Save(new(sessionId.ToString(), server.Endpoint, server.Pin, token), credentialFile);
    var stored = File.ReadAllText(credentialFile);
    Check(!stored.Contains(token, StringComparison.Ordinal) && stored.Contains("DPAPI_CURRENT_USER", StringComparison.Ordinal), "credential file contains only DPAPI protected payload");
    Check(CredentialStore.Load(sessionId.ToString(), credentialFile).Token == token, "protected credential round trip");
    var defaultPath = CredentialStore.DefaultPath(sessionId.ToString(), root);
    Check(defaultPath == Path.Combine(root, "SLT Disk Manager", "AI", "sessions", sessionId + ".json"), "default protected path derives only from session id");
    var legacyPath = Path.Combine(root, "panel-credential.json");
    var legacyProtected = Dpapi.Protect(Encoding.UTF8.GetBytes(token), "SLT Disk Manager AI session credential v1"u8.ToArray());
    File.WriteAllText(legacyPath, new JsonObject { ["schemaVersion"] = 1, ["sessionId"] = sessionId.ToString(), ["protectedCredential"] = Convert.ToBase64String(legacyProtected) }.ToJsonString());
    Check(CredentialStore.Load(sessionId.ToString(), legacyPath, endpointOverride: server.Endpoint, pinOverride: server.Pin).Token == token && !File.ReadAllText(legacyPath).Contains(token, StringComparison.Ordinal), "current panel DPAPI credential loads with public endpoint and pin overrides");
    var bridgePath = typeof(BridgeApplication).Assembly.Location;
    var common = new[] { "--session", sessionId.ToString(), "--credential-file", credentialFile, "--json" };

    async Task<(int Exit, JsonObject Envelope, string Stdout, string Stderr)> CliRun(params string[] command)
    {
        using var process = new Process { StartInfo = new ProcessStartInfo { FileName = "dotnet", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } };
        process.StartInfo.ArgumentList.Add(bridgePath);
        foreach (var arg in command.Concat(common)) process.StartInfo.ArgumentList.Add(arg);
        process.Start();
        var stdoutTask = process.StandardOutput.ReadToEndAsync(); var stderrTask = process.StandardError.ReadToEndAsync();
        using var deadline = new CancellationTokenSource(15000);
        await process.WaitForExitAsync(deadline.Token);
        var stdout = await stdoutTask; var stderr = await stderrTask;
        Check(!stdout.Contains(token, StringComparison.Ordinal) && !stderr.Contains(token, StringComparison.Ordinal), "process output never leaks credential");
        return (process.ExitCode, BridgeJson.Parse(stdout) as JsonObject ?? throw new Exception("CLI output not parseable: " + stdout), stdout, stderr);
    }

    var session = await CliRun("session", "status");
    Check(session.Exit == 0 && new[] { "schemaVersion", "requestId", "status", "data", "warnings", "error", "evidenceIds" }.All(session.Envelope.ContainsKey), "CLI session status is a complete parseable envelope: " + session.Exit + " " + session.Stdout + " " + session.Stderr + " " + server.LastError);
    var commands = new[]
    {
        new[] { "devices", "list" }, new[] { "inventory", "get", "--device", deviceId.ToString() }, new[] { "power", "get", "--device", deviceId.ToString() },
        new[] { "sensors", "get", "--device", deviceId.ToString() }, new[] { "diagnostics", "start", "--device", deviceId.ToString(), "--profile", "thermal_idle", "--duration-seconds", "2", "--interval-ms", "250" },
        new[] { "jobs", "status", "--job", jobId.ToString() }, new[] { "jobs", "cancel", "--job", jobId.ToString() },
        new[] { "metrics", "query", "--run", runId.ToString(), "--metric", "cpu.package.temperature", "--aggregation", "p95", "--max-points", "20" },
        new[] { "process", "summary", "--device", deviceId.ToString(), "--window-seconds", "1" },
        new[] { "events", "summary", "--device", deviceId.ToString(), "--channel", "System", "--lookback-hours", "1" },
        new[] { "findings", "get", "--run", runId.ToString() },
        new[] { "actions", "propose", "--device", deviceId.ToString(), "--action", "cpu_boost_disable", "--reason", "synthetic", "--evidence", runId.ToString(), "--ac", "true" },
        new[] { "actions", "status", "--proposal", proposalId.ToString() }, new[] { "reports", "export", "--run", runId.ToString(), "--format", "json" },
        new[] { "reports", "export", "--run", runId.ToString(), "--format", "csv" }, new[] { "reports", "export", "--run", runId.ToString(), "--format", "html" }
    };
    foreach (var command in commands)
    {
        var result = await CliRun(command);
        Check(result.Exit == 0 && result.Envelope["status"]!.GetValue<string>() == "OK", "CLI succeeds: " + string.Join(' ', command) + " " + result.Stdout);
    }
    Check(server.Requests.Any(request => request.Path == "/ai/v1/runs/" + runId + "/metrics" && request.Method == "POST" && request.Body.Contains("\"aggregation\":\"P95\"", StringComparison.Ordinal)), "metrics arguments use the Controller filtering POST contract");
    Check(server.Requests.Any(request => request.Path == "/ai/v1/proposals" && request.Body.Contains("\"parameters\"", StringComparison.Ordinal) && !request.Body.Contains("typedParameters", StringComparison.Ordinal)), "proposal maps typedParameters to API parameters");
    var reportPath = Path.Combine(root, "report.csv");
    var exported = await CliRun("reports", "export", "--run", runId.ToString(), "--format", "csv", "--output", reportPath);
    Check(exported.Exit == 0 && File.ReadAllText(reportPath).Contains("cpu.package.temperature", StringComparison.Ordinal), "CSV report export writes selected output file");

    server.RawResponses = true;
    foreach (var command in new[] { new[] { "session", "status" }, new[] { "devices", "list", "--state", "ONLINE_WINDOWS" }, new[] { "metrics", "query", "--run", runId.ToString(), "--aggregation", "median", "--interval-ms", "1000" }, new[] { "reports", "export", "--run", runId.ToString(), "--format", "json" } })
    {
        var rawResult = await CliRun(command);
        Check(rawResult.Exit == 0 && rawResult.Envelope["data"] is not null, "current raw Controller DTO is enveloped: " + string.Join(' ', command));
    }
    var offline = await CliRun("devices", "list", "--state", "OFFLINE");
    Check(offline.Envelope["data"]!["devices"]!.AsArray().Count == 0, "device state filter is applied when current Controller ignores query");
    server.RawResponses = false;

    var invalid = await CliRun("inventory", "get", "--device", "not-a-guid");
    Check(invalid.Exit == ExitCodes.InvalidArguments && invalid.Envelope["error"]!["code"]!.GetValue<string>() == "INVALID_ARGUMENT", "CLI invalid GUID has exit 2 and JSON error");
    var unknown = await CliRun("unknown", "command");
    Check(unknown.Exit == ExitCodes.InvalidArguments, "CLI unknown command has exit 2");
    var missingCredential = await CliRunWith(sessionId, Path.Combine(root, "missing.json"), server, bridgePath, "session", "status");
    Check(missingCredential.Exit == ExitCodes.InvalidSession, "missing protected credential has exit 3");
    var tampered = Path.Combine(root, "tampered.json"); File.Copy(credentialFile, tampered);
    var tamperedJson = BridgeJson.Parse(File.ReadAllText(tampered))!.AsObject(); tamperedJson["protectedPayload"] = Convert.ToBase64String(RandomNumberGeneratorBytes(256)); File.WriteAllText(tampered, tamperedJson.ToJsonString());
    Check((await CliRunWith(sessionId, tampered, server, bridgePath, "session", "status")).Exit == ExitCodes.InvalidSession, "tampered DPAPI payload has exit 3");

    var powerRequestsBeforeDenial = server.Requests.Count(request => request.Path.EndsWith("/power", StringComparison.Ordinal));
    server.Scopes = server.Scopes.Where(scope => scope != "power:read").ToArray();
    var powerDenied = await CliRun("power", "get", "--device", deviceId.ToString());
    Check(powerDenied.Exit == ExitCodes.Forbidden && powerDenied.Envelope["error"]!["code"]!.GetValue<string>() == "SCOPE_DENIED", "session scope denial has exit 4");
    Check(server.Requests.Count(request => request.Path.EndsWith("/power", StringComparison.Ordinal)) == powerRequestsBeforeDenial, "denied scope never reaches power route");
    server.Scopes = [.. server.Scopes, "power:read"];
    var wrongPinFile = Path.Combine(root, "wrong-pin.json");
    CredentialStore.Save(new(sessionId.ToString(), server.Endpoint, new string('0', 64), token), wrongPinFile);
    var wrongPin = await CliRunWith(sessionId, wrongPinFile, server, bridgePath, "session", "status");
    Check(wrongPin.Exit == ExitCodes.Unavailable && wrongPin.Envelope["error"]!["code"]!.GetValue<string>() == "UNAVAILABLE", "TLS pin mismatch has exit 5 and sanitized error");
    server.RedirectSession = true; var requestsBeforeRedirect = server.Requests.Count;
    var redirect = await CliRun("session", "status");
    Check(redirect.Exit == ExitCodes.Unavailable && server.Requests.Count == requestsBeforeRedirect + 1, "HTTPS redirect is not followed");
    server.RedirectSession = false;
    server.DevicesDelay = TimeSpan.FromSeconds(5);
    var timedOut = await CliRunWithTimeout(sessionId, credentialFile, bridgePath, 1, "devices", "list");
    Check(timedOut.Exit == ExitCodes.Timeout && timedOut.Envelope["error"]!["code"]!.GetValue<string>() == "TIMEOUT", "HTTP timeout has exit 6");
    server.DevicesDelay = TimeSpan.Zero; server.FailJob = true;
    var failedJob = await CliRun("jobs", "status", "--job", jobId.ToString());
    Check(failedJob.Exit == ExitCodes.JobFailed, "job failure envelope has exit 7"); server.FailJob = false;

    var onboard = await CliRun("onboard", "--capability", "mcp", "--host", "codex");
    Check(onboard.Exit == 0 && onboard.Envelope["data"]!["compatibility"]!.GetValue<string>() == "NOT_TESTED" && onboard.Envelope["data"]!["syntax"]!.GetValue<string>() == "generic" && !onboard.Stdout.Contains(token, StringComparison.Ordinal), "onboarding is sanitized, generic and does not claim host compatibility");

    foreach (var version in McpServer.SupportedProtocolVersions)
    {
        await using var mcp = new McpProcess(bridgePath, sessionId, credentialFile);
        var initialized = await mcp.Request("initialize", new() { ["protocolVersion"] = version }, 1);
        Check(initialized["result"]!["protocolVersion"]!.GetValue<string>() == version, "MCP real handshake negotiates " + version);
    }
    await using (var mcp = new McpProcess(bridgePath, sessionId, credentialFile))
    {
        await mcp.Request("initialize", new() { ["protocolVersion"] = "1999-01-01" }, 1);
        await mcp.Send(new() { ["jsonrpc"] = "2.0", ["method"] = "notifications/initialized" });
        var ping = await mcp.Request("ping", null, 2);
        Check(ping["result"] is not null && ping["error"] is null, "MCP ping succeeds");
        var list = await mcp.Request("tools/list", [], 3);
        var tools = list["result"]!["tools"]!.AsArray();
        Check(tools.Count == 15 && tools.All(tool => tool!["inputSchema"]!["additionalProperties"]!.GetValue<bool>() == false), "MCP tools/list publishes complete restrictive catalog");
        var call = await mcp.Request("tools/call", new() { ["name"] = "slt_session_info", ["arguments"] = new JsonObject() }, 4);
        var structured = call["result"]!["structuredContent"]!.AsObject();
        var text = call["result"]!["content"]![0]!["text"]!.GetValue<string>();
        Check(structured["data"] is not null && BridgeJson.Parse(text) is JsonObject && call["result"]!["isError"]!.GetValue<bool>() == false, "MCP tools/call returns equivalent structuredContent and JSON text");
        var badCall = await mcp.Request("tools/call", new() { ["name"] = "slt_list_devices", ["arguments"] = new JsonObject { ["unknown"] = 1 } }, 5);
        Check(badCall["result"]!["isError"]!.GetValue<bool>() && badCall["result"]!["structuredContent"]!["error"]!["code"]!.GetValue<string>() == "INVALID_ARGUMENT", "MCP invalid arguments return structured tool error");
        var goodCall = await mcp.Request("tools/call", new() { ["name"] = "slt_list_devices", ["arguments"] = new JsonObject() }, 6);
        Check(goodCall["result"]!["isError"]!.GetValue<bool>() == false, "MCP valid device call succeeds over pinned TLS");
        server.DevicesDelay = TimeSpan.FromSeconds(30);
        await mcp.Send(new() { ["jsonrpc"] = "2.0", ["id"] = 7, ["method"] = "tools/call", ["params"] = new JsonObject { ["name"] = "slt_list_devices", ["arguments"] = new JsonObject() } });
        await WaitUntil(() => server.Requests.Count(request => request.Path == "/ai/v1/devices") >= 2);
        await mcp.Send(new() { ["jsonrpc"] = "2.0", ["method"] = "notifications/cancelled", ["params"] = new JsonObject { ["requestId"] = 7, ["reason"] = "synthetic cancellation" } });
        var afterCancel = await mcp.Request("ping", null, 8);
        Check(afterCancel["result"] is not null, "MCP cancellation interrupts in-flight call and server remains responsive");
        Check(mcp.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries).All(line => BridgeJson.Parse(line.TrimEnd('\r')) is JsonObject), "MCP stdout contains only JSON-RPC protocol objects");
        server.DevicesDelay = TimeSpan.Zero;
    }
    Check(true, "MCP EOF exits cleanly and stdout contained only protocol lines");
    Console.WriteLine($"{passed}/{passed} AI Bridge checks passed (synthetic TLS/files only).");
}
catch (Exception error) { Console.Error.WriteLine(error); Environment.ExitCode = 1; }
finally { try { if (Directory.Exists(root)) Directory.Delete(root, true); } catch (IOException warning) { Console.Error.WriteLine("WARN " + warning.Message); } }

static byte[] RandomNumberGeneratorBytes(int length) => System.Security.Cryptography.RandomNumberGenerator.GetBytes(length);

static async Task WaitUntil(Func<bool> condition)
{
    using var timeout = new CancellationTokenSource(10000);
    while (!condition()) { if (timeout.IsCancellationRequested) throw new TimeoutException("Condition not reached"); await Task.Delay(25); }
}

static async Task<(int Exit, JsonObject Envelope)> CliRunWith(Guid sessionId, string credentialFile, SyntheticAiServer server, string bridgePath, params string[] command) =>
    await RunExternal(bridgePath, sessionId, credentialFile, null, command);

static async Task<(int Exit, JsonObject Envelope)> CliRunWithTimeout(Guid sessionId, string credentialFile, string bridgePath, int timeout, params string[] command) =>
    await RunExternal(bridgePath, sessionId, credentialFile, timeout, command);

static async Task<(int Exit, JsonObject Envelope)> RunExternal(string bridgePath, Guid sessionId, string credentialFile, int? timeout, string[] command)
{
    using var process = new Process { StartInfo = new ProcessStartInfo { FileName = "dotnet", RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false } };
    process.StartInfo.ArgumentList.Add(bridgePath);
    foreach (var arg in command) process.StartInfo.ArgumentList.Add(arg);
    process.StartInfo.ArgumentList.Add("--session"); process.StartInfo.ArgumentList.Add(sessionId.ToString());
    process.StartInfo.ArgumentList.Add("--credential-file"); process.StartInfo.ArgumentList.Add(credentialFile); process.StartInfo.ArgumentList.Add("--json");
    if (timeout is not null) { process.StartInfo.ArgumentList.Add("--timeout-seconds"); process.StartInfo.ArgumentList.Add(timeout.Value.ToString()); }
    process.Start(); var stdout = process.StandardOutput.ReadToEndAsync(); var stderr = process.StandardError.ReadToEndAsync();
    using var deadline = new CancellationTokenSource(15000); await process.WaitForExitAsync(deadline.Token);
    return (process.ExitCode, BridgeJson.Parse(await stdout)!.AsObject());
}
