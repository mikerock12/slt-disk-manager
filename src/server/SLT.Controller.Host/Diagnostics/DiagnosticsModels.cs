using System.Text.Json;

namespace Slt.Controller;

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

    public static readonly string[] Defaults = [Inventory, Power, Sensors, Run, Jobs, Cancel, Metrics, Processes, Events, Findings, Propose, Reports];
    public static readonly string[] All = Defaults;
}

public sealed record AiDiagnosticSession(
    string Id,
    string Operator,
    string Purpose,
    bool Consent,
    string[] DeviceIds,
    string[] Scopes,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string DataPolicy,
    string Integration,
    string CredentialHash,
    DateTimeOffset? RevokedAtUtc = null,
    DateTimeOffset? LastAuthenticatedAtUtc = null,
    string? RenewedAtUtc = null)
{
    public string Status => RevokedAtUtc != null ? "REVOKED" : ExpiresAtUtc <= DateTimeOffset.UtcNow ? "EXPIRED" : LastAuthenticatedAtUtc != null ? "ACTIVE" : "NOT_CONNECTED";
}

public sealed record CreateAiSessionRequest(
    string DeviceId,
    string Operator,
    string Purpose,
    bool Consent,
    int DurationMinutes = 60,
    string[]? Scopes = null,
    string DataPolicy = "LOCAL_ONLY",
    string Integration = "GENERIC_MCP");

public sealed record AiSessionCreated(AiDiagnosticSession Session, string Credential, string CredentialDelivery, string Endpoint, string ServerPin);
public sealed record AiSessionRenewRequest(int DurationMinutes = 60);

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
public sealed record DiagnosticRecoveryReceipt(string JobId, string RollbackState, string Message);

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

public sealed record DiagnosticRun(
    string Id,
    string SessionId,
    string DeviceId,
    string Profile,
    string State,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset? CompletedAtUtc,
    string? CurrentJobId,
    string[] PendingKinds,
    string[] CompletedKinds,
    int DurationSeconds,
    int IntervalMilliseconds,
    string[] MetricIds,
    string[] ApprovedChannels,
    int LookbackHours,
    DiagnosticResult? LatestResult = null,
    JsonElement? Inventory = null,
    PowerState? Power = null,
    SensorCapability[]? SensorCapabilities = null,
    ProcessSummaryEntry[]? Processes = null,
    TechnicalEvent[]? Events = null,
    DiagnosticFinding[]? Findings = null,
    string? Error = null,
    string Origin = "AI");

public sealed record DiagnosticFinding(
    string FindingId,
    string RuleVersion,
    string Title,
    string Description,
    string[] EvidenceIds,
    string[] MissingData,
    string Severity,
    string Confidence,
    string[] NextSteps,
    string Classification = "INFERENCE");

public sealed record DiagnosticProposal(
    string Id,
    string SessionId,
    string DeviceId,
    string? RunId,
    string ActionId,
    DiagnosticActionParameters Parameters,
    string Reason,
    string[] EvidenceIds,
    string State,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string PayloadHash,
    string? JobId = null,
    PowerState? Before = null,
    DiagnosticActionParameters? After = null,
    string? RollbackState = null,
    string? Error = null,
    string? ApprovedBy = null,
    DateTimeOffset? ApprovedAtUtc = null,
    string Origin = "AI",
    string Challenge = "",
    DiagnosticActionResult? ActionResult = null);

public sealed record StartDiagnosticRequest(string DeviceId, string Profile, int DurationSeconds = 600, int IntervalMilliseconds = 2000, string[]? MetricIds = null, string[]? ApprovedChannels = null, int LookbackHours = 24, string? Purpose = null, bool Consent = true);
public sealed record ProcessSummaryRequest(string DeviceId, int WindowSeconds = 30);
public sealed record EventSummaryRequest(string DeviceId, string[] ApprovedChannels, int LookbackHours = 24);
public sealed record ProposeActionRequest(string DeviceId, string ActionId, DiagnosticActionParameters Parameters, string Reason, string[] EvidenceIds, string? RunId = null);
public sealed record ApproveProposalRequest(string Challenge, string PayloadHash, string Operator = "Operador local");
public sealed record RejectProposalRequest(string Reason, string Operator = "Operador local");
public sealed record MetricsQuery(string[]? MetricIds = null, string? Aggregation = null, int MaxPoints = 2000, int? IntervalMilliseconds = null);
