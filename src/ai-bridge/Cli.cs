using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace Slt.AiBridge;

public static class Cli
{
    public static async Task<int> RunAsync(string[] args, TextWriter output, CancellationToken cancellationToken = default)
    {
        try
        {
            if (args.Length == 0 || args.Contains("--help") || args.Contains("-h"))
            {
                output.WriteLine(Help());
                return ExitCodes.Success;
            }
            var options = GlobalOptions.Parse(args);
            if (options.Command.Length == 0) throw Invalid("Informe um subcomando.");
            if (options.Command[0] is "onboard" or "onboarding" or "instructions")
            {
                RequireSession(options);
                output.WriteLine(BridgeJson.Serialize(Onboard(options)));
                return ExitCodes.Success;
            }
            RequireSession(options);
            var credential = CredentialStore.Load(options.Session!, options.CredentialFile, endpointOverride: options.Endpoint, pinOverride: options.ServerPin);
            var client = new ControllerClient(credential, TimeSpan.FromSeconds(options.TimeoutSeconds));
            var (tool, arguments) = MapCommand(options.Command);
            if (tool == "slt_get_report")
            {
                var reportOptions = Parse(options.Command.Skip(2).ToArray(), ["--run", "--format", "--output"], []);
                var format = Single(reportOptions, "--format", false)?.ToUpperInvariant() ?? "JSON";
                var destination = Single(reportOptions, "--output", false);
                var envelope = await client.ExportReportAsync(arguments!["runId"]!.GetValue<string>(), format, cancellationToken);
                if (destination is not null) envelope = await WriteReportAsync(envelope, destination, format, cancellationToken);
                output.WriteLine(BridgeJson.Serialize(envelope));
            }
            else
            {
                output.WriteLine(BridgeJson.Serialize(await client.InvokeAsync(tool, arguments, cancellationToken)));
            }
            return ExitCodes.Success;
        }
        catch (BridgeException error)
        {
            output.WriteLine(BridgeJson.Serialize(BridgeEnvelope.Fail(error.Code, error.Message, error.Status)));
            return error.ExitCode;
        }
        catch (OperationCanceledException)
        {
            output.WriteLine(BridgeJson.Serialize(BridgeEnvelope.Fail("TIMEOUT", "A operação foi cancelada ou atingiu o tempo limite.", "TIMEOUT")));
            return ExitCodes.Timeout;
        }
        catch (Exception)
        {
            output.WriteLine(BridgeJson.Serialize(BridgeEnvelope.Fail("INTERNAL_ERROR", "Falha interna sanitizada do Bridge.")));
            return ExitCodes.Failure;
        }
    }

    public static string Help() => """
        slt-ai — Bridge local de diagnóstico SLT, sem fornecedor de IA

        Uso: slt-ai <comando> [--session GUID] [--credential-file CAMINHO] [--endpoint HTTPS_LOOPBACK] [--server-pin SHA256] [--json]

          session status
          devices list [--state ESTADO]
          inventory get | power get | sensors get --device GUID
          diagnostics start --device GUID --profile PERFIL [--duration-seconds N]
          jobs status|cancel --job GUID
          metrics query --run GUID [--metric ID] [--aggregation AVERAGE|MEDIAN|P95|MINIMUM|MAXIMUM]
          process summary --device GUID [--window-seconds N]
          events summary --device GUID --channel CANAL [--lookback-hours N]
          findings get --run GUID
          actions propose --device GUID --action ID --reason TEXTO [--ac BOOL] [--dc BOOL] [--value N]
          actions status --proposal GUID
          reports export --run GUID --format json|csv|html [--output CAMINHO]
          onboard --capability mcp|cli|export [--executable CAMINHO]
          mcp --session GUID

        A credencial nunca é aceita por argumento. O arquivo padrão usa DPAPI CurrentUser no Windows.
        Saídas: 0 sucesso; 1 falha; 2 parâmetros; 3 sessão/credencial; 4 proibido;
        5 indisponível/TLS; 6 timeout; 7 falha de job. Comandos operacionais sempre emitem envelope JSON.
        """;

