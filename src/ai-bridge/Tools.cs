using System.Text.Json;
using System.Text.Json.Nodes;

namespace Slt.AiBridge;

public sealed record ToolDefinition(string Name, string Title, string Description, string Scope, JsonObject InputSchema, bool ReadOnly, bool Idempotent)
{
    public JsonObject ToMcp() => new()
    {
        ["name"] = Name,
        ["title"] = Title,
        ["description"] = Description,
        ["inputSchema"] = InputSchema.DeepClone(),
        ["outputSchema"] = ToolCatalog.OutputSchema(),
        ["annotations"] = new JsonObject
        {
            ["readOnlyHint"] = ReadOnly,
            ["destructiveHint"] = false,
            ["idempotentHint"] = Idempotent,
            ["openWorldHint"] = false
        }
    };
}

public sealed record ToolInvocation(ToolDefinition Definition, string Method, string Path, JsonObject? Body, string? DeviceId, string? ReportFormat = null, string? Advisory = null);

public static class ToolCatalog
{
    private static readonly string[] Profiles = ["general_health", "thermal_idle", "power_efficiency", "gpu_idle", "performance", "stability", "storage_health", "custom_readonly"];
    private static readonly string[] Actions = ["cpu_boost_disable", "cpu_boost_restore", "cpu_min_state_set", "cpu_max_state_set", "power_plan_test_activate"];
    private static readonly string[] Aggregations = ["AVERAGE", "MEDIAN", "P95", "MINIMUM", "MAXIMUM"];

    public static readonly IReadOnlyList<ToolDefinition> All =
    [
        Define("slt_session_info", "Informações da sessão", "Consulta escopos, validade e restrições da sessão autorizada.", "", Object(), true),
        Define("slt_list_devices", "Listar dispositivos", "Lista somente dispositivos pertencentes à sessão.", "inventory:read", Object(("state", String(32))), true),
        Define("slt_get_inventory", "Obter inventário", "Obtém inventário técnico sanitizado do dispositivo.", "inventory:read", Object(Required("deviceId"), ("deviceId", GuidId())), true),
        Define("slt_get_power_state", "Obter energia", "Consulta plano, alimentação e parâmetros de energia disponíveis.", "power:read", Object(Required("deviceId"), ("deviceId", GuidId())), true),
        Define("slt_get_sensor_capabilities", "Listar sensores", "Consulta sensores, unidades, origem, limites e impacto.", "sensors:read", Object(Required("deviceId"), ("deviceId", GuidId())), true),
        Define("slt_start_diagnostics", "Iniciar diagnóstico", "Inicia um perfil passivo e tipado; retorna runId e jobId sem presumir conclusão.", "diagnostics:run", Object(Required("deviceId", "profile"),
            ("deviceId", GuidId()), ("profile", Enum(Profiles)), ("durationSeconds", Integer(1, 1800)),
            ("intervalMilliseconds", Integer(250, 60000)), ("metricIds", Array(String(128), 0, 64)),
            ("approvedChannels", Array(String(128), 0, 32)), ("lookbackHours", Integer(1, 168)), ("purpose", String(512))), false),
        Define("slt_get_job", "Consultar job", "Consulta estado, progresso, falha ou resultado de um job.", "jobs:read", Object(Required("jobId"), ("jobId", GuidId())), true),
        Define("slt_cancel_job", "Cancelar job", "Solicita cancelamento cooperativo; não declara conclusão antecipada.", "jobs:cancel", Object(Required("jobId"), ("jobId", GuidId())), false),
        Define("slt_query_metrics", "Consultar métricas", "Consulta séries e agregações com cobertura e qualidade.", "metrics:read", Object(Required("runId"),
            ("runId", GuidId()), ("metricIds", Array(String(128), 0, 64)), ("intervalMilliseconds", Integer(250, 60000)),
            ("aggregation", Enum(Aggregations)), ("maxPoints", Integer(1, 10000))), true),
        Define("slt_get_process_summary", "Resumir processos", "Obtém métricas minimizadas de processos, sem caminhos ou linhas de comando.", "processes:read", Object(Required("deviceId"),
            ("deviceId", GuidId()), ("windowSeconds", Integer(1, 300))), false),
        Define("slt_get_event_summary", "Resumir eventos", "Consulta somente canais técnicos aprovados e campos sanitizados.", "events:read", Object(Required("deviceId", "approvedChannels"),
            ("deviceId", GuidId()), ("approvedChannels", Array(String(128), 1, 32)), ("lookbackHours", Integer(1, 168))), false),
        Define("slt_get_findings", "Obter achados", "Obtém hipóteses explicáveis, evidências e próximos testes.", "findings:read", Object(Required("runId"), ("runId", GuidId())), true),
        Define("slt_propose_action", "Propor ação", "Cria uma proposta reversível; jamais a aprova ou executa diretamente.", "actions:propose", Object(Required("deviceId", "actionId", "typedParameters", "reason", "evidenceIds"),
            ("deviceId", GuidId()), ("actionId", Enum(Actions)), ("runId", GuidId()),
            ("typedParameters", Object(("ac", Boolean()), ("dc", Boolean()), ("value", Integer(0, 100)), ("testDurationSeconds", Integer(10, 1800)))),
            ("reason", String(1000, 1)), ("evidenceIds", Array(String(128), 0, 32))), false),
        Define("slt_get_action_status", "Consultar proposta", "Consulta estado, resultado e rollback de uma proposta.", "jobs:read", Object(Required("proposalId"), ("proposalId", GuidId())), true),
        Define("slt_get_report", "Obter relatório", "Obtém o relatório estruturado e sanitizado de um run.", "reports:read", Object(Required("runId"), ("runId", GuidId())), true)
    ];

