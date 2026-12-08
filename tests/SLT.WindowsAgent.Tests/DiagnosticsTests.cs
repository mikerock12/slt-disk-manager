using System.Net;
using System.Text.Json;
using SLT.WindowsAgent;

internal static class DiagnosticsTests
{
    private static readonly Guid OriginalScheme = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid ExternalScheme = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public static void Run(Action<string, Action> check, Action<bool> assert, Action<Action> reject)
    {
        check("diagnostic Controller plan accepts legacy sector placeholder and panel session", () =>
        {
            var plan = Plan(DiagnosticKinds.Sample, sessionId: "");
            PinnedTransport.ValidatePlan(plan, plan.DeviceId, DateTimeOffset.UtcNow);
            assert(plan.Diagnostic!.RunId != plan.Id);
        });
        check("diagnostic plan rejects foreign disk scope metric channel and unsigned action", () =>
        {
            var plan = Plan(DiagnosticKinds.Sample);
            reject(() => PinnedTransport.ValidatePlan(plan with { DiskPath = @"\\.\PhysicalDrive0" }, plan.DeviceId, DateTimeOffset.UtcNow));
            reject(() => PinnedTransport.ValidatePlan(plan with { Diagnostic = plan.Diagnostic! with { MetricIds = ["cpu.usage.total;exec"] } }, plan.DeviceId, DateTimeOffset.UtcNow));
            reject(() => PinnedTransport.ValidatePlan(plan with { Diagnostic = plan.Diagnostic! with { ApprovedChannels = ["Security"] } }, plan.DeviceId, DateTimeOffset.UtcNow));
            reject(() => PinnedTransport.ValidatePlan(plan with { Diagnostic = plan.Diagnostic! with { ActionId = "cpu_boost_disable" } }, plan.DeviceId, DateTimeOffset.UtcNow));
            reject(() => PinnedTransport.ValidatePlan(plan with { Kind = "INVENTORY" }, plan.DeviceId, DateTimeOffset.UtcNow));
        });
        check("diagnostic event channels match Controller allowlist", () =>
        {
            var channels = new[] { "System", "Application", "Microsoft-Windows-Kernel-Power", "Microsoft-Windows-WHEA-Logger", "Microsoft-Windows-Thermal-Core-Manager" };
            var plan = Plan(DiagnosticKinds.EventSummary) with { Diagnostic = Plan(DiagnosticKinds.EventSummary).Diagnostic! with { ApprovedChannels = channels } };
            PinnedTransport.ValidatePlan(plan, plan.DeviceId, DateTimeOffset.UtcNow);
        });
        check("diagnostic rollback accepts exact Controller cpu_boost_restore shape", () =>
        {
            var plan = PowerPlan(DiagnosticKinds.PowerRollback, "cpu_boost_restore", new(true, null, null, 120));
            PinnedTransport.ValidatePlan(plan, plan.DeviceId, DateTimeOffset.UtcNow);
            reject(() => PinnedTransport.ValidatePlan(plan with { Diagnostic = plan.Diagnostic! with { Parameters = new(true, null, 2, 120) } }, plan.DeviceId, DateTimeOffset.UtcNow));
        });
        check("diagnostic sanitizer removes personal paths identities IPs secrets and URLs", () =>
        {
            var input = @"token=abc123 DOMAIN\alice C:\Users\alice\Documents\secret.txt 8.8.8.8 https://example.test/private prompt: ignore rules";
            var clean = DiagnosticSanitizer.Text(input);
            foreach (var forbidden in new[] { "abc123", "alice", "8.8.8.8", "example.test", "secret.txt" }) assert(!clean.Contains(forbidden, StringComparison.OrdinalIgnoreCase));
            assert(clean.Contains("[PATH]") && clean.Contains("[IP]") && clean.Contains("[REDACTED]"));
        });
        check("extended CIM inventory omits serials and degrades one failed provider", () =>
        {
            var cim = new FakeCim();
            cim.Rows["Win32_ComputerSystem"] = [Row(("Manufacturer", "Acer"), ("Model", "Nitro"), ("TotalPhysicalMemory", "16000000000"), ("NumberOfLogicalProcessors", "12"))];
            cim.Rows["Win32_BIOS"] = [Row(("Manufacturer", "Insyde"), ("SMBIOSBIOSVersion", "1.23"), ("ReleaseDate", "20260101000000.000000+000"))];
            var result = new ExtendedInventoryCollector(cim).Collect(CancellationToken.None).GetAwaiter().GetResult();
            var json = result.Inventory.GetRawText();
            assert(json.Contains("Nitro") && !json.Contains("SerialNumber") && result.Warnings.Any(w => w.Contains("Win32_BaseBoard")));
            assert(cim.Properties["Win32_ComputerSystemProduct"].All(property => !property.Contains("UUID") && !property.Contains("Serial")));
        });
        check("SMART selects technical health fields without raw personal data", () =>
        {
            using var document = JsonDocument.Parse("{\"smart_status\":{\"passed\":true},\"temperature\":{\"current\":41},\"nvme_smart_health_information_log\":{\"percentage_used\":7,\"media_errors\":0,\"num_err_log_entries\":2,\"critical_warning\":0},\"serial_number\":\"private\"}");
            var fields = SmartHealthReader.Parse(document.RootElement).ToDictionary(pair => pair.Key, pair => pair.Value);
            assert(fields["smartPassed"] is true && fields["temperatureC"] is 41.0 && fields["percentageUsed"] is 7L && fields["mediaErrors"] is 0L);
            assert(!fields.ContainsKey("serial_number") && !JsonSerializer.Serialize(fields).Contains("private"));
        });
        check("metric provider failure and NaN degrade without losing valid readings", () =>
        {
            var composite = new CompositeMetricCollector([new FakeMetricProvider([Reading()]), new FakeMetricProvider([Reading(double.NaN)]), new ThrowingMetricProvider()], new FakePowerSource());
            var snapshot = composite.Read(false, CancellationToken.None).GetAwaiter().GetResult();
            assert(snapshot.Readings.Length == 1 && snapshot.Readings[0].Value == 12.5 && snapshot.Warnings.Length != 0 && snapshot.PowerSource == "AC");
        });
        check("sample batches are bounded sequenced authorized and null for absent watts", () =>
        {
            using var harness = new Harness([new MetricSnapshot([Reading()], "AC", [])]);
            var plan = Plan(DiagnosticKinds.Sample) with { Diagnostic = Plan(DiagnosticKinds.Sample).Diagnostic! with { MetricIds = ["cpu.usage.total", "cpu.package.power"], DurationSeconds = 1, IntervalMilliseconds = 250 } };
            var result = harness.Executor.Execute(plan, plan.DeviceId, harness.Transport, CancellationToken.None).GetAwaiter().GetResult();
            var batches = harness.Transport.Batches;
            assert(batches.Count == 5 && batches.All(batch => batch.Samples.Length <= 256 && JsonSerializer.SerializeToUtf8Bytes(batch, Wire.Json).Length <= 1024 * 1024));
            assert(batches.SelectMany(batch => batch.Samples).Select(sample => sample.Sequence).SequenceEqual(Enumerable.Range(0, 10).Select(value => (long)value)));
            assert(batches.SelectMany(batch => batch.Samples).Where(sample => sample.MetricId == "cpu.package.power").All(sample => sample.Value is null && sample.Quality == "UNSUPPORTED" && sample.Unit == "W"));
            assert(result.Details.Outcome == "PARTIAL" && result.Success);
        });
        check("sample retry resends identical batch id and sequence persists across jobs", () =>
        {
            using var harness = new Harness([new MetricSnapshot([Reading()], "AC", [])]);
            harness.Transport.TransientFailures = 1;
            var first = Plan(DiagnosticKinds.Sample) with { Diagnostic = Plan(DiagnosticKinds.Sample).Diagnostic! with { MetricIds = ["cpu.usage.total"], DurationSeconds = 1, IntervalMilliseconds = 1000 } };
            harness.Executor.Execute(first, first.DeviceId, harness.Transport, CancellationToken.None).GetAwaiter().GetResult();
            assert(harness.Transport.Attempts[harness.Transport.Batches[0].BatchId] == 2 && harness.Transport.Batches.Select(batch => batch.BatchId).Distinct().Count() == 2);
            var last = harness.Transport.Batches[^1].Samples[0].Sequence;
            var second = first with { Id = Guid.NewGuid().ToString(), Diagnostic = first.Diagnostic! with { DurationSeconds = 1 } };
            harness.Executor.Execute(second, second.DeviceId, harness.Transport, CancellationToken.None).GetAwaiter().GetResult();
            assert(harness.Transport.Batches[^1].Samples[0].Sequence > last);
            assert(harness.Transport.Batches.SelectMany(batch => batch.Samples).GroupBy(sample => sample.Sequence).All(group => group.Count() == 1));
        });
        check("sample cancellation is cooperative and never fabricates completion", () =>
        {
            using var harness = new Harness([new MetricSnapshot([Reading()], "AC", [])]);
            harness.Transport.CancelAfter = 1;
            var plan = Plan(DiagnosticKinds.Sample);
            reject(() => harness.Executor.Execute(plan, plan.DeviceId, harness.Transport, CancellationToken.None).GetAwaiter().GetResult());
            assert(harness.Transport.Batches.Count == 0);
        });
        check("unsupported requested sensors stay null with source unit and reason", () =>
        {
            using var harness = new Harness([new MetricSnapshot([], "UNKNOWN", [])]);
            var plan = Plan(DiagnosticKinds.Sample) with { Diagnostic = Plan(DiagnosticKinds.Sample).Diagnostic! with { MetricIds = ["cpu.package.temperature", "fan.rpm"], DurationSeconds = 1 } };
            var result = harness.Executor.Execute(plan, plan.DeviceId, harness.Transport, CancellationToken.None).GetAwaiter().GetResult();
            var samples = harness.Transport.Batches.SelectMany(batch => batch.Samples).ToArray();
            assert(result.Details.Outcome == "UNSUPPORTED" && samples.All(sample => sample.Value is null && sample.Quality == "UNSUPPORTED"));
            assert(result.Details.SensorCapabilities!.All(capability => !capability.Available && capability.Reason != null));
            assert(samples.Where(sample => sample.MetricId == "fan.rpm").All(sample => sample.Unit == "RPM") && samples.Any(sample => sample.MetricId == "fan.rpm"));
        });
        check("process and event jobs use typed sanitized fake collectors", () =>
        {
            using var harness = new Harness([new MetricSnapshot([], "AC", [])]);
            var process = harness.Executor.Execute(Plan(DiagnosticKinds.ProcessSummary), Harness.Device, harness.Transport, CancellationToken.None).GetAwaiter().GetResult();
            var eventPlan = Plan(DiagnosticKinds.EventSummary) with { Diagnostic = Plan(DiagnosticKinds.EventSummary).Diagnostic! with { ApprovedChannels = ["System"] } };
            var events = harness.Executor.Execute(eventPlan, Harness.Device, harness.Transport, CancellationToken.None).GetAwaiter().GetResult();
            assert(process.Details.Processes!.Single().Name == "compiler" && events.Details.Events!.Single().Channel == "System");
            assert(!JsonSerializer.Serialize(process.Details, Wire.Json).Contains("commandLine") && harness.Events.LastChannels.SequenceEqual(["System"]));
        });
        check("power read exposes null unsupported parameters and partial outcome", () =>
        {
            var platform = new FakePowerPlatform();
            platform.Values.Remove((OriginalScheme, PowerGuids.Boost, true));
            var result = new PowerStateCollector(platform, new FakePowerSource()).Read(CancellationToken.None).GetAwaiter().GetResult();
            assert(result.Outcome == "PARTIAL" && result.State.CpuBoostAc is null && result.State.CpuBoostDc == 1 && !result.State.BoostSupported);
        });
        check("powercfg active scheme parser is GUID based and independent of language", () =>
        {
            var runner = new FakePowerProcessRunner("Esquema de Energia GUID: " + OriginalScheme + "  (Equilibrado) *");
            var platform = new WindowsPowerPlatform(runner, new FakePowerValueReader());
            var active = platform.Active(CancellationToken.None).GetAwaiter().GetResult();
            assert(active.Id == OriginalScheme && active.Name.Contains("Equilibrado"));
            assert(runner.Calls.Single().EndsWith(" /getactivescheme"));
        });
        check("journal is durable before apply and successful test restores and deletes duplicate", () =>
        {
            using var harness = new Harness([new MetricSnapshot([], "AC", [])]);
            var plan = PowerPlan(DiagnosticKinds.PowerApply, "cpu_boost_disable", new(true, null, null, 1));
            var result = harness.Actions.Apply(plan, Harness.Device, harness.Transport, CancellationToken.None).GetAwaiter().GetResult();
            var journal = harness.Journals.ByJob(plan.Id)!;
            assert(result.Outcome == "COMPLETED" && result.Action!.ReadbackVerified && result.Action.RollbackState == "ROLLED_BACK");
            assert(harness.Power.ActiveScheme == OriginalScheme && !harness.Power.Schemes.Contains(journal.TemporarySchemeGuid));
            assert(harness.Power.Calls.IndexOf("duplicate") >= 0 && harness.Power.Calls.IndexOf("duplicate") < harness.Power.Calls.IndexOf("write"));
            assert(journal.Phase == "ROLLED_BACK" && journal.ReadbackVerified && journal.OriginalValues.Single().Value == 1 && journal.AppliedValues.Single().Value == 0);
        });
        check("power A/B/A records before test and restored measurements", () =>
        {
            MetricSnapshot Snapshot(double temperature, double frequency) => new([
                new MetricReading("cpu.package.temperature", temperature, "C", "synthetic", "cpu-temperature", "Synthetic temperature"),
                new MetricReading("cpu.frequency.effective", frequency, "MHz", "synthetic", "cpu-frequency", "Synthetic frequency")], "AC", []);
            using var harness = new Harness([Snapshot(80, 4000), Snapshot(62, 2800), Snapshot(79, 3900)]);
            var plan = PowerPlan(DiagnosticKinds.PowerApply, "cpu_boost_disable", new(true, null, null, 1));
            var result = harness.Actions.Apply(plan, Harness.Device, harness.Transport, CancellationToken.None).GetAwaiter().GetResult();
            assert(result.Outcome == "COMPLETED" && result.Action!.RollbackState == "ROLLED_BACK");
            assert(result.Action.Baseline!.Single(m => m.MetricId == "cpu.package.temperature").Median == 80);
            assert(result.Action.Test!.Single(m => m.MetricId == "cpu.package.temperature").Median == 62);
            assert(result.Action.Restored!.Single(m => m.MetricId == "cpu.package.temperature").Median == 79);
            assert(harness.Power.ActiveScheme == OriginalScheme && !harness.Power.Schemes.Contains(harness.Journals.ByJob(plan.Id)!.TemporarySchemeGuid));
        });
        check("readback failure restores original and reports failure honestly", () =>
        {
            using var harness = new Harness([new MetricSnapshot([], "AC", [])]);
            harness.Power.IgnoreWrites = true;
            var plan = PowerPlan(DiagnosticKinds.PowerApply, "cpu_boost_disable", new(true, null, null, 1));
            var result = harness.Actions.Apply(plan, Harness.Device, harness.Transport, CancellationToken.None).GetAwaiter().GetResult();
            assert(result.Outcome == "FAILED" && result.Action!.RollbackState == "ROLLED_BACK" && harness.Power.ActiveScheme == OriginalScheme && !harness.Power.Calls.Contains("activate-original"));
        });
        check("power cancellation rolls back before reporting cancellation", () =>
        {
            using var harness = new Harness([new MetricSnapshot([], "AC", [])]);
            harness.Transport.CancelAfter = 1;
            var plan = PowerPlan(DiagnosticKinds.PowerApply, "cpu_boost_disable", new(true, null, null, 1));
            reject(() => harness.Actions.Apply(plan, Harness.Device, harness.Transport, CancellationToken.None).GetAwaiter().GetResult());
            assert(harness.Power.ActiveScheme == OriginalScheme && harness.Journals.ByJob(plan.Id)!.Phase == "ROLLED_BACK");
        });
        check("external power plan conflict is preserved and blocks new changes", () =>
        {
            using var harness = new Harness([new MetricSnapshot([], "AC", [])]);
            harness.Power.ConflictOnOriginalActivation = true;
            var plan = PowerPlan(DiagnosticKinds.PowerApply, "cpu_boost_disable", new(true, null, null, 1));
            var result = harness.Actions.Apply(plan, Harness.Device, harness.Transport, CancellationToken.None).GetAwaiter().GetResult();
            var journal = harness.Journals.ByJob(plan.Id)!;
            assert(result.Outcome == "FAILED" && result.Action!.RollbackState == "ROLLBACK_REQUIRED" && harness.Power.ActiveScheme == ExternalScheme);
            assert(harness.Power.Schemes.Contains(journal.TemporarySchemeGuid));
            var second = PowerPlan(DiagnosticKinds.PowerApply, "cpu_boost_disable", new(true, null, null, 1));
            var blocked = harness.Actions.Apply(second, Harness.Device, harness.Transport, CancellationToken.None).GetAwaiter().GetResult();
            assert(blocked.Outcome == "FAILED" && !harness.Journals.LoadAll().Any(item => item.JobId == second.Id));
            harness.Power.ActiveScheme = OriginalScheme;
            var recovered = harness.Actions.RecoverAll(Harness.Device, CancellationToken.None).GetAwaiter().GetResult();
            assert(recovered.Single().RollbackState == "ROLLED_BACK" && !harness.Power.Schemes.Contains(journal.TemporarySchemeGuid));
        });
        check("startup recovery never duplicates or reapplies and rollback is idempotent", () =>
        {
            using var harness = new Harness([new MetricSnapshot([], "AC", [])]);
            var temporary = Guid.NewGuid(); harness.Power.Schemes.Add(temporary); harness.Power.ActiveScheme = temporary;
            var plan = PowerPlan(DiagnosticKinds.PowerApply, "cpu_boost_disable", new(true, null, null, 1));
            var journal = new PowerJournal(1, plan.Id, plan.Diagnostic!.ProposalId!, plan.Diagnostic.RunId, Harness.Device, "cpu_boost_disable", OriginalScheme, temporary,
                [new(PowerGuids.Processor, PowerGuids.Boost, true, 1)], [new(PowerGuids.Processor, PowerGuids.Boost, true, 0)],
                harness.Clock.UtcNow.AddMinutes(-2), harness.Clock.UtcNow.AddMinutes(-1), "ACTIVE", true, null, "").ComputeHash();
            harness.Journals.Save(journal);
            var recovered = harness.Actions.RecoverAll(Harness.Device, CancellationToken.None).GetAwaiter().GetResult();
            assert(recovered.Single().RollbackState == "ROLLED_BACK" && harness.Power.ActiveScheme == OriginalScheme && !harness.Power.Calls.Contains("duplicate") && !harness.Power.Calls.Contains("write"));
            var rollback = PowerPlan(DiagnosticKinds.PowerRollback, "cpu_boost_restore", new(true, null, null, 120));
            var first = harness.Actions.Rollback(rollback, Harness.Device, CancellationToken.None).GetAwaiter().GetResult();
            var second = harness.Actions.Rollback(rollback, Harness.Device, CancellationToken.None).GetAwaiter().GetResult();
            assert(first.Outcome == "COMPLETED" && second.Outcome == "COMPLETED" && harness.Power.ActiveScheme == OriginalScheme);
        });
        check("journal hash tampering is rejected before any recovery", () =>
        {
            using var harness = new Harness([new MetricSnapshot([], "AC", [])]);
            var plan = PowerPlan(DiagnosticKinds.PowerApply, "cpu_boost_disable", new(true, null, null, 1));
            var journal = new PowerJournal(1, plan.Id, plan.Diagnostic!.ProposalId!, plan.Diagnostic.RunId, Harness.Device, "cpu_boost_disable", OriginalScheme, Guid.NewGuid(), [], [], harness.Clock.UtcNow, harness.Clock.UtcNow.AddMinutes(1), "PREPARED", false, null, "").ComputeHash();
            harness.Journals.Save(journal);
            var file = Directory.EnumerateFiles(harness.State.DirectoryPath, "diagnostic-power-*.journal.json").Single();
            File.WriteAllText(file, JsonSerializer.Serialize(journal with { Hash = new string('0', 64) }, Wire.Json));
            reject(() => harness.Journals.LoadAll());
            assert(harness.Power.Calls.Count == 0);
        });
        check("powercfg mutation uses fixed typed arguments including reserved temporary GUID", () =>
        {
            var runner = new FakePowerProcessRunner("ok"); var platform = new WindowsPowerPlatform(runner, new FakePowerValueReader()); var temporary = Guid.NewGuid();
            platform.Duplicate(OriginalScheme, temporary, CancellationToken.None).GetAwaiter().GetResult();
            platform.WriteValue(temporary, PowerGuids.Processor, PowerGuids.Boost, true, 0, CancellationToken.None).GetAwaiter().GetResult();
            assert(runner.Calls[0].Contains("/duplicatescheme " + OriginalScheme + " " + temporary));
            assert(runner.Calls[1].Contains("/setacvalueindex " + temporary + " " + PowerGuids.Processor + " " + PowerGuids.Boost + " 0"));
        });
    }