    private static (string Tool, JsonObject? Arguments) MapCommand(string[] args)
    {
        if (args.Length < 2) throw Invalid("Subcomando incompleto.");
        var command = args[0] + " " + args[1];
        var rest = args.Skip(2).ToArray();
        switch (command)
        {
            case "session status": NoOptions(rest); return ("slt_session_info", []);
            case "devices list":
                return ("slt_list_devices", WithSingle(rest, "--state", "state"));
            case "inventory get": return ("slt_get_inventory", Device(rest));
            case "power get": return ("slt_get_power_state", Device(rest));
            case "sensors get": return ("slt_get_sensor_capabilities", Device(rest));
            case "diagnostics start":
            {
                var parsed = Parse(rest, ["--device", "--profile", "--duration-seconds", "--interval-ms", "--lookback-hours", "--purpose"], ["--metric", "--channel"]);
                var result = RequiredDevice(parsed);
                result["profile"] = Required(parsed, "--profile");
                AddInteger(result, parsed, "--duration-seconds", "durationSeconds");
                AddInteger(result, parsed, "--interval-ms", "intervalMilliseconds");
                AddInteger(result, parsed, "--lookback-hours", "lookbackHours");
                AddString(result, parsed, "--purpose", "purpose");
                AddArray(result, parsed, "--metric", "metricIds");
                AddArray(result, parsed, "--channel", "approvedChannels");
                return ("slt_start_diagnostics", result);
            }
            case "jobs status": return ("slt_get_job", Id(rest, "--job", "jobId"));
            case "jobs cancel": return ("slt_cancel_job", Id(rest, "--job", "jobId"));
            case "metrics query":
            {
                var parsed = Parse(rest, ["--run", "--interval-ms", "--aggregation", "--max-points"], ["--metric"]);
                var result = new JsonObject { ["runId"] = Required(parsed, "--run") };
                AddInteger(result, parsed, "--interval-ms", "intervalMilliseconds");
                AddInteger(result, parsed, "--max-points", "maxPoints");
                if (parsed.TryGetValue("--aggregation", out var aggregation)) result["aggregation"] = aggregation[0].ToUpperInvariant();
                AddArray(result, parsed, "--metric", "metricIds");
                return ("slt_query_metrics", result);
            }
            case "process summary":
            {
                var parsed = Parse(rest, ["--device", "--window-seconds"], []);
                var result = RequiredDevice(parsed); AddInteger(result, parsed, "--window-seconds", "windowSeconds");
                return ("slt_get_process_summary", result);
            }
            case "events summary":
            {
                var parsed = Parse(rest, ["--device", "--lookback-hours"], ["--channel"]);
                var result = RequiredDevice(parsed); AddArray(result, parsed, "--channel", "approvedChannels"); AddInteger(result, parsed, "--lookback-hours", "lookbackHours");
                return ("slt_get_event_summary", result);
            }
            case "findings get": return ("slt_get_findings", Id(rest, "--run", "runId"));
            case "actions status": return ("slt_get_action_status", Id(rest, "--proposal", "proposalId"));
            case "actions propose":
            {
                var parsed = Parse(rest, ["--device", "--action", "--run", "--reason", "--ac", "--dc", "--value", "--test-duration-seconds"], ["--evidence"]);
                var result = RequiredDevice(parsed);
                result["actionId"] = Required(parsed, "--action"); result["reason"] = Required(parsed, "--reason");
                AddString(result, parsed, "--run", "runId"); AddArray(result, parsed, "--evidence", "evidenceIds");
                var parameters = new JsonObject();
                AddBoolean(parameters, parsed, "--ac", "ac"); AddBoolean(parameters, parsed, "--dc", "dc");
                AddInteger(parameters, parsed, "--value", "value"); AddInteger(parameters, parsed, "--test-duration-seconds", "testDurationSeconds");
                result["typedParameters"] = parameters;
                if (!result.ContainsKey("evidenceIds")) result["evidenceIds"] = new JsonArray();
                return ("slt_propose_action", result);
            }
            case "reports export":
            {
                var parsed = Parse(rest, ["--run", "--format", "--output"], []);
                return ("slt_get_report", new JsonObject { ["runId"] = Required(parsed, "--run") });
            }
            default: throw Invalid("Subcomando desconhecido: " + command);
        }
    }

