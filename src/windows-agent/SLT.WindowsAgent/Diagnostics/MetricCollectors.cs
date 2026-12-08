using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;

namespace SLT.WindowsAgent;

public sealed record MetricReading(string MetricId, double Value, string Unit, string Source, string SensorId, string OriginalLabel, string Quality = "MEASURED", string[]? Flags = null);
public sealed record MetricSnapshot(MetricReading[] Readings, string PowerSource, string[] Warnings);
public interface IDiagnosticMetricProvider
{
    string Id { get; }
    Task<MetricReading[]> Read(bool includeGpu, CancellationToken ct);
}
public interface IDiagnosticMetricCollector
{
    Task<MetricSnapshot> Read(bool includeGpu, CancellationToken ct);
}

public sealed class CompositeMetricCollector(IEnumerable<IDiagnosticMetricProvider> providers, IPowerSourceReader powerSource) : IDiagnosticMetricCollector
{
    private readonly IDiagnosticMetricProvider[] providers = providers.ToArray();

    public async Task<MetricSnapshot> Read(bool includeGpu, CancellationToken ct)
    {
        var readings = new List<MetricReading>();
        var warnings = new List<string>();
        foreach (var provider in providers)
        {
            try { readings.AddRange(await provider.Read(includeGpu, ct)); }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex) { warnings.Add("Provedor " + provider.Id + " falhou: " + ex.GetType().Name); }
            if (provider is NativePdhProvider pdh) warnings.AddRange(pdh.Warnings);
        }
        return new(readings.Where(reading => double.IsFinite(reading.Value)).DistinctBy(reading => reading.SensorId, StringComparer.Ordinal).ToArray(),
            powerSource.Read(), warnings.Distinct(StringComparer.Ordinal).ToArray());
    }
}

public interface IPowerSourceReader
{
    string Read();
}

public sealed class NativePowerSourceReader : IPowerSourceReader
{
    public string Read()
    {
        if (!OperatingSystem.IsWindows() || !GetSystemPowerStatus(out var status)) return "UNKNOWN";
        return status.ACLineStatus switch { 0 => "DC", 1 => "AC", _ => "UNKNOWN" };
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus status);
}

public sealed class NativeMemoryMetricProvider : IDiagnosticMetricProvider
{
    public string Id => "kernel32-memory";
    public Task<MetricReading[]> Read(bool includeGpu, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!OperatingSystem.IsWindows()) return Task.FromResult(Array.Empty<MetricReading>());
        var status = new MemoryStatusEx { Length = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        if (!GlobalMemoryStatusEx(ref status)) throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
        var used = status.TotalPhysical >= status.AvailablePhysical ? status.TotalPhysical - status.AvailablePhysical : 0;
        return Task.FromResult(new[]
        {
            new MetricReading("memory.total.bytes", status.TotalPhysical, "bytes", Id, "kernel32-memory-total", "Total physical memory"),
            new MetricReading("memory.used.bytes", used, "bytes", Id, "kernel32-memory-used", "Used physical memory")
        });
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct MemoryStatusEx
    {
        public uint Length;
        public uint MemoryLoad;
        public ulong TotalPhysical;
        public ulong AvailablePhysical;
        public ulong TotalPageFile;
        public ulong AvailablePageFile;
        public ulong TotalVirtual;
        public ulong AvailableVirtual;
        public ulong AvailableExtendedVirtual;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx buffer);
}

public sealed class WmiThermalMetricProvider(ICimClient cim) : IDiagnosticMetricProvider
{
    public string Id => "wmi-msacpi-thermal";
    public async Task<MetricReading[]> Read(bool includeGpu, CancellationToken ct)
    {
        var rows = await cim.Query(@"root\wmi", "MSAcpi_ThermalZoneTemperature", ["CurrentTemperature", "InstanceName"], ct);
        var readings = new List<MetricReading>();
        for (var index = 0; index < rows.Count; index++)
        {
            var raw = rows[index].GetValueOrDefault("CurrentTemperature")?.ToString();
            if (!double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out var tenthsKelvin)) continue;
            var celsius = tenthsKelvin / 10.0 - 273.15;
            if (!double.IsFinite(celsius) || celsius is < -273.15 or > 1000) continue;
            var label = DiagnosticSanitizer.Text(rows[index].GetValueOrDefault("InstanceName")?.ToString(), 160);
            var sensorId = "wmi-thermal-" + StableId(label + "|" + index);
            readings.Add(new("thermal.zone.temperature", celsius, "C", Id, sensorId, label));
        }
        return readings.ToArray();
    }

    internal static string StableId(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16];
}

public sealed class NativePdhProvider : IDiagnosticMetricProvider, IDisposable
{
    private const uint PdhMoreData = 0x800007D2;
    private const uint PdhFmtDouble = 0x00000200;
    private readonly IDiagnosticClock clock;
    private readonly IntPtr query;
    private readonly List<Counter> counters = [];
    private readonly IntPtr gpuCounter;
    private readonly List<string> startupWarnings = [];
    private bool primed;
    private bool disposed;

    private sealed record Counter(string Path, string MetricId, string Unit, string SensorId, string Label, IntPtr Handle);

