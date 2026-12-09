using System.Net;
using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;

namespace SLT.WindowsAgent;

public sealed record DiagnosticJobResult(bool Success, string Message, DiagnosticResult Details);
public sealed record DiagnosticSequence(long Next);

public sealed class DiagnosticSequenceStore(SecureState state)
{
    private readonly object sync = new();
    public long Reserve(string runId, int count)
    {
        if (!Guid.TryParse(runId, out var id) || count is < 1 or > 256) throw new InvalidOperationException("Reserva de sequência inválida.");
        lock (sync)
        {
            var name = "diagnostic-run-" + id.ToString("N") + ".sequence.json";
            var current = state.Read<DiagnosticSequence>(name)?.Next ?? 0;
            if (current < 0 || current > long.MaxValue - count) throw new InvalidOperationException("Sequência do run esgotada.");
            state.Write(name, new DiagnosticSequence(current + count));
            return current;
        }
    }
}

public sealed class DiagnosticJobExecutor : IDisposable
{
    private static readonly string[] DefaultMetrics = ["cpu.usage.total", "cpu.performance.percent", "cpu.frequency.effective", "memory.total.bytes", "memory.used.bytes", "disk.io.bytes_per_second", "network.io.bytes_per_second"];
    private readonly IExtendedInventoryCollector inventory;
    private readonly IDiagnosticMetricCollector metrics;
    private readonly IPowerStateCollector power;
    private readonly IProcessSummaryCollector processes;
    private readonly ITechnicalEventCollector events;
    private readonly PowerActionExecutor actions;
    private readonly DiagnosticSequenceStore sequences;
    private readonly IDiagnosticClock clock;
    private readonly ISmartHealthReader? smart;
    private readonly IDisposable? nativeMetrics;

    public DiagnosticJobExecutor(IExtendedInventoryCollector inventory, IDiagnosticMetricCollector metrics, IPowerStateCollector power,
        IProcessSummaryCollector processes, ITechnicalEventCollector events, PowerActionExecutor actions,
        DiagnosticSequenceStore sequences, IDiagnosticClock clock, IDisposable? nativeMetrics = null, ISmartHealthReader? smart = null)
    {
        this.inventory = inventory;
        this.metrics = metrics;
        this.power = power;
        this.processes = processes;
        this.events = events;
        this.actions = actions;
        this.sequences = sequences;
        this.clock = clock;
        this.smart = smart;
        this.nativeMetrics = nativeMetrics;
    }

    [SupportedOSPlatform("windows")]
    public static DiagnosticJobExecutor Create(SecureState state, AgentOptions options)
    {
        var clock = new SystemDiagnosticClock();
        var cim = new SystemManagementCimClient();
        var providers = new List<IDiagnosticMetricProvider> { new NativeMemoryMetricProvider(), new WmiThermalMetricProvider(cim) };
        NativePdhProvider? pdh = null;
        try { pdh = new NativePdhProvider(clock); providers.Add(pdh); }
        catch (Exception ex) when (ex is InvalidOperationException or PlatformNotSupportedException or DllNotFoundException or EntryPointNotFoundException) { }
        var metrics = new CompositeMetricCollector(providers, new NativePowerSourceReader());
        var platform = new WindowsPowerPlatform();
        var journals = new PowerJournalStore(state);
        return new(new ExtendedInventoryCollector(cim), metrics, new PowerStateCollector(platform, new NativePowerSourceReader()),
            new NativeProcessSummaryCollector(clock), new NativeTechnicalEventCollector(), new PowerActionExecutor(platform, journals, clock, metrics: metrics),
            new DiagnosticSequenceStore(state), clock, pdh, new SmartHealthReader(cim, options.SmartctlPath));
    }

    public Task<PowerRecoveryResult[]> RecoverAll(string deviceId, CancellationToken ct) => actions.RecoverAll(deviceId, ct);

