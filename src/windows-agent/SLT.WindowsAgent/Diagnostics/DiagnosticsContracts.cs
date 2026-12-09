using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SLT.WindowsAgent;

public static class DiagnosticKinds
{
    public const string Inventory = "DIAG_INVENTORY_EXTENDED";
    public const string Sample = "DIAG_SAMPLE";
    public const string PowerRead = "DIAG_POWER_READ";
    public const string ProcessSummary = "DIAG_PROCESS_SUMMARY";
    public const string EventSummary = "DIAG_EVENT_SUMMARY";
    public const string GpuSample = "DIAG_GPU_SAMPLE";
    public const string PowerApply = "DIAG_POWER_APPLY";
    public const string PowerRollback = "DIAG_POWER_ROLLBACK";

    public static readonly string[] All = [Inventory, Sample, PowerRead, ProcessSummary, EventSummary, GpuSample, PowerApply, PowerRollback];
    public static bool IsDiagnostic(string kind) => All.Contains(kind, StringComparer.Ordinal);
}

public sealed record DiagnosticActionParameters(bool? Ac = null, bool? Dc = null, int? Value = null, int? TestDurationSeconds = null);
public sealed record DiagnosticPlan(
    int SchemaVersion,
    string RunId,
    string SessionId,
    string Profile,
    int DurationSeconds,
    int IntervalMilliseconds,
    string[] MetricIds,
    string[] ApprovedChannels,
    int LookbackHours,
    string? ActionId = null,
    string? ProposalId = null,
    DiagnosticActionParameters? Parameters = null);
public sealed record DiagnosticSample(
    int SchemaVersion,
    string RunId,
    string DeviceId,
    long Sequence,
    DateTimeOffset CapturedAtUtc,
    long ElapsedMs,
    string MetricId,
    double? Value,
    string Unit,
    string Source,
    string SensorId,
    string Quality,
    string PowerSource,
    string[] Flags,
    string? OriginalLabel = null,
    string EvidenceId = "");
public sealed record DiagnosticBatch(int SchemaVersion, string BatchId, string JobId, string RunId, string DeviceId, DiagnosticSample[] Samples);
public sealed record DiagnosticBatchReceipt(string BatchId, int Accepted, int Total, bool Duplicate);
public sealed record SensorCapability(
    string SensorId,
    string MetricId,
    string Label,
    string Unit,
    string Source,
    bool Available,
    string Impact = "PASSIVE",
    string? LimitSource = null,
    double? LimitValue = null,
    string? Reason = null);
public sealed record PowerState(
    string ActiveSchemeGuid,
    string ActiveSchemeName,
    string PowerSource,
    int? CpuBoostAc,
    int? CpuBoostDc,
    int? CpuMinAc,
    int? CpuMinDc,
    int? CpuMaxAc,
    int? CpuMaxDc,
    bool BoostSupported,
    string[] Warnings);
public sealed record ProcessSummaryEntry(string Name, int ProcessId, double? CpuPercent, long? WorkingSetBytes, double? DiskBytesPerSecond, double? NetworkBytesPerSecond);
public sealed record TechnicalEvent(string EvidenceId, string Channel, string EventId, DateTimeOffset TimestampUtc, string Level, string Provider, string Message);
public sealed record MetricAggregate(string MetricId, string Unit, int Count, double? Average, double? Median, double? P95, double? Minimum, double? Maximum, double? TrendPerMinute, double CoveragePercent, string Quality);
public sealed record DiagnosticActionResult(string ActionId, string Phase, string OriginalSchemeGuid, string? TemporarySchemeGuid, bool ReadbackVerified, string RollbackState, string[] Warnings, MetricAggregate[]? Baseline = null, MetricAggregate[]? Test = null, MetricAggregate[]? Restored = null);
public sealed record DiagnosticResult(
    int SchemaVersion,
    string RunId,
    string Outcome,
    JsonElement? Inventory = null,
    PowerState? Power = null,
    SensorCapability[]? SensorCapabilities = null,
    ProcessSummaryEntry[]? Processes = null,
    TechnicalEvent[]? Events = null,
    DiagnosticActionResult? Action = null,
    string[]? Warnings = null,
    string[]? Limitations = null);