    public static ToolDefinition Get(string name) => All.FirstOrDefault(tool => tool.Name == name) ??
        throw new BridgeException(ExitCodes.InvalidArguments, "INVALID_ARGUMENT", "Ferramenta desconhecida.");

    public static ToolInvocation Prepare(string name, JsonObject? suppliedArguments)
    {
        var definition = Get(name);
        var arguments = suppliedArguments ?? [];
        Validate(arguments, definition.InputSchema, "arguments");
        var deviceId = OptionalString(arguments, "deviceId");
        return definition.Name switch
        {
            "slt_session_info" => new(definition, "GET", "/ai/v1/session", null, null),
            "slt_list_devices" => new(definition, "GET", "/ai/v1/devices" + Query(("state", OptionalString(arguments, "state"))), null, null),
            "slt_get_inventory" => new(definition, "GET", $"/ai/v1/devices/{deviceId}/inventory", null, deviceId),
            "slt_get_power_state" => new(definition, "GET", $"/ai/v1/devices/{deviceId}/power", null, deviceId),
            "slt_get_sensor_capabilities" => new(definition, "GET", $"/ai/v1/devices/{deviceId}/sensors", null, deviceId),
            "slt_start_diagnostics" => new(definition, "POST", "/ai/v1/runs", Copy(arguments, "deviceId", "profile", "durationSeconds", "intervalMilliseconds", "metricIds", "approvedChannels", "lookbackHours", "purpose"), deviceId),
            "slt_get_job" => new(definition, "GET", "/ai/v1/jobs/" + RequiredString(arguments, "jobId"), null, null),
            "slt_cancel_job" => new(definition, "POST", "/ai/v1/jobs/" + RequiredString(arguments, "jobId") + "/cancel", [], null),
            "slt_query_metrics" => Metrics(definition, arguments),
            "slt_get_process_summary" => new(definition, "POST", $"/ai/v1/devices/{deviceId}/processes", Copy(arguments, "deviceId", "windowSeconds"), deviceId),
            "slt_get_event_summary" => new(definition, "POST", $"/ai/v1/devices/{deviceId}/events", Copy(arguments, "deviceId", "approvedChannels", "lookbackHours"), deviceId),
            "slt_get_findings" => new(definition, "GET", "/ai/v1/runs/" + RequiredString(arguments, "runId") + "/findings", null, null),
            "slt_propose_action" => Proposal(definition, arguments, deviceId!),
            "slt_get_action_status" => new(definition, "GET", "/ai/v1/proposals/" + RequiredString(arguments, "proposalId"), null, null),
            "slt_get_report" => new(definition, "GET", "/ai/v1/runs/" + RequiredString(arguments, "runId") + "/report", null, null, "JSON"),
            _ => throw new BridgeException(ExitCodes.InvalidArguments, "INVALID_ARGUMENT", "Ferramenta desconhecida.")
        };
    }

