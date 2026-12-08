using System.Globalization;
using System.Management;
using System.Runtime.Versioning;
using System.Text.Json;

namespace SLT.WindowsAgent;

public interface ICimClient
{
    Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> Query(string scope, string className, string[] properties, CancellationToken ct);
}

[SupportedOSPlatform("windows")]
public sealed class SystemManagementCimClient : ICimClient
{
    public async Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> Query(string scope, string className, string[] properties, CancellationToken ct)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        return await Task.Run(() => QueryCore(scope, className, properties), ct).WaitAsync(TimeSpan.FromSeconds(12), ct);
    }

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> QueryCore(string scope, string className, string[] properties)
    {
        var query = new SelectQuery(className, string.Join(',', properties));
        using var searcher = new ManagementObjectSearcher(new ManagementScope(scope), new ObjectQuery(query.QueryString));
        searcher.Options.Timeout = TimeSpan.FromSeconds(8);
        searcher.Options.ReturnImmediately = false;
        using var objects = searcher.Get();
        var rows = new List<IReadOnlyDictionary<string, object?>>();
        foreach (ManagementObject item in objects)
        {
            using (item)
            {
                var row = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
                foreach (var property in properties) row[property] = item[property]?.ToString();
                rows.Add(row);
            }
        }
        return rows;
    }
}

public sealed record ExtendedInventoryResult(JsonElement Inventory, string[] Warnings);
public interface IExtendedInventoryCollector
{
    Task<ExtendedInventoryResult> Collect(CancellationToken ct);
}

public sealed class ExtendedInventoryCollector(ICimClient cim) : IExtendedInventoryCollector
{
    private sealed record Section(string Name, string Class, string[] Properties, bool Multiple = false, string Scope = @"root\cimv2");
    private static readonly Section[] Sections =
    [
        new("computerSystem", "Win32_ComputerSystem", ["Manufacturer", "Model", "TotalPhysicalMemory", "NumberOfLogicalProcessors"]),
        new("systemProduct", "Win32_ComputerSystemProduct", ["Vendor", "Name", "Version", "SKUNumber"]),
        new("firmware", "Win32_BIOS", ["Manufacturer", "SMBIOSBIOSVersion", "ReleaseDate"]),
        new("baseBoard", "Win32_BaseBoard", ["Manufacturer", "Product", "Version"]),
        new("operatingSystem", "Win32_OperatingSystem", ["Caption", "Version", "BuildNumber", "LastBootUpTime", "TotalVisibleMemorySize", "FreePhysicalMemory"]),
        new("processors", "Win32_Processor", ["Name", "Manufacturer", "NumberOfCores", "NumberOfLogicalProcessors", "MaxClockSpeed", "CurrentClockSpeed"], true),
        new("gpus", "Win32_VideoController", ["Name", "DriverVersion", "AdapterRAM", "VideoProcessor", "Status"], true),
        new("memoryModules", "Win32_PhysicalMemory", ["Capacity", "Speed", "ConfiguredClockSpeed", "Manufacturer", "PartNumber"], true),
        new("technicalServices", "Win32_Service", ["Name", "DisplayName", "State", "StartMode", "Status"], true),
        new("drivers", "Win32_PnPSignedDriver", ["DeviceName", "DriverVersion", "DriverProviderName", "DriverDate", "Status"], true)
    ];