public interface IDiagnosticTransport
{
    Task<DiagnosticBatchReceipt> SendBatch(string jobPath, DiagnosticBatch batch, CancellationToken ct);
    Task<bool> CancellationRequested(string jobPath, CancellationToken ct);
}

public interface IDiagnosticCapabilityProvider
{
    string[] GetCapabilities();
}

public sealed class WindowsDiagnosticCapabilities : IDiagnosticCapabilityProvider
{
    public string[] GetCapabilities()
    {
        if (!OperatingSystem.IsWindows()) return [];
        var capabilities = new List<string> { DiagnosticKinds.Inventory, DiagnosticKinds.ProcessSummary, DiagnosticKinds.EventSummary };
        if (NativePdhProvider.IsSupported(false)) capabilities.Add(DiagnosticKinds.Sample);
        if (NativePdhProvider.IsSupported(true)) capabilities.Add(DiagnosticKinds.GpuSample);
        if (WindowsPowerPlatform.IsAvailable())
        {
            capabilities.Add(DiagnosticKinds.PowerRead);
            if (OperatingSystem.IsWindows() && new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator))
                capabilities.Add(DiagnosticKinds.PowerApply);
            if (capabilities.Contains(DiagnosticKinds.PowerApply, StringComparer.Ordinal)) capabilities.Add(DiagnosticKinds.PowerRollback);
        }
        return capabilities.Distinct(StringComparer.Ordinal).ToArray();
    }
}

public interface IDiagnosticClock
{
    DateTimeOffset UtcNow { get; }
    long Timestamp { get; }
    long ElapsedMilliseconds(long started);
    Task Delay(TimeSpan delay, CancellationToken ct);
}

public sealed class SystemDiagnosticClock : IDiagnosticClock
{
    public DateTimeOffset UtcNow => DateTimeOffset.UtcNow;
    public long Timestamp => Stopwatch.GetTimestamp();
    public long ElapsedMilliseconds(long started) => (long)((Stopwatch.GetTimestamp() - started) * 1000.0 / Stopwatch.Frequency);
    public Task Delay(TimeSpan delay, CancellationToken ct) => Task.Delay(delay, ct);
}

public sealed class DiagnosticCancelledException(string message) : OperationCanceledException(message);

public static partial class DiagnosticValidation
{
    private static readonly HashSet<string> Profiles = new(StringComparer.Ordinal)
    {
        "general_health", "thermal_idle", "power_efficiency", "gpu_idle", "performance", "stability", "storage_health", "custom_readonly"
    };
    private static readonly HashSet<string> Actions = new(StringComparer.Ordinal)
    {
        "cpu_boost_disable", "cpu_boost_restore", "cpu_min_state_set", "cpu_max_state_set", "power_plan_test_activate"
    };
    private static readonly HashSet<string> AllowedEventChannels = new(StringComparer.OrdinalIgnoreCase)
    {
        "System",
        "Application",
        "Microsoft-Windows-Diagnostics-Performance/Operational",
        "Microsoft-Windows-Kernel-Power",
        "Microsoft-Windows-WHEA-Logger",
        "Microsoft-Windows-Thermal-Core-Manager",
        "Microsoft-Windows-Kernel-Power/Operational",
        "Microsoft-Windows-WHEA-Logger/Operational",
        "Microsoft-Windows-Thermal-Core/Operational"
    };

    public static IReadOnlyCollection<string> EventChannels => AllowedEventChannels;