    public static JsonObject OutputSchema() => new()
    {
        ["type"] = "object", ["additionalProperties"] = false,
        ["properties"] = new JsonObject
        {
            ["schemaVersion"] = Integer(1, 1), ["requestId"] = String(128), ["status"] = String(64),
            ["data"] = new JsonObject(), ["warnings"] = Array(String(1000), 0, 1000),
            ["error"] = new JsonObject
            {
                ["type"] = new JsonArray("object", "null"), ["additionalProperties"] = false,
                ["properties"] = new JsonObject { ["code"] = String(128), ["message"] = String(2000) },
                ["required"] = new JsonArray("code", "message")
            },
            ["evidenceIds"] = Array(String(128), 0, 1000)
        },
        ["required"] = new JsonArray("schemaVersion", "requestId", "status", "data", "warnings", "error", "evidenceIds")
    };

    private static ToolInvocation Metrics(ToolDefinition definition, JsonObject arguments)
    {
        var body = Copy(arguments, "metricIds", "aggregation", "maxPoints", "intervalMilliseconds");
        return new(definition, "POST", "/ai/v1/runs/" + RequiredString(arguments, "runId") + "/metrics", body, null);
    }

    private static ToolInvocation Proposal(ToolDefinition definition, JsonObject arguments, string deviceId)
    {
        var body = Copy(arguments, "deviceId", "actionId", "runId", "reason", "evidenceIds");
        body["parameters"] = arguments["typedParameters"]!.DeepClone();
        return new(definition, "POST", "/ai/v1/proposals", body, deviceId);
    }

    public static void Validate(JsonObject arguments, JsonObject schema, string path)
    {
        var properties = schema["properties"] as JsonObject ?? [];
        if (schema["additionalProperties"]?.GetValue<bool>() == false)
            foreach (var property in arguments)
                if (!properties.ContainsKey(property.Key))
                    throw Invalid($"Campo desconhecido em {path}: {property.Key}.");
        if (schema["required"] is JsonArray required)
            foreach (var item in required)
            {
                var name = item!.GetValue<string>();
                if (!arguments.ContainsKey(name) || arguments[name] is null) throw Invalid($"Campo obrigatório ausente em {path}: {name}.");
            }
        foreach (var property in arguments)
        {
            if (property.Value is null || !properties.TryGetPropertyValue(property.Key, out var node) || node is not JsonObject rule) continue;
            ValidateValue(property.Value, rule, path + "." + property.Key);
        }
    }