    private static BridgeEnvelope Onboard(GlobalOptions options)
    {
        ValidatePublicMetadata(options);
        var parsed = Parse(options.Command.Skip(1).ToArray(), ["--capability", "--host", "--executable"], []);
        var capability = (Single(parsed, "--capability", false) ?? "mcp").ToLowerInvariant();
        if (capability is not ("mcp" or "cli" or "export")) throw Invalid("--capability deve ser mcp, cli ou export.");
        var executable = Single(parsed, "--executable", false) ?? "slt-ai";
        if (executable.Contains('\r') || executable.Contains('\n') || executable.Contains('\0')) throw Invalid("Executável inválido.");
        var host = Single(parsed, "--host", false) ?? "generic";
        JsonNode configuration;
        if (capability == "mcp")
            configuration = new JsonObject
            {
                ["mcpServers"] = new JsonObject
                {
                    ["slt-disk-manager"] = new JsonObject { ["command"] = executable, ["args"] = McpArguments(options) }
                }
            };
        else if (capability == "cli")
            configuration = new JsonObject
            {
                ["commands"] = new JsonArray(
                    $"{Quote(executable)} session status --session {options.Session}{Metadata(options)} --json",
                    $"{Quote(executable)} devices list --session {options.Session}{Metadata(options)} --json",
                    $"{Quote(executable)} --help")
            };
        else
            configuration = new JsonObject { ["workflow"] = "Exporte um relatório sanitizado por reports export e entregue-o manualmente ao host; não há execução remota." };
        return BridgeEnvelope.Ok(new JsonObject
        {
            ["capability"] = capability,
            ["requestedHost"] = host,
            ["syntax"] = capability == "mcp" ? "generic" : "CLI",
            ["compatibility"] = "NOT_TESTED",
            ["configuration"] = configuration,
            ["credentialIncluded"] = false,
            ["globalConfigurationModified"] = false
        }, warnings:
        [
            "Configuração genérica, sem afirmar sintaxe oficial ou compatibilidade com o host solicitado.",
            "Revise e aplique manualmente; nenhuma configuração global foi editada e nenhum segredo foi incluído."
        ]);
    }

    private static async Task<BridgeEnvelope> WriteReportAsync(BridgeEnvelope envelope, string destination, string format, CancellationToken cancellationToken)
    {
        var path = Path.GetFullPath(destination);
        byte[] bytes = format == "JSON"
            ? Encoding.UTF8.GetBytes(BridgeJson.Serialize(envelope))
            : Encoding.UTF8.GetBytes(envelope.Data?["content"]?.GetValue<string>() ?? throw Invalid("Resposta de relatório não contém dados exportáveis."));
        if (bytes.Length > 16 * 1024 * 1024) throw Invalid("Relatório excede o limite de exportação.");
        await using (var stream = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            await stream.WriteAsync(bytes, cancellationToken);
            await stream.FlushAsync(cancellationToken);
        }
        return BridgeEnvelope.Ok(new JsonObject
        {
            ["format"] = format, ["outputPath"] = path, ["bytesWritten"] = bytes.Length,
            ["sha256"] = Convert.ToHexStringLower(SHA256.HashData(bytes))
        });
    }

    private static JsonObject Device(string[] args) { var parsed = Parse(args, ["--device"], []); return RequiredDevice(parsed); }
    private static JsonObject Id(string[] args, string option, string name) { var parsed = Parse(args, [option], []); return new() { [name] = Required(parsed, option) }; }
    private static JsonObject WithSingle(string[] args, string option, string name)
    {
        var parsed = Parse(args, [option], []); var result = new JsonObject(); AddString(result, parsed, option, name); return result;
    }
    private static JsonObject RequiredDevice(Dictionary<string, string[]> parsed) => new() { ["deviceId"] = Required(parsed, "--device") };
    private static void NoOptions(string[] args) => Parse(args, [], []);

    private static Dictionary<string, string[]> Parse(string[] args, string[] single, string[] multiple)
    {
        var result = new Dictionary<string, string[]>(StringComparer.Ordinal);
        for (var i = 0; i < args.Length; i++)
        {
            var option = args[i];
            if (!single.Contains(option) && !multiple.Contains(option)) throw Invalid("Opção desconhecida: " + option);
            if (++i >= args.Length || args[i].StartsWith("--", StringComparison.Ordinal)) throw Invalid("Falta valor para " + option);
            if (result.ContainsKey(option) && !multiple.Contains(option)) throw Invalid("Opção repetida: " + option);
            if (multiple.Contains(option)) result[option] = result.TryGetValue(option, out var old) ? [.. old, args[i]] : [args[i]];
            else result[option] = [args[i]];
        }
        return result;
    }