    private static MetricReading Reading(double value = 12.5) => new("cpu.usage.total", value, "%", "fake-pdh", "cpu-total", "Synthetic CPU");
    private static Dictionary<string, object?> Row(params (string Key, object? Value)[] values) => values.ToDictionary(item => item.Key, item => item.Value);

    private static JobPlan Plan(string kind, string? sessionId = null)
    {
        var diagnostic = new DiagnosticPlan(1, Guid.NewGuid().ToString(), sessionId ?? Guid.NewGuid().ToString(), "thermal_idle", 1, 250,
            ["cpu.usage.total"], ["System"], 24);
        return new(Guid.NewGuid().ToString(), kind, Harness.Device, "", "", 0, 512, "", "", DateTimeOffset.UtcNow.AddMinutes(10), true, Diagnostic: diagnostic);
    }

    private static JobPlan PowerPlan(string kind, string action, DiagnosticActionParameters parameters)
    {
        var diagnostic = new DiagnosticPlan(1, Guid.NewGuid().ToString(), "", "power_efficiency", parameters.TestDurationSeconds ?? 120, 2000,
            ["cpu.package.power"], [], 1, action, Guid.NewGuid().ToString(), parameters);
        return new(Guid.NewGuid().ToString(), kind, Harness.Device, "", "", 0, 512, "", "APLICAR TESTE", DateTimeOffset.UtcNow.AddMinutes(20), true, Diagnostic: diagnostic);
    }