    public async Task<DiagnosticJobResult> Execute(JobPlan plan, string deviceId, IDiagnosticTransport transport, CancellationToken ct)
    {
        var diagnostic = plan.Diagnostic ?? throw new InvalidOperationException("Plano de diagnóstico ausente.");
        switch (plan.Kind)
        {
            case DiagnosticKinds.Inventory:
            {
                var result = await inventory.Collect(ct);
                var extended = result.Inventory;
                var warnings = result.Warnings.ToList();
                if (smart != null)
                {
                    var storage = await smart.Read(ct);
                    using var document = JsonDocument.Parse(extended.GetRawText());
                    var sections = document.RootElement.EnumerateObject().ToDictionary(property => property.Name, property => property.Value.Clone());
                    sections["storageHealth"] = storage.Storage;
                    extended = JsonSerializer.SerializeToElement(sections);
                    warnings.AddRange(storage.Warnings);
                }
                return Completed(diagnostic, warnings.Count == 0 ? "COMPLETED" : "PARTIAL", "Inventário CIM/SMART coletado sem números de série.", warnings.ToArray(), inventory: extended);
            }
            case DiagnosticKinds.PowerRead:
            {
                var result = await power.Read(ct);
                return Completed(diagnostic, result.Outcome, result.Outcome == "COMPLETED" ? "Estado de energia lido por GUID." : "Estado de energia parcialmente disponível.", result.State.Warnings, power: result.State);
            }
            case DiagnosticKinds.ProcessSummary:
                return await Guard(diagnostic, async () => Completed(diagnostic, "COMPLETED", "Resumo de processos sem caminhos ou argumentos.", processes: await processes.Collect(diagnostic.DurationSeconds, ct)));
            case DiagnosticKinds.EventSummary:
                return await Guard(diagnostic, async () =>
                {
                    var result = await events.Collect(diagnostic.ApprovedChannels, diagnostic.LookbackHours, ct);
                    return Completed(diagnostic, result.Warnings.Length == 0 ? "COMPLETED" : "PARTIAL", "Eventos técnicos sanitizados.", result.Warnings, events: result.Events);
                });
            case DiagnosticKinds.Sample:
                return await Sample(plan, deviceId, transport, false, ct);
            case DiagnosticKinds.GpuSample:
                return await Sample(plan, deviceId, transport, true, ct);
            case DiagnosticKinds.PowerApply:
                return FromAction(await actions.Apply(plan, deviceId, transport, ct));
            case DiagnosticKinds.PowerRollback:
                return FromAction(await actions.Rollback(plan, deviceId, ct));
            default:
                return Completed(diagnostic, "UNSUPPORTED", "Tipo de diagnóstico não suportado.");
        }
    }

