using System.Globalization;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SLT.Desktop;

public static class DiagnosticScopes
{
    public const string Inventory = "inventory:read";
    public const string Power = "power:read";
    public const string Sensors = "sensors:read";
    public const string Run = "diagnostics:run";
    public const string Jobs = "jobs:read";
    public const string Cancel = "jobs:cancel";
    public const string Metrics = "metrics:read";
    public const string Processes = "processes:read";
    public const string Events = "events:read";
    public const string Findings = "findings:read";
    public const string Propose = "actions:propose";
    public const string Reports = "reports:read";

    public static readonly string[] SafeDefaults = [Inventory, Power, Sensors, Run, Jobs, Cancel, Metrics, Processes, Events, Findings, Reports];
    public static readonly string[] All = [.. SafeDefaults, Propose];

    public static string Label(string scope) => scope switch
    {
        Inventory => "Inventário", Power => "Energia", Sensors => "Sensores", Run => "Executar diagnóstico leve",
        Jobs => "Consultar tarefas", Cancel => "Cancelar coleta", Metrics => "Métricas", Processes => "Resumo de processos",
        Events => "Resumo de eventos", Findings => "Conclusões e evidências", Propose => "Somente propor ações (nunca aprovar)",
        Reports => "Relatórios", _ => scope
    };
}

public sealed record AiDiagnosticSession(
    string Id, string Operator, string Purpose, bool Consent, string[] DeviceIds, string[] Scopes,
    DateTimeOffset CreatedAtUtc, DateTimeOffset ExpiresAtUtc, string DataPolicy, string Integration,
    string CredentialHash, DateTimeOffset? RevokedAtUtc = null, DateTimeOffset? LastAuthenticatedAtUtc = null,
    string? RenewedAtUtc = null, string? Status = null)
{
    [JsonIgnore] public string EffectiveStatus => Status ?? (RevokedAtUtc is not null ? "REVOKED" : ExpiresAtUtc <= DateTimeOffset.UtcNow ? "EXPIRED" : LastAuthenticatedAtUtc is not null ? "ACTIVE" : "NOT_CONNECTED");
    [JsonIgnore] public string StatusLabel => DiagnosticDisplay.SessionStatus(EffectiveStatus);
    [JsonIgnore] public string Expires => ExpiresAtUtc.ToLocalTime().ToString("dd/MM/yyyy HH:mm:ss", CultureInfo.GetCultureInfo("pt-BR"));
    [JsonIgnore] public string DeviceLabel => DeviceIds.Length == 1 ? DeviceIds[0] : $"{DeviceIds.Length} dispositivos";
}

public sealed record AiSessionCreated(AiDiagnosticSession Session, string Credential, string CredentialDelivery);
public sealed record AiSessionRenewRequest(int DurationMinutes = 60);

public sealed record DiagnosticActionParameters(bool? Ac = null, bool? Dc = null, int? Value = null, int? TestDurationSeconds = null);
public sealed record SensorCapability(string SensorId, string MetricId, string Label, string Unit, string Source,
    bool Available, string Impact = "PASSIVE", string? LimitSource = null, double? LimitValue = null, string? Reason = null)
{
    [JsonIgnore] public string Availability => Available ? "Disponível" : "Indisponível";
    [JsonIgnore] public string Details => Available ? $"{Source} • {Impact}" : Reason ?? "Motivo não informado";
}
public sealed record PowerState(string ActiveSchemeGuid, string ActiveSchemeName, string PowerSource,
    int? CpuBoostAc, int? CpuBoostDc, int? CpuMinAc, int? CpuMinDc, int? CpuMaxAc, int? CpuMaxDc,
    bool BoostSupported, string[] Warnings);
public sealed record ProcessSummaryEntry(string Name, int ProcessId, double? CpuPercent, long? WorkingSetBytes,
    double? DiskBytesPerSecond, double? NetworkBytesPerSecond);
