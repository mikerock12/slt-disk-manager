using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace Slt.AiBridge.Tests;

public sealed class McpProcess : IAsyncDisposable
{
    private readonly Process _process;
    private readonly StreamWriter _input;
    private readonly StringBuilder _stdout = new();

    public McpProcess(string bridgePath, Guid sessionId, string credentialFile)
    {
        _process = new Process
        {
            StartInfo = new ProcessStartInfo
            {
                FileName = "dotnet",
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                UseShellExecute = false,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            }
        };
        _process.StartInfo.ArgumentList.Add(bridgePath);
        _process.StartInfo.ArgumentList.Add("mcp");
        _process.StartInfo.ArgumentList.Add("--session");
        _process.StartInfo.ArgumentList.Add(sessionId.ToString());
        _process.StartInfo.ArgumentList.Add("--credential-file");
        _process.StartInfo.ArgumentList.Add(credentialFile);
        if (!_process.Start()) throw new Exception("MCP process did not start");
        _input = new StreamWriter(_process.StandardInput.BaseStream, new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
    }

    public async Task Send(JsonObject message) => await _input.WriteLineAsync(message.ToJsonString());

    public async Task<JsonObject> Read()
    {
        using var timeout = new CancellationTokenSource(15000);
        var line = await _process.StandardOutput.ReadLineAsync(timeout.Token);
        if (line is null) throw new Exception("MCP stdout closed: " + await _process.StandardError.ReadToEndAsync(timeout.Token));
        _stdout.AppendLine(line);
        return BridgeJson.Parse(line) as JsonObject ?? throw new Exception("Non-object MCP output");
    }

    public async Task<JsonObject> Request(string method, JsonObject? parameters, int id)
    {
        await Send(new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id, ["method"] = method, ["params"] = parameters });
        var response = await Read();
        if (response["id"]?.GetValue<int>() != id) throw new Exception("MCP response id mismatch");
        return response;
    }

    public string Stdout => _stdout.ToString();
    public Process Process => _process;

    public async ValueTask DisposeAsync()
    {
        try { _input.Close(); } catch { }
        using var timeout = new CancellationTokenSource(10000);
        try { await _process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException) { _process.Kill(true); await _process.WaitForExitAsync(); }
        if (_process.ExitCode != 0) throw new Exception("MCP exited with " + _process.ExitCode);
        _process.Dispose();
    }
}