    public async Task<ExtendedInventoryResult> Collect(CancellationToken ct)
    {
        var output = new Dictionary<string, object?>(StringComparer.Ordinal);
        var warnings = new List<string>();
        foreach (var section in Sections)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var rows = await cim.Query(section.Scope, section.Class, section.Properties, ct);
                var values = rows.Select(row => SanitizeRow(row, section.Properties)).ToArray();
                if (section.Name == "technicalServices") values = values.Where(row => TechnicalService(row.GetValueOrDefault("Name")?.ToString())).ToArray();
                if (section.Name == "drivers") values = values.Where(row => TechnicalDriver(row.GetValueOrDefault("DeviceName")?.ToString())).Take(256).ToArray();
                output[section.Name] = section.Multiple ? values : values.FirstOrDefault();
                if (values.Length == 0) warnings.Add("CIM sem dados: " + section.Class);
                if (section.Name == "operatingSystem" && values.FirstOrDefault() is { } os)
                {
                    if (TryDate(os.GetValueOrDefault("LastBootUpTime"), out var boot))
                        output["uptimeSeconds"] = Math.Max(0, (DateTimeOffset.UtcNow - boot).TotalSeconds);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) when (ex is ManagementException or UnauthorizedAccessException or TimeoutException or InvalidOperationException or System.Runtime.InteropServices.COMException)
            {
                output[section.Name] = section.Multiple ? Array.Empty<Dictionary<string, object?>>() : null;
                warnings.Add("CIM indisponível: " + section.Class + " (" + ex.GetType().Name + ")");
            }
        }
        output["limitations"] = new[]
        {
            "Temperatura, potência, AGESA, EC e RPM não são inferidos do inventário CIM.",
            "AdapterRAM do Win32_VideoController pode ser limitado pelo driver."
        };
        output["warnings"] = warnings.ToArray();
        return new(JsonSerializer.SerializeToElement(output, Wire.Json), warnings.ToArray());
    }

    private static Dictionary<string, object?> SanitizeRow(IReadOnlyDictionary<string, object?> row, string[] properties)
    {
        var result = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var property in properties)
        {
            var value = row.GetValueOrDefault(property)?.ToString();
            result[property] = property switch
            {
                "TotalPhysicalMemory" or "Capacity" or "AdapterRAM" => Unsigned(value),
                "TotalVisibleMemorySize" or "FreePhysicalMemory" => Unsigned(value),
                "NumberOfCores" or "NumberOfLogicalProcessors" or "MaxClockSpeed" or "CurrentClockSpeed" or "Speed" or "ConfiguredClockSpeed" => Integer(value),
                "LastBootUpTime" or "ReleaseDate" or "DriverDate" => TryDate(value, out var date) ? date : null,
                _ => DiagnosticSanitizer.Text(value, 256)
            };
        }
        return result;
    }

    private static ulong? Unsigned(string? value) => ulong.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    private static int? Integer(string? value) => int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : null;
    private static bool TechnicalService(string? name) => !string.IsNullOrWhiteSpace(name) &&
        (name.Equals("wuauserv", StringComparison.OrdinalIgnoreCase) || name.Equals("WinDefend", StringComparison.OrdinalIgnoreCase) ||
         name.Equals("WdNisSvc", StringComparison.OrdinalIgnoreCase) || name.Equals("Sense", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("Nitro", StringComparison.OrdinalIgnoreCase) || name.Contains("Acer", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase));

    private static bool TechnicalDriver(string? name) => !string.IsNullOrWhiteSpace(name) &&
        (name.Contains("AMD", StringComparison.OrdinalIgnoreCase) || name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("Nitro", StringComparison.OrdinalIgnoreCase) || name.Contains("Acer", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("chipset", StringComparison.OrdinalIgnoreCase) || name.Contains("NVMe", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("storage", StringComparison.OrdinalIgnoreCase) || name.Contains("VMD", StringComparison.OrdinalIgnoreCase) ||
         name.Contains("RST", StringComparison.OrdinalIgnoreCase));

    private static bool TryDate(object? value, out DateTimeOffset date)
    {
        date = default;
        if (value is null) return false;
        try
        {
            if (value is DateTimeOffset offset) { date = offset.ToUniversalTime(); return true; }
            var text = value.ToString();
            if (string.IsNullOrWhiteSpace(text)) return false;
            if (DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed)) { date = parsed; return true; }
            if (!OperatingSystem.IsWindows()) return false;
            var converted = ManagementDateTimeConverter.ToDateTime(text);
            date = new DateTimeOffset(converted).ToUniversalTime();
            return true;
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or InvalidCastException) { return false; }
    }
}