public sealed record TechnicalEvent(string EvidenceId, string Channel, string EventId, DateTimeOffset TimestampUtc,
    string Level, string Provider, string Message);
public sealed record MetricAggregate(string MetricId, string Unit, int Count, double? Average, double? Median,
    double? P95, double? Minimum, double? Maximum, double? TrendPerMinute, double CoveragePercent, string Quality);
public sealed record DiagnosticActionResult(string ActionId, string Phase, string OriginalSchemeGuid,
    string? TemporarySchemeGuid, bool ReadbackVerified, string RollbackState, string[] Warnings,
    MetricAggregate[]? Baseline = null, MetricAggregate[]? Test = null, MetricAggregate[]? Restored = null);
public sealed record DiagnosticResult(int SchemaVersion, string RunId, string Outcome, JsonElement? Inventory = null,
    PowerState? Power = null, SensorCapability[]? SensorCapabilities = null, ProcessSummaryEntry[]? Processes = null,
    TechnicalEvent[]? Events = null, DiagnosticActionResult? Action = null, string[]? Warnings = null, string[]? Limitations = null);
public sealed record DiagnosticFinding(string FindingId, string RuleVersion, string Title, string Description,
    string[] EvidenceIds, string[] MissingData, string Severity, string Confidence, string[] NextSteps,
    string Classification = "INFERENCE")
{
    [JsonIgnore] public string Evidence => EvidenceIds.Length == 0 ? "Sem evidência vinculada" : string.Join(", ", EvidenceIds);
    [JsonIgnore] public string Missing => MissingData.Length == 0 ? "Nenhuma ausência adicional" : string.Join(", ", MissingData);
}
public sealed record DiagnosticRun(string Id, string SessionId, string DeviceId, string Profile, string State,
    DateTimeOffset CreatedAtUtc, DateTimeOffset? CompletedAtUtc, string? CurrentJobId, string[] PendingKinds,
    string[] CompletedKinds, int DurationSeconds, int IntervalMilliseconds, string[] MetricIds, string[] ApprovedChannels,
    int LookbackHours, DiagnosticResult? LatestResult = null, JsonElement? Inventory = null, PowerState? Power = null,
    SensorCapability[]? SensorCapabilities = null, ProcessSummaryEntry[]? Processes = null, TechnicalEvent[]? Events = null,
    DiagnosticFinding[]? Findings = null, string? Error = null, string Origin = "AI")
{
    [JsonIgnore] public string DeviceLabel { get; set; } = "";
    [JsonIgnore] public string ProfileLabel => DiagnosticDisplay.Profile(Profile);
    [JsonIgnore] public string StateLabel => DiagnosticDisplay.RunState(State);
    [JsonIgnore] public string Created => CreatedAtUtc.ToLocalTime().ToString("dd/MM HH:mm:ss", CultureInfo.GetCultureInfo("pt-BR"));
    [JsonIgnore] public string Progress => $"{CompletedKinds.Length} concluídas • {PendingKinds.Length} pendentes";
    [JsonIgnore] public string ReportLabel => $"{Created} • {DeviceLabel} • {ProfileLabel} • {StateLabel} • {Id}";
    [JsonIgnore] public DiagnosticResult? Result => LatestResult;
    [JsonIgnore] public SensorCapability[] Sensors => SensorCapabilities ?? LatestResult?.SensorCapabilities ?? [];
    [JsonIgnore] public DiagnosticFinding[] RunFindings => Findings ?? [];
}
public sealed record DiagnosticProposal(string Id, string SessionId, string DeviceId, string? RunId, string ActionId,
    DiagnosticActionParameters Parameters, string Reason, string[] EvidenceIds, string State, DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc, string PayloadHash, string? JobId = null, PowerState? Before = null,
    DiagnosticActionParameters? After = null, string? RollbackState = null, string? Error = null,
    string? ApprovedBy = null, DateTimeOffset? ApprovedAtUtc = null, string Origin = "AI", string Challenge = "",
    DiagnosticActionResult? ActionResult = null)
{
    [JsonIgnore] public string DeviceLabel { get; set; } = "";
    [JsonIgnore] public string ActionLabel => DiagnosticDisplay.Action(ActionId);
    [JsonIgnore] public string StateLabel => DiagnosticDisplay.ProposalState(State);
    [JsonIgnore] public string Created => CreatedAtUtc.ToLocalTime().ToString("dd/MM HH:mm:ss", CultureInfo.GetCultureInfo("pt-BR"));
    [JsonIgnore] public string Evidence => EvidenceIds.Length == 0 ? "Nenhuma evidência informada" : string.Join(", ", EvidenceIds);
    [JsonIgnore] public string RollbackLabel => DiagnosticDisplay.RollbackState(RollbackState);
}
public sealed record StartDiagnosticRequest(string DeviceId, string Profile, int DurationSeconds = 600,
    int IntervalMilliseconds = 2000, string[]? MetricIds = null, string[]? ApprovedChannels = null,
    int LookbackHours = 24, string? Purpose = null, bool Consent = true);
