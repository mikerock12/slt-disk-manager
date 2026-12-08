namespace Slt.Controller;

public sealed record DiagnosticProfile(
    string Id,
    int Version,
    string Title,
    string Description,
    string[] RequiredMetrics,
    string[] OptionalMetrics,
    string[] JobKinds,
    int DefaultDurationSeconds,
    int MaximumDurationSeconds,
    int DefaultIntervalMilliseconds,
    bool AllowsLoad = false)
{
    public const string Inventory = "DIAG_INVENTORY_EXTENDED";
    public const string Sample = "DIAG_SAMPLE";
    public const string Power = "DIAG_POWER_READ";
    public const string Processes = "DIAG_PROCESS_SUMMARY";
    public const string Events = "DIAG_EVENT_SUMMARY";
    public const string Gpu = "DIAG_GPU_SAMPLE";
    public const string Apply = "DIAG_POWER_APPLY";
    public const string Rollback = "DIAG_POWER_ROLLBACK";
}

public static class DiagnosticProfiles
{
    private static readonly string[] Common = ["cpu.usage.total", "memory.used.bytes", "memory.total.bytes"];
    private static readonly string[] Thermal = ["cpu.package.temperature", "cpu.package.power", "cpu.frequency.effective", "cpu.frequency.requested", "cpu.throttling"];
    private static readonly string[] OptionalThermal = ["gpu.usage", "gpu.temperature", "gpu.power", "fan.rpm", "disk.temperature", "cpu.usage.per_core", "thermal.zone.temperature"];
    private static readonly string[] EventChannels = ["System", "Application", "Microsoft-Windows-Kernel-Power", "Microsoft-Windows-WHEA-Logger", "Microsoft-Windows-Thermal-Core-Manager"];

    public static readonly DiagnosticProfile[] All =
    [
        new("general_health", 1, "Saúde geral", "Inventário, energia, recursos, processos e eventos técnicos.", Common, ["disk.health", "firmware.version"], [DiagnosticProfile.Inventory, DiagnosticProfile.Power, DiagnosticProfile.Sample, DiagnosticProfile.Processes, DiagnosticProfile.Events], 120, 300, 2000),
        new("thermal_idle", 1, "Temperatura em repouso", "Correlaciona temperatura, carga, frequência, energia, GPU e ventoinhas sem gerar carga.", [.. Common, .. Thermal], OptionalThermal, [DiagnosticProfile.Inventory, DiagnosticProfile.Power, DiagnosticProfile.Processes, DiagnosticProfile.Sample, DiagnosticProfile.Events], 600, 1800, 2000),
        new("power_efficiency", 1, "Eficiência e energia", "Lê plano, alimentação e consumo disponível sem alterar configurações.", ["cpu.package.power"], ["cpu.frequency.effective", "cpu.package.temperature"], [DiagnosticProfile.Inventory, DiagnosticProfile.Power, DiagnosticProfile.Sample], 300, 900, 2000),
        new("gpu_idle", 1, "GPU em repouso", "Separa atividade de GPU e consumo; consulta direta é fase explícita.", ["gpu.usage"], ["gpu.temperature", "gpu.power", "gpu.vram.used.bytes"], [DiagnosticProfile.Inventory, DiagnosticProfile.Sample, DiagnosticProfile.Gpu], 300, 900, 2000),
        new("performance", 1, "Desempenho", "Correlaciona CPU, memória, disco e frequência sem benchmark ou stress.", Common, ["cpu.frequency.effective", "disk.io.bytes_per_second", "network.io.bytes_per_second"], [DiagnosticProfile.Inventory, DiagnosticProfile.Processes, DiagnosticProfile.Sample], 300, 900, 2000),
        new("stability", 1, "Estabilidade", "Procura WHEA, Kernel-Power e eventos técnicos no período autorizado.", Common, ["events.whea", "events.kernel_power"], [DiagnosticProfile.Inventory, DiagnosticProfile.Events, DiagnosticProfile.Sample], 120, 300, 2000),
        new("storage_health", 1, "Saúde do armazenamento", "Usa inventário e leituras SMART existentes, sem autoteste ou escrita.", ["disk.health"], ["disk.temperature"], [DiagnosticProfile.Inventory, DiagnosticProfile.Sample], 60, 300, 5000),
        new("custom_readonly", 1, "Leitura personalizada", "Coleta somente as métricas permitidas e registra cobertura e ausências.", [], [.. Common, .. Thermal, .. OptionalThermal], [DiagnosticProfile.Inventory, DiagnosticProfile.Sample], 300, 1800, 2000)
    ];

    public static DiagnosticProfile Get(string id) => All.SingleOrDefault(p => p.Id == id) ?? throw new ApiException(400, "Perfil de diagnóstico desconhecido.");

    public static string[] ValidateMetrics(DiagnosticProfile profile, string[]? selected)
    {
        var allowed = profile.RequiredMetrics.Concat(profile.OptionalMetrics).Distinct(StringComparer.Ordinal).ToArray();
        var metrics = selected == null || selected.Length == 0 ? allowed : selected.Distinct(StringComparer.Ordinal).ToArray();
        Controller.Ensure(metrics.Length <= 64 && metrics.All(m => allowed.Contains(m)), 400, "Perfil personalizado contém métricas não permitidas.");
        return metrics;
    }

    public static string[] ValidateChannels(string[]? channels)
    {
        var selected = channels == null || channels.Length == 0 ? ["System"] : channels.Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        Controller.Ensure(selected.Length <= 8 && selected.All(c => EventChannels.Contains(c, StringComparer.OrdinalIgnoreCase)), 400, "Canal de eventos não permitido.");
        return selected;
    }
}
