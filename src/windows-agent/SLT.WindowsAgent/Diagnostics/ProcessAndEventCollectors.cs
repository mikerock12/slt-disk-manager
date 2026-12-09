using System.Diagnostics;
using System.Diagnostics.Eventing.Reader;
using System.Security.Cryptography;
using System.Runtime.Versioning;
using System.Text;

namespace SLT.WindowsAgent;

public interface IProcessSummaryCollector
{
    Task<ProcessSummaryEntry[]> Collect(int windowSeconds, CancellationToken ct);
}

public sealed class NativeProcessSummaryCollector(IDiagnosticClock clock) : IProcessSummaryCollector
{
    private sealed record Snapshot(int Id, string Name, TimeSpan Cpu, long WorkingSet);

    public async Task<ProcessSummaryEntry[]> Collect(int windowSeconds, CancellationToken ct)
    {
        var first = SnapshotProcesses();
        var started = clock.Timestamp;
        await clock.Delay(TimeSpan.FromSeconds(windowSeconds), ct);
        var elapsed = Math.Max(0.001, clock.ElapsedMilliseconds(started) / 1000.0);
        var second = SnapshotProcesses();
        var results = new List<ProcessSummaryEntry>();
        foreach (var current in second.Values)
        {
            double? cpu = null;
            if (first.TryGetValue(current.Id, out var previous) && previous.Name == current.Name)
            {
                var delta = (current.Cpu - previous.Cpu).TotalSeconds;
                if (delta >= 0) cpu = Math.Round(delta / elapsed / Environment.ProcessorCount * 100, 3);
            }
            results.Add(new(DiagnosticSanitizer.Identifier(current.Name, 128), current.Id, cpu, current.WorkingSet, null, null));
        }
        return results.OrderByDescending(item => item.CpuPercent ?? -1).ThenByDescending(item => item.WorkingSetBytes ?? 0).ThenBy(item => item.ProcessId).Take(128).ToArray();
    }

    private static Dictionary<int, Snapshot> SnapshotProcesses()
    {
        var result = new Dictionary<int, Snapshot>();
        foreach (var process in Process.GetProcesses())
        {
            using (process)
            {
                try
                {
                    var id = process.Id;
                    if (id == 0) continue;
                    result[id] = new(id, process.ProcessName, process.TotalProcessorTime, process.WorkingSet64);
                }
                catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or PlatformNotSupportedException) { }
            }
        }
        return result;
    }
}

public sealed record TechnicalEventResult(TechnicalEvent[] Events, string[] Warnings);
public interface ITechnicalEventCollector
{
    Task<TechnicalEventResult> Collect(string[] channels, int lookbackHours, CancellationToken ct);
}

[SupportedOSPlatform("windows")]
public sealed class NativeTechnicalEventCollector : ITechnicalEventCollector
{
    public async Task<TechnicalEventResult> Collect(string[] channels, int lookbackHours, CancellationToken ct)
    {
        var accepted = channels.Where(DiagnosticValidation.EventChannels.Contains).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var tasks = accepted.Select(channel => ReadChannel(channel, lookbackHours, ct)).ToArray();
        var groups = await Task.WhenAll(tasks);
        return new(groups.SelectMany(group => group.Events).OrderByDescending(item => item.TimestampUtc).Take(256).ToArray(),
            groups.SelectMany(group => group.Warnings).ToArray());
    }

    private static async Task<TechnicalEventResult> ReadChannel(string channel, int lookbackHours, CancellationToken ct)
    {
        try
        {
            return new(await Task.Run(() =>
            {
            var milliseconds = checked((long)lookbackHours * 60 * 60 * 1000);
            var query = new EventLogQuery(channel, PathType.LogName, $"*[System[TimeCreated[timediff(@SystemTime) <= {milliseconds}]]]") { ReverseDirection = true };
            using var reader = new EventLogReader(query);
            var events = new List<TechnicalEvent>();
            while (events.Count < 128)
            {
                ct.ThrowIfCancellationRequested();
                using var record = reader.ReadEvent();
                if (record is null) break;
                var timestamp = record.TimeCreated is { } created ? new DateTimeOffset(created).ToUniversalTime() : DateTimeOffset.UnixEpoch;
                var provider = DiagnosticSanitizer.Text(record.ProviderName, 160);
                var eventId = record.Id.ToString(System.Globalization.CultureInfo.InvariantCulture);
                string level;
                try { level = record.LevelDisplayName ?? record.Level?.ToString() ?? ""; }
                catch (EventLogException) { level = record.Level?.ToString() ?? ""; }
                string message;
                try { message = record.FormatDescription() ?? ""; }
                catch (EventLogException) { message = ""; }
                message = DiagnosticSanitizer.Text(message, 768);
                var evidence = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
                    string.Join('|', channel, record.RecordId, eventId, timestamp.ToUnixTimeMilliseconds()))));
                events.Add(new(evidence, channel, eventId, timestamp, DiagnosticSanitizer.Text(level, 64), provider, message));
            }
                return events.ToArray();
            }, ct).WaitAsync(TimeSpan.FromSeconds(20), ct), []);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is EventLogException or UnauthorizedAccessException or TimeoutException or InvalidOperationException)
        {
            return new([], ["Canal de eventos indisponível: " + channel + " (" + ex.GetType().Name + ")"]);
        }
    }
}