public sealed record ApproveProposalRequest(string Challenge, string PayloadHash, string Operator = "Operador local");
public sealed record ProposeActionRequest(string DeviceId, string ActionId, DiagnosticActionParameters Parameters, string Reason, string[] EvidenceIds, string? RunId = null);
public sealed record RejectProposalRequest(string Reason, string Operator = "Operador local");
public sealed record DiagnosticOverview(AiDiagnosticSession[] Sessions, DiagnosticRun[] Runs, DiagnosticProposal[] Proposals);
public sealed record DiagnosticMetricCoverage(int Returned, int Total);
public sealed record DiagnosticMetricsResponse(string RunId, DiagnosticSample[] Samples, MetricAggregate[] Aggregates, DiagnosticMetricCoverage Coverage);
public sealed record DiagnosticSample(int SchemaVersion, string RunId, string DeviceId, long Sequence,
    DateTimeOffset CapturedAtUtc, long ElapsedMs, string MetricId, double? Value, string Unit, string Source,
    string SensorId, string Quality, string PowerSource, string[] Flags, string? OriginalLabel = null, string EvidenceId = "")
{
    [JsonIgnore] public string ValueLabel => Value is { } value && double.IsFinite(value) ? value.ToString("0.###", CultureInfo.GetCultureInfo("pt-BR")) + " " + Unit : "Sem valor";
    [JsonIgnore] public string QualityLabel => DiagnosticDisplay.Quality(Quality);
}

