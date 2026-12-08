using System.Globalization;
using System.Text.Json;

namespace SLT.WindowsAgent;

public sealed record SmartHealthResult(JsonElement Storage, string[] Warnings);
public interface ISmartHealthReader
{
    Task<SmartHealthResult> Read(CancellationToken ct);
}

public sealed class SmartHealthReader(ICimClient cim, string? smartctlPath) : ISmartHealthReader
{
    public async Task<SmartHealthResult> Read(CancellationToken ct)
    {
        var warnings = new List<string>();
        var results = new List<Dictionary<string, object?>>();
        IReadOnlyList<IReadOnlyDictionary<string, object?>> disks;
        try { disks = await cim.Query(@"root\cimv2", "Win32_DiskDrive", ["Index", "Model", "Status", "Size", "InterfaceType", "FirmwareRevision"], ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return new(JsonSerializer.SerializeToElement(results), ["Inventário de discos CIM indisponível: " + ex.GetType().Name]); }
        if (string.IsNullOrWhiteSpace(smartctlPath) || !File.Exists(smartctlPath)) return new(JsonSerializer.SerializeToElement(results), ["SMART indisponível: smartctl não configurado."]);
        foreach (var disk in disks.Take(64))
        {
            ct.ThrowIfCancellationRequested();
            var item = new Dictionary<string, object?>(StringComparer.Ordinal)
            {
                ["model"] = DiagnosticSanitizer.Text(disk.GetValueOrDefault("Model")?.ToString(), 160),
                ["status"] = DiagnosticSanitizer.Text(disk.GetValueOrDefault("Status")?.ToString(), 64),
                ["sizeBytes"] = ulong.TryParse(disk.GetValueOrDefault("Size")?.ToString(), out var size) ? size : null,
                ["interface"] = DiagnosticSanitizer.Text(disk.GetValueOrDefault("InterfaceType")?.ToString(), 64),
                ["firmware"] = DiagnosticSanitizer.Text(disk.GetValueOrDefault("FirmwareRevision")?.ToString(), 64),
                ["smartAvailable"] = false
            };
            if (!int.TryParse(disk.GetValueOrDefault("Index")?.ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index is < 0 or > 255)
            {
                item["error"] = "Índice de disco inválido."; results.Add(item); continue;
            }
            try
            {
                var result = await ProcessRunner.Run(smartctlPath, ["--json", "--all", "/dev/pd" + index.ToString(CultureInfo.InvariantCulture)], TimeSpan.FromSeconds(45), 4 * 1024 * 1024, ct);
                if ((result.ExitCode & 7) != 0) throw new InvalidOperationException("smartctl não leu o dispositivo.");
                using var document = JsonDocument.Parse(result.Output);
                foreach (var pair in Parse(document.RootElement)) item[pair.Key] = pair.Value;
                item["smartAvailable"] = true;
                if (result.ExitCode != 0) item["healthWarning"] = "smartctl reportou bits de alerta " + result.ExitCode.ToString(CultureInfo.InvariantCulture) + ".";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                item["error"] = "SMART indisponível (" + ex.GetType().Name + ").";
                warnings.Add("SMART não disponível em disco índice " + index.ToString(CultureInfo.InvariantCulture) + ".");
            }
            results.Add(item);
        }
        return new(JsonSerializer.SerializeToElement(results), warnings.ToArray());
    }

    public static IEnumerable<KeyValuePair<string, object?>> Parse(JsonElement root)
    {
        if (root.TryGetProperty("smart_status", out var status) && status.TryGetProperty("passed", out var passed) && passed.ValueKind is JsonValueKind.True or JsonValueKind.False)
            yield return new("smartPassed", passed.GetBoolean());
        if (root.TryGetProperty("temperature", out var temperature) && temperature.TryGetProperty("current", out var current) && current.TryGetDouble(out var celsius) && double.IsFinite(celsius))
            yield return new("temperatureC", celsius);
        if (root.TryGetProperty("power_on_time", out var powerTime) && powerTime.TryGetProperty("hours", out var hours) && hours.TryGetInt64(out var powerHours))
            yield return new("powerOnHours", powerHours);
        if (root.TryGetProperty("nvme_smart_health_information_log", out var nvme))
        {
            if (nvme.TryGetProperty("percentage_used", out var used) && used.TryGetInt64(out var percentage)) yield return new("percentageUsed", percentage);
            if (nvme.TryGetProperty("media_errors", out var media) && media.TryGetInt64(out var errors)) yield return new("mediaErrors", errors);
            if (nvme.TryGetProperty("num_err_log_entries", out var log) && log.TryGetInt64(out var entries)) yield return new("errorLogEntries", entries);
            if (nvme.TryGetProperty("critical_warning", out var critical) && critical.TryGetInt64(out var warning)) yield return new("criticalWarning", warning);
        }
        if (root.TryGetProperty("ata_smart_attributes", out var attributes) && attributes.TryGetProperty("table", out var table) && table.ValueKind == JsonValueKind.Array)
        {
            var reallocated = FindAttribute(table, 5); var pending = FindAttribute(table, 197); var uncorrectable = FindAttribute(table, 198);
            if (reallocated.HasValue) yield return new("reallocatedSectors", reallocated.Value);
            if (pending.HasValue) yield return new("pendingSectors", pending.Value);
            if (uncorrectable.HasValue) yield return new("uncorrectableSectors", uncorrectable.Value);
        }
    }

    private static long? FindAttribute(JsonElement table, int id)
    {
        foreach (var item in table.EnumerateArray())
            if (item.TryGetProperty("id", out var identifier) && identifier.GetInt32() == id && item.TryGetProperty("raw", out var raw) && raw.TryGetProperty("value", out var value) && value.TryGetInt64(out var parsed)) return parsed;
        return null;
    }
}