    public NativePdhProvider(IDiagnosticClock clock)
    {
        this.clock = clock;
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        Check(PdhOpenQuery(IntPtr.Zero, IntPtr.Zero, out query), "PdhOpenQuery");
        Add(@"\Processor(_Total)\% Processor Time", "cpu.usage.total", "%", "pdh-cpu-total", "Processor total");
        Add(@"\Processor Information(_Total)\% Processor Performance", "cpu.performance.percent", "%", "pdh-cpu-performance", "Processor performance");
        Add(@"\Processor Information(_Total)\Processor Frequency", "cpu.frequency.effective", "MHz", "pdh-cpu-frequency", "Processor frequency");
        Add(@"\PhysicalDisk(_Total)\Disk Bytes/sec", "disk.io.bytes_per_second", "bytes/s", "pdh-disk-total", "Physical disk total");
        Add(@"\Network Interface(_Total)\Bytes Total/sec", "network.io.bytes_per_second", "bytes/s", "pdh-network-total", "Network interfaces total");
        var gpuStatus = PdhAddEnglishCounter(query, @"\GPU Engine(*)\Utilization Percentage", IntPtr.Zero, out gpuCounter);
        if (gpuStatus != 0) startupWarnings.Add("Contador GPU Engine indisponível (PDH 0x" + gpuStatus.ToString("X8", CultureInfo.InvariantCulture) + ")");
    }

    public string Id => "windows-pdh";

    private void Add(string path, string metricId, string unit, string sensorId, string label)
    {
        var status = PdhAddEnglishCounter(query, path, IntPtr.Zero, out var handle);
        if (status == 0) counters.Add(new(path, metricId, unit, sensorId, label, handle));
        else startupWarnings.Add("Contador indisponível: " + metricId + " (PDH 0x" + status.ToString("X8", CultureInfo.InvariantCulture) + ")");
    }

    public async Task<MetricReading[]> Read(bool includeGpu, CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(disposed, this);
        if (!primed)
        {
            Check(PdhCollectQueryData(query), "PdhCollectQueryData");
            primed = true;
            await clock.Delay(TimeSpan.FromMilliseconds(250), ct);
        }
        Check(PdhCollectQueryData(query), "PdhCollectQueryData");
        var readings = new List<MetricReading>();
        foreach (var counter in counters)
        {
            var status = PdhGetFormattedCounterValue(counter.Handle, PdhFmtDouble, out _, out var value);
            if (status == 0 && value.CStatus == 0 && double.IsFinite(value.DoubleValue))
                readings.Add(new(counter.MetricId, value.DoubleValue, counter.Unit, Id, counter.SensorId, counter.Label));
        }
        if (includeGpu && gpuCounter != IntPtr.Zero) readings.AddRange(ReadGpu());
        return readings.ToArray();
    }

    public string[] Warnings => startupWarnings.Distinct(StringComparer.Ordinal).ToArray();

    private MetricReading[] ReadGpu()
    {
        var size = 0u;
        var status = PdhGetFormattedCounterArray(gpuCounter, PdhFmtDouble, ref size, out _, IntPtr.Zero);
        if (status != PdhMoreData || size == 0) return [];
        var buffer = Marshal.AllocHGlobal(checked((int)size));
        try
        {
            status = PdhGetFormattedCounterArray(gpuCounter, PdhFmtDouble, ref size, out var count, buffer);
            if (status != 0) return [];
            var readings = new List<MetricReading>();
            var itemSize = Marshal.SizeOf<PdhFmtCounterValueItem>();
            for (var index = 0; index < count; index++)
            {
                var item = Marshal.PtrToStructure<PdhFmtCounterValueItem>(buffer + checked(index * itemSize));
                if (item.Value.CStatus != 0 || !double.IsFinite(item.Value.DoubleValue)) continue;
                var label = DiagnosticSanitizer.Text(Marshal.PtrToStringUni(item.Name), 160);
                readings.Add(new("gpu.engine.utilization", item.Value.DoubleValue, "%", Id,
                    "pdh-gpu-" + WmiThermalMetricProvider.StableId(label), label));
            }
            if (readings.Count != 0)
                readings.Add(new("gpu.usage", readings.Max(reading => reading.Value), "%", Id, "pdh-gpu-aggregate",
                    "Maximum reported GPU engine utilization", "ESTIMATED", ["MAX_ENGINE"]));
            return readings.ToArray();
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }

    public static bool IsSupported(bool gpu)
    {
        if (!OperatingSystem.IsWindows()) return false;
        var path = gpu ? @"\GPU Engine(*)\Utilization Percentage" : @"\Processor(_Total)\% Processor Time";
        if (PdhOpenQuery(IntPtr.Zero, IntPtr.Zero, out var query) != 0) return false;
        try { return PdhAddEnglishCounter(query, path, IntPtr.Zero, out _) == 0; }
        finally { PdhCloseQuery(query); }
    }

    private static void Check(uint status, string operation)
    {
        if (status != 0) throw new InvalidOperationException(operation + " falhou com PDH 0x" + status.ToString("X8", CultureInfo.InvariantCulture));
    }

    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        if (query != IntPtr.Zero) PdhCloseQuery(query);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValue
    {
        public int CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PdhFmtCounterValueItem
    {
        public IntPtr Name;
        public PdhFmtCounterValue Value;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhOpenQuery(IntPtr dataSource, IntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhAddEnglishCounter(IntPtr query, string fullCounterPath, IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint counterType, out PdhFmtCounterValue value);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern uint PdhGetFormattedCounterArray(IntPtr counter, uint format, ref uint bufferSize, out int itemCount, IntPtr itemBuffer);
    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);
}