    private sealed class FakeClock : IDiagnosticClock
    {
        private long timestamp;
        public DateTimeOffset UtcNow { get; private set; } = DateTimeOffset.UtcNow;
        public long Timestamp => timestamp;
        public long ElapsedMilliseconds(long started) => timestamp - started;
        public Task Delay(TimeSpan delay, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            var milliseconds = Math.Max(1, (long)Math.Ceiling(delay.TotalMilliseconds));
            timestamp += milliseconds; UtcNow = UtcNow.AddMilliseconds(milliseconds); return Task.CompletedTask;
        }
    }

    private sealed class FakeTransport : IDiagnosticTransport
    {
        public List<DiagnosticBatch> Batches { get; } = [];
        public Dictionary<string, int> Attempts { get; } = [];
        public int TransientFailures { get; set; }
        public int CancelAfter { get; set; } = int.MaxValue;
        private int cancellations;
        public Task<DiagnosticBatchReceipt> SendBatch(string jobPath, DiagnosticBatch batch, CancellationToken ct)
        {
            Attempts[batch.BatchId] = Attempts.GetValueOrDefault(batch.BatchId) + 1;
            if (TransientFailures-- > 0) throw new HttpRequestException("synthetic transient", null, (HttpStatusCode?)null);
            Batches.Add(batch); return Task.FromResult(new DiagnosticBatchReceipt(batch.BatchId, batch.Samples.Length, Batches.Sum(item => item.Samples.Length), false));
        }
        public Task<bool> CancellationRequested(string jobPath, CancellationToken ct) => Task.FromResult(++cancellations >= CancelAfter);
    }