    public static void Validate(JobPlan plan, string deviceId)
    {
        var diagnostic = plan.Diagnostic ?? throw new InvalidOperationException("Job de diagnóstico sem plano assinado.");
        if (plan.DiskFingerprint.Length != 0 || plan.DiskPath.Length != 0 || plan.DiskSizeBytes != 0 || plan.LogicalSectorBytes is not (0 or 512) ||
            plan.ImageId.Length != 0 || plan.File is not null || plan.RescueBoot is not null)
            throw new InvalidOperationException("Plano de diagnóstico contém campos de outra operação.");
        if (diagnostic.SchemaVersion != 1 || !Guid.TryParse(diagnostic.RunId, out _) ||
            diagnostic.SessionId.Length != 0 && !Guid.TryParse(diagnostic.SessionId, out _) ||
            !Profiles.Contains(diagnostic.Profile) || diagnostic.DurationSeconds is < 1 or > 1800 ||
            diagnostic.IntervalMilliseconds is < 250 or > 60000 || diagnostic.LookbackHours is < 1 or > 168)
            throw new InvalidOperationException("Plano de diagnóstico inválido ou fora dos limites.");
        ValidateStrings(diagnostic.MetricIds, 64, 129, "métrica");
        if (diagnostic.MetricIds.Distinct(StringComparer.OrdinalIgnoreCase).Count() != diagnostic.MetricIds.Length ||
            diagnostic.MetricIds.Any(id => !MetricIdRegex().IsMatch(id)))
            throw new InvalidOperationException("Lista de métricas inválida ou duplicada.");
        ValidateStrings(diagnostic.ApprovedChannels, 8, 160, "canal");
        if (diagnostic.ApprovedChannels.Distinct(StringComparer.OrdinalIgnoreCase).Count() != diagnostic.ApprovedChannels.Length ||
            diagnostic.ApprovedChannels.Any(channel => !AllowedEventChannels.Contains(channel)))
            throw new InvalidOperationException("Canal de eventos não permitido.");
        if (plan.Kind == DiagnosticKinds.EventSummary && diagnostic.ApprovedChannels.Length == 0)
            throw new InvalidOperationException("Resumo de eventos exige canais aprovados.");
        if (plan.Kind is DiagnosticKinds.PowerApply or DiagnosticKinds.PowerRollback)
            ValidateAction(plan.Kind, diagnostic);
        else if (diagnostic.ActionId is not null || diagnostic.ProposalId is not null || diagnostic.Parameters is not null)
            throw new InvalidOperationException("Parâmetros de ação não são permitidos neste job de leitura.");
        if (plan.DeviceId != deviceId) throw new InvalidOperationException("Dispositivo do plano não corresponde ao certificado.");
    }

    private static void ValidateAction(string kind, DiagnosticPlan diagnostic)
    {
        if (diagnostic.ActionId is null || !Actions.Contains(diagnostic.ActionId) || !Guid.TryParse(diagnostic.ProposalId, out _) || diagnostic.Parameters is null)
            throw new InvalidOperationException("Ação de energia exige proposta e parâmetros assinados.");
        var parameters = diagnostic.Parameters;
        if (parameters.Ac is false && parameters.Dc is not true || parameters.Dc is false && parameters.Ac is not true)
            throw new InvalidOperationException("Ação não seleciona AC nem DC.");
        if (parameters.TestDurationSeconds is < 1 or > 1800) throw new InvalidOperationException("Duração da ação fora do limite.");
        if (kind == DiagnosticKinds.PowerRollback)
        {
            if (diagnostic.ActionId != "cpu_boost_restore" || parameters.Value is not null)
                throw new InvalidOperationException("Rollback assinado deve usar cpu_boost_restore sem novo valor.");
            return;
        }
        if (diagnostic.ActionId == "cpu_boost_disable")
        {
            if (parameters.Value is not (null or 0) || parameters.Ac != true && parameters.Dc != true)
                throw new InvalidOperationException("Desativação de boost exige AC ou DC e valor zero.");
        }
        else if (diagnostic.ActionId is "cpu_min_state_set" or "cpu_max_state_set")
        {
            if (parameters.Value is < 0 or > 100 || parameters.Ac != true && parameters.Dc != true)
                throw new InvalidOperationException("Estado mínimo/máximo exige valor de 0 a 100 e AC ou DC.");
        }
        else if (diagnostic.ActionId == "power_plan_test_activate")
        {
            if (parameters.Ac is not null || parameters.Dc is not null || parameters.Value is not null)
                throw new InvalidOperationException("Ativação de plano temporário não aceita valores de processador.");
        }
        else if (diagnostic.ActionId == "cpu_boost_restore")
            throw new InvalidOperationException("Restauração de boost deve usar DIAG_POWER_ROLLBACK.");
    }

    private static void ValidateStrings(string[]? values, int maxCount, int maxLength, string name)
    {
        if (values is null || values.Length > maxCount || values.Any(value => string.IsNullOrWhiteSpace(value) || value.Length > maxLength || value.Any(char.IsControl)))
            throw new InvalidOperationException($"Lista de {name} excede os limites.");
    }

    [GeneratedRegex("^[a-z0-9][a-z0-9._-]{0,127}$", RegexOptions.CultureInvariant)]
    private static partial Regex MetricIdRegex();
}