    private static string Required(Dictionary<string, string[]> values, string option) => Single(values, option, true)!;
    private static string? Single(Dictionary<string, string[]> values, string option, bool required) =>
        values.TryGetValue(option, out var value) ? value[0] : required ? throw Invalid("Falta " + option) : null;
    private static string? Single(string[] args, string option, bool required) => Single(Parse(args, [option], []), option, required);
    private static void AddString(JsonObject target, Dictionary<string, string[]> values, string option, string name)
    { if (Single(values, option, false) is string value) target[name] = value; }
    private static void AddInteger(JsonObject target, Dictionary<string, string[]> values, string option, string name)
    { if (Single(values, option, false) is string value) target[name] = int.TryParse(value, out var number) ? number : throw Invalid(option + " exige inteiro."); }
    private static void AddBoolean(JsonObject target, Dictionary<string, string[]> values, string option, string name)
    {
        if (Single(values, option, false) is string value)
            target[name] = bool.TryParse(value, out var boolean) ? boolean : throw Invalid(option + " exige true ou false.");
    }
    private static void AddArray(JsonObject target, Dictionary<string, string[]> values, string option, string name)
    { if (values.TryGetValue(option, out var items)) target[name] = new JsonArray(items.Select(item => (JsonNode)item).ToArray()); }
    private static void ValidatePublicMetadata(GlobalOptions options)
    {
        if (options.Endpoint is not null && (!Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps || !BridgeCredential.IsLoopbackHost(uri.Host) || uri.AbsolutePath != "/" || uri.Query.Length != 0 || uri.Fragment.Length != 0))
            throw Invalid("--endpoint deve ser HTTPS loopback sem caminho ou consulta.");
        if (options.ServerPin is not null && (options.ServerPin.Length != 64 || !options.ServerPin.All(Uri.IsHexDigit))) throw Invalid("--server-pin deve conter SHA-256 em hexadecimal.");
    }
    private static JsonArray McpArguments(GlobalOptions options)
    {
        var args = new JsonArray("mcp", "--session", options.Session);
        if (options.Endpoint is not null) { args.Add("--endpoint"); args.Add(options.Endpoint); }
        if (options.ServerPin is not null) { args.Add("--server-pin"); args.Add(options.ServerPin); }
        return args;
    }
    private static string Metadata(GlobalOptions options) =>
        (options.Endpoint is null ? "" : " --endpoint " + Quote(options.Endpoint)) + (options.ServerPin is null ? "" : " --server-pin " + options.ServerPin);
    private static string Quote(string value) => value.Any(char.IsWhiteSpace) ? '"' + value.Replace("\"", "\\\"") + '"' : value;
    private static void RequireSession(GlobalOptions options) { if (options.Session is null) throw Invalid("--session é obrigatório."); }
    private static BridgeException Invalid(string message) => new(ExitCodes.InvalidArguments, "INVALID_ARGUMENT", message);

    private sealed record GlobalOptions(string? Session, string? CredentialFile, int TimeoutSeconds, string? Endpoint, string? ServerPin, string[] Command)
    {
        public static GlobalOptions Parse(string[] args)
        {
            string? session = null, credentialFile = null, endpoint = null, serverPin = null;
            var timeout = 30;
            var command = new List<string>();
            for (var i = 0; i < args.Length; i++)
            {
                switch (args[i])
                {
                    case "--json": break;
                    case "--session": session = Next(args, ref i); break;
                    case "--credential-file": credentialFile = Next(args, ref i); break;
                    case "--endpoint": endpoint = Next(args, ref i); break;
                    case "--server-pin": serverPin = Next(args, ref i); break;
                    case "--timeout-seconds":
                        timeout = int.TryParse(Next(args, ref i), out var value) && value is >= 1 and <= 300 ? value : throw Invalid("--timeout-seconds deve estar entre 1 e 300.");
                        break;
                    default: command.Add(args[i]); break;
                }
            }
            return new(session, credentialFile, timeout, endpoint, serverPin, command.ToArray());
        }

        private static string Next(string[] args, ref int index)
        {
            if (++index >= args.Length) throw Invalid("Falta valor para " + args[index - 1]);
            return args[index];
        }
    }
}