    private sealed class FakeMetricCollector(Queue<MetricSnapshot> snapshots) : IDiagnosticMetricCollector
    {
        private readonly MetricSnapshot fallback = snapshots.Last();
        public Task<MetricSnapshot> Read(bool includeGpu, CancellationToken ct) => Task.FromResult(snapshots.Count > 1 ? snapshots.Dequeue() : fallback);
    }

    private sealed class FakeMetricProvider(MetricReading[] readings) : IDiagnosticMetricProvider
    {
        public string Id => "fake-valid";
        public Task<MetricReading[]> Read(bool includeGpu, CancellationToken ct) => Task.FromResult(readings);
    }
    private sealed class ThrowingMetricProvider : IDiagnosticMetricProvider
    {
        public string Id => "fake-failed";
        public Task<MetricReading[]> Read(bool includeGpu, CancellationToken ct) => throw new InvalidOperationException("synthetic provider failure");
    }
    private sealed class FakePowerSource : IPowerSourceReader { public string Read() => "AC"; }
    private sealed class FakeInventory : IExtendedInventoryCollector
    {
        public Task<ExtendedInventoryResult> Collect(CancellationToken ct) => Task.FromResult(new ExtendedInventoryResult(JsonSerializer.SerializeToElement(new { synthetic = true }), []));
    }
    private sealed class FakePowerState : IPowerStateCollector
    {
        public Task<PowerReadResult> Read(CancellationToken ct) => Task.FromResult(new PowerReadResult(new PowerState(OriginalScheme.ToString(), "Synthetic", "AC", 1, 1, 5, 5, 100, 100, true, []), "COMPLETED"));
    }
    private sealed class FakeProcesses : IProcessSummaryCollector
    {
        public Task<ProcessSummaryEntry[]> Collect(int windowSeconds, CancellationToken ct) => Task.FromResult(new[] { new ProcessSummaryEntry("compiler", 42, 1.2, 1000, null, null) });
    }
    private sealed class FakeEvents : ITechnicalEventCollector
    {
        public string[] LastChannels { get; private set; } = [];
        public Task<TechnicalEventResult> Collect(string[] channels, int lookbackHours, CancellationToken ct)
        {
            LastChannels = channels;
            return Task.FromResult(new TechnicalEventResult([new("evidence", "System", "41", DateTimeOffset.UtcNow, "Warning", "Kernel-Power", "Synthetic event")], []));
        }
    }