public static class DiagnosticDisplay
{
    public static string Profile(string value) => value switch
    {
        "general_health" => "Saúde geral", "thermal_idle" => "Temperatura em repouso", "power_efficiency" => "Eficiência de energia",
        "gpu_idle" => "GPU em repouso", "performance" => "Desempenho", "stability" => "Estabilidade",
        "storage_health" => "Saúde do armazenamento", "custom_readonly" => "Personalizado somente leitura", _ => value
    };
    public static string SessionStatus(string value) => value switch
    {
        "NOT_CONNECTED" => "Não conectado", "ACTIVE" => "Ativo", "EXPIRED" => "Expirado", "REVOKED" => "Revogado", _ => value
    };
    public static string RunState(string value) => value switch
    {
        "QUEUED" => "Na fila", "RUNNING" => "Em execução", "COMPLETED" => "Concluído", "PARTIAL" => "Parcial",
        "FAILED" => "Falhou", "CANCELLED" => "Cancelado", "CANCELLING" => "Cancelando", "INTERRUPTED" => "Interrompido",
        "UNSUPPORTED" => "Não suportado", "PERMISSION_DENIED" => "Permissão negada", _ => value
    };
    public static string ProposalState(string value) => value switch
    {
        "PROPOSED" => "Proposta", "AWAITING_APPROVAL" => "Aguardando aprovação", "APPROVED" => "Aprovada",
        "QUEUED" => "Na fila", "RUNNING" => "Em execução", "ROLLBACK_PENDING" => "Rollback pendente",
        "ROLLED_BACK" => "Rollback concluído", "COMPLETED" => "Concluída", "REJECTED" => "Rejeitada",
        "EXPIRED" => "Expirada", "CANCELLED" => "Cancelada", "FAILED" => "Falhou", "INTERRUPTED" => "Interrompida",
        "ROLLBACK_REQUIRED" => "Rollback necessário", "ROLLBACK_FAILED" => "Falha no rollback", _ => value
    };
    public static string RollbackState(string? value) => value switch
    {
        null or "" => "Não iniciado", "PENDING" => "Pendente", "ROLLBACK_PENDING" => "Pendente",
        "ROLLED_BACK" => "Confirmado pelo agente", "COMPLETED" => "Confirmado pelo agente", "FAILED" or "ROLLBACK_FAILED" => "Falhou",
        "REQUIRED" or "ROLLBACK_REQUIRED" => "Necessário — intervenção requerida", _ => value
    };
    public static string Quality(string value) => value switch
    {
        "MEASURED" => "Medido", "ESTIMATED" => "Estimado", "UNSUPPORTED" => "Não suportado",
        "PERMISSION_DENIED" => "Permissão negada", "ERROR" => "Erro", "STALE" => "Desatualizado", _ => value
    };
    public static string Action(string value) => value switch
    {
        "cpu_boost_disable" => "Desativar temporariamente o boost de CPU", "cpu_boost_restore" => "Restaurar o boost de CPU",
        "cpu_min_state_set" => "Alterar temporariamente o estado mínimo de CPU", "cpu_max_state_set" => "Alterar temporariamente o estado máximo de CPU",
        "power_plan_test_activate" => "Ativar plano de energia temporário de teste", _ => value
    };
    public static string Risk(DiagnosticProposal proposal) => proposal.ActionId switch
    {
        "cpu_boost_disable" or "cpu_max_state_set" or "cpu_min_state_set" => "Pode alterar desempenho e consumo durante o teste. O agente deve restaurar a configuração original e confirmar a leitura; se estiver offline, o rollback pode permanecer pendente.",
        "cpu_boost_restore" or "power_plan_test_activate" => "Altera temporariamente o plano de energia. Só prossiga após conferir dispositivo, parâmetros e evidências; o resultado do rollback é independente do teste.",
        _ => "Ação com efeito no equipamento. Não aprove sem compreender o diff, as evidências e o procedimento de rollback."
    };
}

public static class AiIntegrationGuide
{
    public static readonly string[] Hosts = ["Codex", "Claude Code", "Gemini", "Grok", "Outro"];

    public static string Build(string host, string sessionId)
    {
        if (!Guid.TryParse(sessionId, out _)) throw new InvalidOperationException("Selecione uma sessão de IA válida.");
        var executable = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "..", "ai-bridge", "slt-ai.exe"));
        var config = JsonSerializer.Serialize(new
        {
            mcpServers = new Dictionary<string, object>
            {
                ["slt-disk-manager"] = new { command = executable, args = new[] { "mcp", "--session", sessionId } }
            }
        }, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true });
        return $"Host: {host}\nCompatibilidade desta marca/versão: NOT_TESTED — nenhuma chamada real foi comprovada por este painel.\n\n" +
            "Configuração MCP stdio sanitizada (sem credencial, token administrativo ou segredo):\n" + config +
            $"\n\nAlternativa CLI JSON:\n\"{executable}\" session status --session {sessionId} --json\n" +
            $"\"{executable}\" devices list --session {sessionId} --json\n\n" +
            "O Bridge localiza a credencial DPAPI do usuário atual pelo ID da sessão. Não a copie para comandos, variáveis de ambiente ou arquivos de configuração. " +
            "Revise a política de dados do host: inferência externa pode transmitir as evidências consultadas. Nenhum upload é feito pelo painel.";
    }
}