    private async Task<DiagnosticJobResult> Sample(JobPlan plan, string deviceId, IDiagnosticTransport transport, bool gpu, CancellationToken ct)
    {
        var diagnostic = plan.Diagnostic!;
        var jobPath = "/agent/v1/jobs/" + Uri.EscapeDataString(plan.Id);
        var requested = diagnostic.MetricIds.Length != 0 ? diagnostic.MetricIds : gpu ? ["gpu.engine.utilization"] : DefaultMetrics;
        var started = clock.Timestamp;
        var measured = 0;
        var unsupported = 0;
        var warnings = new List<string>();
        SensorCapability[] capabilities = [];
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            if (await transport.CancellationRequested(jobPath, ct)) throw new DiagnosticCancelledException("Coleta cancelada pelo Controller.");
            var snapshot = await metrics.Read(gpu, ct);
            warnings.AddRange(snapshot.Warnings);
            var available = snapshot.Readings.Where(reading => !gpu || reading.MetricId.StartsWith("gpu.", StringComparison.Ordinal)).ToArray();
            var selected = new List<MetricReading>();
            var missing = new List<string>();
            foreach (var metric in requested.Distinct(StringComparer.Ordinal))
            {
                var found = available.Where(reading => reading.MetricId == metric).ToArray();
                if (found.Length == 0) { missing.Add(metric); unsupported++; }
                else selected.AddRange(found);
            }
            if (diagnostic.MetricIds.Length == 0) selected.AddRange(available.Where(reading => !requested.Contains(reading.MetricId, StringComparer.Ordinal)));
            selected = selected.DistinctBy(reading => reading.SensorId, StringComparer.Ordinal).Take(256).ToList();
            measured += selected.Count;
            unsupported += missing.Count;
            var elapsed = Math.Max(0, clock.ElapsedMilliseconds(started));
            var samples = selected.Select(reading => NewSample(diagnostic.RunId, deviceId, 0, clock.UtcNow, elapsed, reading, snapshot.PowerSource))
                .Concat(missing.Select(metric => NewSample(diagnostic.RunId, deviceId, 0, clock.UtcNow, elapsed,
                    new MetricReading(metric, 0, UnitFor(metric), "slt-windows-agent", "unsupported-" + WmiThermalMetricProvider.StableId(metric), metric, "UNSUPPORTED"), snapshot.PowerSource)))
                .ToArray();
            if (samples.Length != 0) await SendSamples(plan, deviceId, samples, transport, ct);
            capabilities = Capabilities(available, requested, gpu);
            if (elapsed >= diagnostic.DurationSeconds * 1000L) break;
            var delay = Math.Min(diagnostic.IntervalMilliseconds, Math.Max(1, diagnostic.DurationSeconds * 1000L - elapsed));
            await clock.Delay(TimeSpan.FromMilliseconds(delay), ct);
        }
        var uniqueWarnings = warnings.Distinct(StringComparer.Ordinal).ToArray();
        var outcome = measured == 0 ? "UNSUPPORTED" : unsupported != 0 || uniqueWarnings.Length != 0 ? "PARTIAL" : "COMPLETED";
        var limitations = capabilities.Where(item => !item.Available).Select(item => item.MetricId + ": " + item.Reason).ToArray();
        return Completed(diagnostic, outcome, outcome == "UNSUPPORTED" ? "Nenhuma métrica solicitada está disponível." : "Amostras enviadas em lotes idempotentes.",
            uniqueWarnings, limitations.Length == 0 ? null : limitations, capabilities);
    }

    private async Task SendSamples(JobPlan plan, string deviceId, DiagnosticSample[] samples, IDiagnosticTransport transport, CancellationToken ct)
    {
        var sequence = sequences.Reserve(plan.Diagnostic!.RunId, samples.Length);
        for (var index = 0; index < samples.Length; index++)
        {
            samples[index] = samples[index] with
            {
                Sequence = sequence + index,
                EvidenceId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(samples[index].RunId + "|" + (sequence + index) + "|" + samples[index].MetricId + "|" + samples[index].SensorId)))
            };
        }
        var jobPath = "/agent/v1/jobs/" + Uri.EscapeDataString(plan.Id);
        foreach (var batch in Batches(plan, deviceId, samples))
        {
            Exception? last = null;
            for (var attempt = 1; attempt <= 3; attempt++)
            {
                try
                {
                    await transport.SendBatch(jobPath, batch, ct);
                    last = null;
                    break;
                }
                catch (Exception ex) when (attempt < 3 && Transient(ex))
                {
                    last = ex;
                    await clock.Delay(TimeSpan.FromMilliseconds(100 * attempt), ct);
                }
            }
            if (last is not null) throw last;
        }
    }

    private static IEnumerable<DiagnosticBatch> Batches(JobPlan plan, string deviceId, DiagnosticSample[] samples)
    {
        var offset = 0;
        while (offset < samples.Length)
        {
            var count = Math.Min(256, samples.Length - offset);
            while (count > 1)
            {
                var candidate = new DiagnosticBatch(1, "", plan.Id, plan.Diagnostic!.RunId, deviceId, samples[offset..(offset + count)]);
                if (JsonSerializer.SerializeToUtf8Bytes(candidate, Wire.Json).Length <= 1024 * 1024) break;
                count--;
            }
            var batchSamples = samples[offset..(offset + count)];
            var batch = new DiagnosticBatch(1, "", plan.Id, plan.Diagnostic!.RunId, deviceId, batchSamples);
            var hash = SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(batch, Wire.Json));
            batch = batch with { BatchId = new Guid(hash[..16]).ToString() };
            if (JsonSerializer.SerializeToUtf8Bytes(batch, Wire.Json).Length > 1024 * 1024) throw new InvalidOperationException("Amostra individual excede 1 MiB.");
            yield return batch;
            offset += count;
        }
    }

    private async Task<DiagnosticJobResult> Guard(DiagnosticPlan plan, Func<Task<DiagnosticJobResult>> action)
    {
        try { return await action(); }
        catch (OperationCanceledException) { throw; }
        catch (UnauthorizedAccessException) { return Completed(plan, "PERMISSION_DENIED", "Permissão negada pelo Windows."); }
        catch (Exception ex) { return Completed(plan, "FAILED", "Coletor falhou: " + ex.GetType().Name); }
    }

    private static DiagnosticJobResult FromAction(DiagnosticResult result)
        => new(result.Outcome != "FAILED", result.Action?.Warnings.FirstOrDefault() ?? result.Outcome, result);

    private static DiagnosticJobResult Completed(DiagnosticPlan plan, string outcome, string message, string[]? warnings = null,
        string[]? limitations = null, SensorCapability[]? capabilities = null, JsonElement? inventory = null, PowerState? power = null,
        ProcessSummaryEntry[]? processes = null, TechnicalEvent[]? events = null)
        => new(outcome != "FAILED", message, new(1, plan.RunId, outcome, inventory, power, capabilities, processes, events, null, warnings ?? [], limitations ?? []));

    private static DiagnosticSample NewSample(string runId, string deviceId, long sequence, DateTimeOffset captured, long elapsed,
        MetricReading reading, string powerSource)
    {
        var unsupported = reading.Quality == "UNSUPPORTED";
        var evidence = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(runId + "|" + sequence + "|" + reading.MetricId + "|" + reading.SensorId)));
        return new(1, runId, deviceId, sequence, captured, elapsed, reading.MetricId, unsupported ? null : reading.Value,
            reading.Unit, reading.Source, reading.SensorId, reading.Quality, powerSource, reading.Flags ?? [],
            DiagnosticSanitizer.Text(reading.OriginalLabel, 160), evidence);
    }

    private static SensorCapability[] Capabilities(MetricReading[] readings, string[] requested, bool gpu)
    {
        var available = readings.Select(reading => new SensorCapability(reading.SensorId, reading.MetricId,
            DiagnosticSanitizer.Text(reading.OriginalLabel, 160), reading.Unit, reading.Source, true,
            gpu ? "MAY_WAKE_GPU" : "PASSIVE")).ToList();
        foreach (var metric in requested.Where(metric => readings.All(reading => reading.MetricId != metric)))
            available.Add(new("unsupported-" + WmiThermalMetricProvider.StableId(metric), metric, metric, UnitFor(metric), "none", false,
                gpu ? "MAY_WAKE_GPU" : "PASSIVE", Reason: "Nenhum provedor nativo expôs esta métrica; valor permanece null."));
        return available.OrderBy(item => item.MetricId).ThenBy(item => item.SensorId).ToArray();
    }

    private static string UnitFor(string metric)
        => metric.EndsWith(".temperature", StringComparison.Ordinal) ? "C" : metric.Contains("power", StringComparison.Ordinal) || metric.EndsWith(".watts", StringComparison.Ordinal) ? "W"
            : metric.Contains("frequency", StringComparison.Ordinal) ? "MHz" : metric.Contains("rpm", StringComparison.OrdinalIgnoreCase) ? "RPM" : metric.Contains("utilization", StringComparison.Ordinal) || metric.Contains("usage", StringComparison.Ordinal) || metric.Contains("percent", StringComparison.Ordinal) || metric.Contains("committed", StringComparison.Ordinal) ? "%"
            : metric.Contains("bytes_per_second", StringComparison.Ordinal) || metric.Contains("throughput", StringComparison.Ordinal) ? "bytes/s" : metric.Contains("bytes", StringComparison.Ordinal) || metric.Contains("available", StringComparison.Ordinal) ? "bytes" : "";

    private static bool Transient(Exception ex) => ex is IOException || ex is HttpRequestException { StatusCode: null } ||
        ex is HttpRequestException { StatusCode: HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests } ||
        ex is HttpRequestException { StatusCode: >= (HttpStatusCode)500 };

    public void Dispose() => nativeMetrics?.Dispose();
}