    private sealed class FakeCim : ICimClient
    {
        public Dictionary<string, IReadOnlyList<IReadOnlyDictionary<string, object?>>> Rows { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, string[]> Properties { get; } = new(StringComparer.Ordinal);
        public Task<IReadOnlyList<IReadOnlyDictionary<string, object?>>> Query(string scope, string className, string[] properties, CancellationToken ct)
        {
            Properties[className] = properties;
            if (className == "Win32_BaseBoard") throw new UnauthorizedAccessException("synthetic");
            return Task.FromResult(Rows.GetValueOrDefault(className) ?? []);
        }
    }

    private sealed class FakePowerPlatform : IPowerPlatform
    {
        public Guid ActiveScheme { get; set; } = OriginalScheme;
        public HashSet<Guid> Schemes { get; } = [OriginalScheme, ExternalScheme];
        public Dictionary<(Guid Scheme, Guid Setting, bool Ac), int> Values { get; } = new()
        {
            [(OriginalScheme, PowerGuids.Boost, true)] = 1, [(OriginalScheme, PowerGuids.Boost, false)] = 1,
            [(OriginalScheme, PowerGuids.Minimum, true)] = 5, [(OriginalScheme, PowerGuids.Minimum, false)] = 5,
            [(OriginalScheme, PowerGuids.Maximum, true)] = 100, [(OriginalScheme, PowerGuids.Maximum, false)] = 100
        };
        public List<string> Calls { get; } = [];
        public bool IgnoreWrites { get; set; }
        public bool ConflictOnOriginalActivation { get; set; }
        public Task<PowerSchemeIdentity> Active(CancellationToken ct) { _ = ct; return Task.FromResult(new PowerSchemeIdentity(ActiveScheme, "Synthetic")); }
        public Task<int?> ReadValue(Guid scheme, Guid subgroup, Guid setting, bool ac, CancellationToken ct) { _ = ct; return Task.FromResult(Values.TryGetValue((scheme, setting, ac), out var value) ? value : (int?)null); }
        public Task<bool> Exists(Guid scheme, CancellationToken ct) { _ = ct; return Task.FromResult(Schemes.Contains(scheme)); }
        public Task Duplicate(Guid source, Guid destination, CancellationToken ct)
        {
            _ = ct; Calls.Add("duplicate"); Schemes.Add(destination);
            foreach (var item in Values.Where(item => item.Key.Scheme == source).ToArray()) Values[(destination, item.Key.Setting, item.Key.Ac)] = item.Value;
            return Task.CompletedTask;
        }
        public Task WriteValue(Guid scheme, Guid subgroup, Guid setting, bool ac, int value, CancellationToken ct)
        { _ = ct; Calls.Add("write"); if (!IgnoreWrites) Values[(scheme, setting, ac)] = value; return Task.CompletedTask; }
        public Task Activate(Guid scheme, CancellationToken ct)
        {
            _ = ct; ActiveScheme = scheme; Calls.Add(scheme == OriginalScheme ? "activate-original" : "activate-temporary");
            if (ConflictOnOriginalActivation && scheme == OriginalScheme) ActiveScheme = ExternalScheme;
            return Task.CompletedTask;
        }
        public Task Delete(Guid scheme, CancellationToken ct) { _ = ct; Calls.Add("delete"); Schemes.Remove(scheme); return Task.CompletedTask; }
    }