    private static void ValidateValue(JsonNode value, JsonObject rule, string path)
    {
        var type = rule["type"]?.GetValue<string>();
        switch (type)
        {
            case "object":
                if (value is not JsonObject obj) throw Invalid($"Tipo inválido em {path}: esperado objeto.");
                Validate(obj, rule, path);
                break;
            case "string":
                if (value is not JsonValue stringValue || !stringValue.TryGetValue<string>(out var text)) throw Invalid($"Tipo inválido em {path}: esperado texto.");
                if (rule["minLength"] is not null && text.Length < rule["minLength"]!.GetValue<int>()) throw Invalid($"Texto curto demais em {path}.");
                if (rule["maxLength"] is not null && text.Length > rule["maxLength"]!.GetValue<int>()) throw Invalid($"Texto excede o limite em {path}.");
                if (rule["format"]?.GetValue<string>() == "guid" && !Guid.TryParseExact(text, "D", out _)) throw Invalid($"GUID inválido em {path}.");
                if (rule["enum"] is JsonArray stringEnum && !stringEnum.Any(item => item!.GetValue<string>() == text)) throw Invalid($"Valor fora do enum em {path}.");
                break;
            case "integer":
                if (value is not JsonValue number || !number.TryGetValue<int>(out var integer)) throw Invalid($"Tipo inválido em {path}: esperado inteiro.");
                if (rule["minimum"] is not null && integer < rule["minimum"]!.GetValue<int>()) throw Invalid($"Valor abaixo do mínimo em {path}.");
                if (rule["maximum"] is not null && integer > rule["maximum"]!.GetValue<int>()) throw Invalid($"Valor acima do máximo em {path}.");
                break;
            case "boolean":
                if (value is not JsonValue boolean || !boolean.TryGetValue<bool>(out _)) throw Invalid($"Tipo inválido em {path}: esperado booleano.");
                break;
            case "array":
                if (value is not JsonArray array) throw Invalid($"Tipo inválido em {path}: esperado array.");
                if (rule["minItems"] is not null && array.Count < rule["minItems"]!.GetValue<int>()) throw Invalid($"Itens insuficientes em {path}.");
                if (rule["maxItems"] is not null && array.Count > rule["maxItems"]!.GetValue<int>()) throw Invalid($"Itens excedem o limite em {path}.");
                if (rule["items"] is JsonObject items)
                    for (var i = 0; i < array.Count; i++)
                        if (array[i] is null) throw Invalid($"Item nulo em {path}[{i}].");
                        else ValidateValue(array[i]!, items, $"{path}[{i}]");
                break;
            default: throw Invalid($"Esquema inválido em {path}.");
        }
    }

    private static ToolDefinition Define(string name, string title, string description, string scope, JsonObject schema, bool readOnly) =>
        new(name, title, description, scope, schema, readOnly, readOnly || name == "slt_cancel_job");

    private static JsonObject Object(params (string Name, JsonObject Schema)[] properties) => Object([], properties);
    private static JsonObject Object(string[] required, params (string Name, JsonObject Schema)[] properties)
    {
        var map = new JsonObject();
        foreach (var property in properties) map[property.Name] = property.Schema;
        return new JsonObject
        {
            ["type"] = "object", ["additionalProperties"] = false, ["properties"] = map,
            ["required"] = new JsonArray(required.Select(item => (JsonNode)item).ToArray())
        };
    }

    private static string[] Required(params string[] names) => names;
    private static JsonObject String(int maxLength, int minLength = 0) => new() { ["type"] = "string", ["minLength"] = minLength, ["maxLength"] = maxLength };
    private static JsonObject GuidId() { var value = String(36, 36); value["format"] = "guid"; return value; }
    private static JsonObject Integer(int minimum, int maximum) => new() { ["type"] = "integer", ["minimum"] = minimum, ["maximum"] = maximum };
    private static JsonObject Boolean() => new() { ["type"] = "boolean" };
    private static JsonObject Enum(string[] values) { var value = String(128, 1); value["enum"] = new JsonArray(values.Select(item => (JsonNode)item).ToArray()); return value; }
    private static JsonObject Array(JsonObject items, int minItems, int maxItems) => new() { ["type"] = "array", ["items"] = items, ["minItems"] = minItems, ["maxItems"] = maxItems };

    private static string RequiredString(JsonObject arguments, string key) => arguments[key]!.GetValue<string>();
    private static string? OptionalString(JsonObject arguments, string key) => arguments[key]?.GetValue<string>();
    private static JsonObject Copy(JsonObject source, params string[] keys)
    {
        var result = new JsonObject();
        foreach (var key in keys) if (source[key] is JsonNode value) result[key] = value.DeepClone();
        return result;
    }

    private static string Query(params (string Key, string? Value)[] values) => Query(values.Where(item => item.Value is not null).Select(item => item.Key + "=" + Uri.EscapeDataString(item.Value!)).ToArray());
    private static string Query(string[] values) => values.Length == 0 ? "" : "?" + string.Join('&', values);
    private static BridgeException Invalid(string message) => new(ExitCodes.InvalidArguments, "INVALID_ARGUMENT", message);
}