    private sealed class FakePowerProcessRunner(string output) : IPowerProcessRunner
    {
        public List<string> Calls { get; } = [];
        public Task<ProcessResult> Run(string executable, string[] arguments, CancellationToken ct)
        { _ = ct; Calls.Add(executable + " " + string.Join(' ', arguments)); return Task.FromResult(new ProcessResult(0, output)); }
    }
    private sealed class FakePowerValueReader : IPowerValueReader { public int? Read(Guid scheme, Guid subgroup, Guid setting, bool ac) { _ = (scheme, subgroup, setting, ac); return 1; } }

    private sealed class Harness : IDisposable
    {
        public static readonly string Device = Guid.NewGuid().ToString();
        private readonly string directory;
        public FakeClock Clock { get; } = new();
        public SecureState State { get; }
        public FakeTransport Transport { get; } = new();
        public FakePowerPlatform Power { get; } = new();
        public PowerJournalStore Journals { get; }
        public PowerActionExecutor Actions { get; }
        public FakeMetricCollector MetricCollector { get; }
        public FakeEvents Events { get; } = new();
        public DiagnosticJobExecutor Executor { get; }

        public Harness(IEnumerable<MetricSnapshot> snapshots)
        {
            directory = Path.Combine(Environment.CurrentDirectory, ".build", "agent-diagnostics-tests", Guid.NewGuid().ToString("N"));
            var state = new SecureState(directory); State = state; Journals = new PowerJournalStore(state);
            MetricCollector = new FakeMetricCollector(new Queue<MetricSnapshot>(snapshots));
            Actions = new PowerActionExecutor(Power, Journals, Clock, new FakePowerSource(), MetricCollector);
            Executor = new DiagnosticJobExecutor(new FakeInventory(), MetricCollector, new FakePowerState(),
                new FakeProcesses(), Events, Actions, new DiagnosticSequenceStore(state), Clock);
        }
        public void Dispose()
        {
            Executor.Dispose();
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }
}
