using System.Globalization;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SLT.WindowsAgent;

public static class PowerGuids
{
    public static readonly Guid Processor = Guid.Parse("54533251-82be-4824-96c1-47b60b740d00");
    public static readonly Guid Boost = Guid.Parse("be337238-0d82-4146-a960-4f3749d470c7");
    public static readonly Guid Minimum = Guid.Parse("893dee8e-2bef-41e0-89c6-b55d0929964c");
    public static readonly Guid Maximum = Guid.Parse("bc5038f7-23e0-4960-96da-33abaf5935ec");
}

public sealed record PowerSchemeIdentity(Guid Id, string Name);
public interface IPowerPlatform
{
    Task<PowerSchemeIdentity> Active(CancellationToken ct);
    Task<int?> ReadValue(Guid scheme, Guid subgroup, Guid setting, bool ac, CancellationToken ct);
    Task<bool> Exists(Guid scheme, CancellationToken ct);
    Task Duplicate(Guid source, Guid destination, CancellationToken ct);
    Task WriteValue(Guid scheme, Guid subgroup, Guid setting, bool ac, int value, CancellationToken ct);
    Task Activate(Guid scheme, CancellationToken ct);
    Task Delete(Guid scheme, CancellationToken ct);
}

public interface IPowerProcessRunner
{
    Task<ProcessResult> Run(string executable, string[] arguments, CancellationToken ct);
}

public interface IPowerValueReader
{
    int? Read(Guid scheme, Guid subgroup, Guid setting, bool ac);
}

public sealed class NativePowerValueReader : IPowerValueReader
{
    public int? Read(Guid scheme, Guid subgroup, Guid setting, bool ac)
    {
        if (!OperatingSystem.IsWindows()) throw new PlatformNotSupportedException();
        var status = ac ? PowerReadACValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out var value)
            : PowerReadDCValueIndex(IntPtr.Zero, ref scheme, ref subgroup, ref setting, out value);
        if (status == 5) throw new UnauthorizedAccessException("Leitura de energia negada pelo Windows.");
        if (status != 0 || value > int.MaxValue) return null;
        return (int)value;
    }

    [DllImport("powrprof.dll", CharSet = CharSet.Unicode)]
    private static extern uint PowerReadACValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subgroupGuid, ref Guid powerSettingGuid, out uint valueIndex);
    [DllImport("powrprof.dll", CharSet = CharSet.Unicode)]
    private static extern uint PowerReadDCValueIndex(IntPtr rootPowerKey, ref Guid schemeGuid, ref Guid subgroupGuid, ref Guid powerSettingGuid, out uint valueIndex);
}

public sealed partial class WindowsPowerPlatform : IPowerPlatform
{
    private readonly IPowerProcessRunner runner;
    private readonly IPowerValueReader values;

    public WindowsPowerPlatform(IPowerProcessRunner? runner = null, IPowerValueReader? values = null)
    {
        this.runner = runner ?? new PowerProcessRunner();
        this.values = values ?? new NativePowerValueReader();
    }

    public static bool IsAvailable()
    {
        if (!OperatingSystem.IsWindows()) return false;
        var executable = Executable();
        return File.Exists(executable) && !File.GetAttributes(executable).HasFlag(FileAttributes.ReparsePoint);
    }

    private static string Executable() => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "powercfg.exe");

    public async Task<PowerSchemeIdentity> Active(CancellationToken ct)
    {
        var result = await Run(["/getactivescheme"], ct);
        var match = GuidRegex().Match(result.Output);
        if (result.ExitCode != 0 || !match.Success || !Guid.TryParse(match.Value, out var id))
            throw new InvalidOperationException("Não foi possível identificar o esquema de energia ativo por GUID.");
        var name = result.Output[(match.Index + match.Length)..].Replace('*', ' ').Trim().Trim('(', ')').Trim();
        return new(id, DiagnosticSanitizer.Text(name, 160));
    }

    public Task<int?> ReadValue(Guid scheme, Guid subgroup, Guid setting, bool ac, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(values.Read(scheme, subgroup, setting, ac));
    }

    public async Task<bool> Exists(Guid scheme, CancellationToken ct)
        => (await Run(["/query", Id(scheme)], ct)).ExitCode == 0;
    public async Task Duplicate(Guid source, Guid destination, CancellationToken ct)
        => Ensure(await Run(["/duplicatescheme", Id(source), Id(destination)], ct), "duplicar esquema");
    public async Task WriteValue(Guid scheme, Guid subgroup, Guid setting, bool ac, int value, CancellationToken ct)
        => Ensure(await Run([ac ? "/setacvalueindex" : "/setdcvalueindex", Id(scheme), Id(subgroup), Id(setting), value.ToString(CultureInfo.InvariantCulture)], ct), "escrever valor de energia");
    public async Task Activate(Guid scheme, CancellationToken ct) => Ensure(await Run(["/setactive", Id(scheme)], ct), "ativar esquema temporário");
    public async Task Delete(Guid scheme, CancellationToken ct) => Ensure(await Run(["/delete", Id(scheme)], ct), "excluir esquema temporário");

    private Task<ProcessResult> Run(string[] arguments, CancellationToken ct) => runner.Run(Executable(), arguments, ct);
    private static string Id(Guid id) => id.ToString("D", CultureInfo.InvariantCulture);
    private static void Ensure(ProcessResult result, string operation)
    {
        if (result.ExitCode != 0) throw new InvalidOperationException("powercfg falhou ao " + operation + " (código " + result.ExitCode.ToString(CultureInfo.InvariantCulture) + ").");
    }

    [GeneratedRegex(@"(?i)\b[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}\b", RegexOptions.CultureInvariant)]
    private static partial Regex GuidRegex();

    private sealed class PowerProcessRunner : IPowerProcessRunner
    {
        public Task<ProcessResult> Run(string executable, string[] arguments, CancellationToken ct)
            => ProcessRunner.Run(executable, arguments, TimeSpan.FromSeconds(30), 4 * 1024 * 1024, ct);
    }
}

public sealed record PowerReadResult(PowerState State, string Outcome);
public interface IPowerStateCollector
{
    Task<PowerReadResult> Read(CancellationToken ct);
}

public sealed class PowerStateCollector(IPowerPlatform platform, IPowerSourceReader powerSource) : IPowerStateCollector
{
    public async Task<PowerReadResult> Read(CancellationToken ct)
    {
        var warnings = new List<string>();
        PowerSchemeIdentity active;
        try { active = await platform.Active(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException or IOException)
        {
            return new(new("", "", powerSource.Read(), null, null, null, null, null, null, false,
                ["Esquema ativo indisponível (" + ex.GetType().Name + ")"]), "FAILED");
        }
        var boostAc = await Read(active.Id, PowerGuids.Boost, true, warnings, ct);
        var boostDc = await Read(active.Id, PowerGuids.Boost, false, warnings, ct);
        var minAc = await Read(active.Id, PowerGuids.Minimum, true, warnings, ct);
        var minDc = await Read(active.Id, PowerGuids.Minimum, false, warnings, ct);
        var maxAc = await Read(active.Id, PowerGuids.Maximum, true, warnings, ct);
        var maxDc = await Read(active.Id, PowerGuids.Maximum, false, warnings, ct);
        return new(new(active.Id.ToString(), active.Name, powerSource.Read(), boostAc, boostDc, minAc, minDc, maxAc, maxDc,
            boostAc.HasValue && boostDc.HasValue, warnings.Distinct(StringComparer.Ordinal).ToArray()), warnings.Count == 0 ? "COMPLETED" : "PARTIAL");
    }

    private async Task<int?> Read(Guid scheme, Guid setting, bool ac, List<string> warnings, CancellationToken ct)
    {
        try
        {
            var value = await platform.ReadValue(scheme, PowerGuids.Processor, setting, ac, ct);
            if (!value.HasValue) warnings.Add("Parâmetro de energia indisponível: " + setting + (ac ? "/AC" : "/DC"));
            return value;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) when (ex is InvalidOperationException or UnauthorizedAccessException)
        {
            warnings.Add("Parâmetro de energia não lido: " + setting + (ac ? "/AC" : "/DC") + " (" + ex.GetType().Name + ")");
            return null;
        }
    }
}

public sealed record PowerSettingValue(Guid SubgroupGuid, Guid SettingGuid, bool Ac, int Value);
public sealed record PowerJournal(
    int SchemaVersion,
    string JobId,
    string ProposalId,
    string RunId,
    string DeviceId,
    string ActionId,
    Guid OriginalSchemeGuid,
    Guid TemporarySchemeGuid,
    PowerSettingValue[] OriginalValues,
    PowerSettingValue[] AppliedValues,
    DateTimeOffset CreatedAtUtc,
    DateTimeOffset ExpiresAtUtc,
    string Phase,
    bool ReadbackVerified,
    string? Error,
    string Hash)
{
    public PowerJournal ComputeHash() => this with { Hash = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(this with { Hash = "" }, Wire.Json))) };
}

public sealed class PowerJournalStore(SecureState state)
{
    private const string Prefix = "diagnostic-power-";
    private const string Suffix = ".journal.json";
    private readonly object sync = new();

    public void Save(PowerJournal journal)
    {
        lock (sync)
        {
            if (!Guid.TryParse(journal.JobId, out var id) || !Guid.TryParse(journal.ProposalId, out _) || !Guid.TryParse(journal.RunId, out _) ||
                !Guid.TryParse(journal.DeviceId, out _) || journal.OriginalSchemeGuid == journal.TemporarySchemeGuid)
                throw new InvalidOperationException("Journal de energia inválido.");
            state.Write(Name(id), journal.ComputeHash());
        }
    }

    public PowerJournal? ByJob(string jobId)
    {
        if (!Guid.TryParse(jobId, out var id)) return null;
        return ReadFile(state.FilePath(Name(id)));
    }

    public PowerJournal? ByProposal(string proposalId, string deviceId)
        => LoadAll().Where(journal => journal.ProposalId == proposalId && journal.DeviceId == deviceId).OrderByDescending(journal => journal.CreatedAtUtc).FirstOrDefault();

    public PowerJournal? Latest(string deviceId)
        => LoadAll().Where(journal => journal.DeviceId == deviceId).OrderByDescending(journal => journal.CreatedAtUtc).FirstOrDefault();

    public IReadOnlyList<PowerJournal> LoadAll()
    {
        var journals = new List<PowerJournal>();
        foreach (var path in Directory.EnumerateFiles(state.DirectoryPath, Prefix + "*" + Suffix, SearchOption.TopDirectoryOnly))
        {
            if (File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint)) throw new IOException("Journal de energia não pode ser reparse point.");
            var journal = ReadFile(path);
            if (journal is not null) journals.Add(journal);
        }
        return journals;
    }

    private static PowerJournal? ReadFile(string path)
    {
        if (!File.Exists(path)) return null;
        var journal = JsonSerializer.Deserialize<PowerJournal>(File.ReadAllText(path), Wire.Json) ?? throw new InvalidDataException("Journal de energia vazio.");
        var expected = journal.ComputeHash();
        if (!CryptographicOperations.FixedTimeEquals(Encoding.ASCII.GetBytes(expected.Hash), Encoding.ASCII.GetBytes(journal.Hash)))
            throw new InvalidDataException("Integridade do journal de energia inválida.");
        return journal;
    }

    private static string Name(Guid id) => Prefix + id.ToString("N") + Suffix;
}

public sealed record PowerRecoveryResult(string JobId, string RollbackState, string Message);

public sealed class PowerActionExecutor(IPowerPlatform platform, PowerJournalStore journals, IDiagnosticClock clock, IPowerSourceReader? powerSource = null, IDiagnosticMetricCollector? metrics = null)
{
    private readonly SemaphoreSlim gate = new(1, 1);
    private readonly IPowerSourceReader powerSource = powerSource ?? new NativePowerSourceReader();

    public async Task<DiagnosticResult> Apply(JobPlan plan, string deviceId, IDiagnosticTransport transport, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try { return await ApplyCore(plan, deviceId, transport, ct); }
        finally { gate.Release(); }
    }

    private async Task<DiagnosticResult> ApplyCore(JobPlan plan, string deviceId, IDiagnosticTransport transport, CancellationToken ct)
    {
        var diagnostic = plan.Diagnostic!;
        if (journals.LoadAll().Any(journal => journal.DeviceId == deviceId && journal.Phase != "ROLLED_BACK"))
            return Failure(diagnostic, "Existe journal de energia pendente; novas alterações estão bloqueadas até recuperação.", "ROLLBACK_REQUIRED");
        var parameters = diagnostic.Parameters!;
        var duration = TimeSpan.FromSeconds(parameters.TestDurationSeconds ?? diagnostic.DurationSeconds);
        var now = clock.UtcNow;
        if (now + (metrics == null ? duration : 3 * duration) > plan.ExpiresAtUtc) return Failure(diagnostic, "Plano expira antes das fases A/B/A e rollback.", "NOT_REQUIRED");
        PowerState before;
        try { before = (await new PowerStateCollector(platform, powerSource).Read(ct)).State; }
        catch (Exception ex) when (ex is not OperationCanceledException) { return Failure(diagnostic, "Estado de energia não pôde ser revalidado: " + ex.GetType().Name, "NOT_REQUIRED"); }
        if (!Guid.TryParse(before.ActiveSchemeGuid, out var original)) return Failure(diagnostic, "Esquema ativo ausente; nenhuma alteração feita.", "NOT_REQUIRED");
        if (before.Warnings.Length != 0) return Failure(diagnostic, "Revalidação de energia incompleta; alteração bloqueada.", "NOT_REQUIRED");
        var driftCheck = (await new PowerStateCollector(platform, powerSource).Read(ct)).State;
        if (!SameState(before, driftCheck)) return Failure(diagnostic, "Estado de energia mudou durante a revalidação; novo plano é necessário.", "NOT_REQUIRED");
        if (!TryChanges(diagnostic.ActionId!, parameters, before, out var changes, out var validationError))
            return Failure(diagnostic, validationError!, "NOT_REQUIRED");
        var originals = changes.Select(change => new PowerSettingValue(change.SubgroupGuid, change.SettingGuid, change.Ac,
            ReadOriginal(before, change.SettingGuid, change.Ac) ?? throw new InvalidOperationException("Valor original ausente."))).ToArray();
        var temporary = Guid.NewGuid();
        var journal = new PowerJournal(1, plan.Id, diagnostic.ProposalId!, diagnostic.RunId, deviceId, diagnostic.ActionId!, original, temporary,
            originals, changes, now, now + duration, "PREPARED", false, null, "").ComputeHash();
        journals.Save(journal);
        var readback = false;
        MetricAggregate[]? baseline = null, test = null, restored = null;
        try
        {
            if (metrics != null) baseline = await MeasurePhase(duration, journal, transport, ct);
            await platform.Duplicate(original, temporary, ct);
            journal = await SavePhase(journal with { Phase = "DUPLICATED" });
            foreach (var change in changes) await platform.WriteValue(temporary, change.SubgroupGuid, change.SettingGuid, change.Ac, change.Value, ct);
            journal = await SavePhase(journal with { Phase = "VALUES_APPLIED" });
            await VerifyValues(temporary, changes, ct);
            await platform.Activate(temporary, ct);
            journal = await SavePhase(journal with { Phase = "ACTIVE" });
            if ((await platform.Active(ct)).Id != temporary) throw new InvalidOperationException("Readback não confirmou o plano temporário ativo.");
            await VerifyValues(temporary, changes, ct);
            readback = true;
            journal = await SavePhase(journal with { ReadbackVerified = true });
            if (metrics == null) await WatchdogWait(journal, transport, duration, ct);
            else test = await MeasurePhase(duration, journal, transport, ct);
            var rolledBack = await RollbackCore(journal);
            if (metrics != null && rolledBack.RollbackState == "ROLLED_BACK") restored = await MeasurePhase(duration, journal, transport, ct);
            return ActionResult(diagnostic, rolledBack, rolledBack.RollbackState == "ROLLED_BACK" ? "COMPLETED" : "FAILED",
                rolledBack.RollbackState == "ROLLED_BACK" ? "Teste temporário A/B/A concluído e plano original restaurado." : "Teste terminou, mas a restauração exige intervenção.", journal, baseline, test, restored);
        }
        catch (Exception ex)
        {
            var rollback = await RollbackCore(journal with { ReadbackVerified = readback, Error = ex.GetType().Name });
            if (ex is OperationCanceledException)
                throw new DiagnosticCancelledException("Cancelamento recebido; restauração: " + rollback.RollbackState + ".");
            return ActionResult(diagnostic, rollback, "FAILED", "Aplicação falhou (" + ex.GetType().Name + "); restauração: " + rollback.RollbackState + ".", journal, baseline, test, restored);
        }
    }

    public async Task<DiagnosticResult> Rollback(JobPlan plan, string deviceId, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var diagnostic = plan.Diagnostic!;
            var journal = journals.ByProposal(diagnostic.ProposalId!, deviceId);
            if (journal is null && diagnostic.ActionId == "cpu_boost_restore") journal = journals.Latest(deviceId);
            if (journal is null || diagnostic.ActionId != "cpu_boost_restore" && (journal.RunId != diagnostic.RunId || journal.ActionId != diagnostic.ActionId))
                return Failure(diagnostic, "Journal correspondente ausente ou incompatível; nenhum estado foi alterado.", "ROLLBACK_FAILED");
            var result = await RollbackCore(journal);
            return ActionResult(diagnostic, result, result.RollbackState == "ROLLED_BACK" ? "COMPLETED" : "FAILED",
                result.RollbackState == "ROLLED_BACK" ? "Plano original confirmado; plano temporário removido." : "Rollback não concluído; intervenção necessária.", journal);
        }
        finally { gate.Release(); }
    }

    public async Task<PowerRecoveryResult[]> RecoverAll(string deviceId, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            var results = new List<PowerRecoveryResult>();
            foreach (var journal in journals.LoadAll().Where(item => item.DeviceId == deviceId && item.Phase != "ROLLED_BACK"))
            {
                ct.ThrowIfCancellationRequested();
                var result = await RollbackCore(journal);
                results.Add(new(journal.JobId, result.RollbackState, "Recuperação local sem reaplicar alteração."));
            }
            return results.ToArray();
        }
        finally { gate.Release(); }
    }

    private async Task<PowerRecoveryResult> RollbackCore(PowerJournal journal)
    {
        try
        {
            if (journal.Phase == "ROLLED_BACK") return new(journal.JobId, "ROLLED_BACK", "Rollback já confirmado.");
            var active = await platform.Active(CancellationToken.None);
            if (active.Id != journal.OriginalSchemeGuid && active.Id != journal.TemporarySchemeGuid)
                return await Conflict(journal, "Outro esquema foi ativado externamente; ele não será substituído.");
            if (active.Id == journal.TemporarySchemeGuid)
            {
                if (!await platform.Exists(journal.OriginalSchemeGuid, CancellationToken.None)) throw new InvalidOperationException("Esquema original não existe mais.");
                await platform.Activate(journal.OriginalSchemeGuid, CancellationToken.None);
                if ((await platform.Active(CancellationToken.None)).Id != journal.OriginalSchemeGuid)
                    return await Conflict(journal, "Ativação externa impediu confirmar o esquema original.");
            }
            if (await platform.Exists(journal.TemporarySchemeGuid, CancellationToken.None))
            {
                await platform.Delete(journal.TemporarySchemeGuid, CancellationToken.None);
                if (await platform.Exists(journal.TemporarySchemeGuid, CancellationToken.None)) throw new IOException("Plano temporário continua presente.");
            }
            if ((await platform.Active(CancellationToken.None)).Id != journal.OriginalSchemeGuid)
                return await Conflict(journal, "O esquema ativo mudou externamente durante a limpeza.");
            var completed = journal with { Phase = "ROLLED_BACK", Error = null };
            journals.Save(completed);
            return new(journal.JobId, "ROLLED_BACK", "Original ativo e cópia temporária removida.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            var failed = journal with { Phase = "ROLLBACK_FAILED", Error = ex.GetType().Name };
            journals.Save(failed);
            return new(journal.JobId, "ROLLBACK_FAILED", "Falha ao restaurar: " + ex.GetType().Name);
        }
    }

    private async Task<PowerRecoveryResult> Conflict(PowerJournal journal, string message)
    {
        journals.Save(journal with { Phase = "ROLLBACK_REQUIRED", Error = message });
        return new(journal.JobId, "ROLLBACK_REQUIRED", message);
    }

    private async Task<PowerJournal> SavePhase(PowerJournal journal)
    {
        var updated = journal.ComputeHash();
        journals.Save(updated);
        await Task.CompletedTask;
        return updated;
    }

    private async Task WatchdogWait(PowerJournal journal, IDiagnosticTransport transport, TimeSpan duration, CancellationToken ct)
    {
        var started = clock.Timestamp;
        while (clock.ElapsedMilliseconds(started) < duration.TotalMilliseconds)
        {
            if (await transport.CancellationRequested("/agent/v1/jobs/" + Uri.EscapeDataString(journal.JobId), ct))
                throw new DiagnosticCancelledException("Cancelamento solicitado pelo Controller.");
            var remaining = duration.TotalMilliseconds - clock.ElapsedMilliseconds(started);
            await clock.Delay(TimeSpan.FromMilliseconds(Math.Clamp(remaining, 1, 5000)), ct);
        }
    }

    private async Task<MetricAggregate[]> MeasurePhase(TimeSpan duration, PowerJournal journal, IDiagnosticTransport transport, CancellationToken ct)
    {
        if (metrics == null) return [];
        var started = clock.Timestamp; var readings = new List<MetricReading>();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var elapsed = clock.ElapsedMilliseconds(started);
            if (readings.Count > 0 && elapsed >= duration.TotalMilliseconds) break;
            if (await transport.CancellationRequested("/agent/v1/jobs/" + Uri.EscapeDataString(journal.JobId), ct))
                throw new DiagnosticCancelledException("Cancelamento solicitado pelo Controller.");
            var snapshot = await metrics.Read(false, ct);
            readings.AddRange(snapshot.Readings.Where(r => (r.MetricId is "cpu.package.temperature" or "cpu.package.power" or "cpu.frequency.effective" or "cpu.usage.total") && (r.Quality is "MEASURED" or "ESTIMATED")));
            elapsed = clock.ElapsedMilliseconds(started);
            if (elapsed >= duration.TotalMilliseconds) break;
            await clock.Delay(TimeSpan.FromMilliseconds(Math.Clamp(duration.TotalMilliseconds - elapsed, 1, 2000)), ct);
        }
        return readings.GroupBy(r => r.MetricId).Select(group =>
        {
            var ordered = group.Select(r => r.Value).Where(double.IsFinite).Order().ToArray();
            return new MetricAggregate(group.Key, group.First().Unit, ordered.Length,
                ordered.Length == 0 ? null : ordered.Average(), Percentile(ordered, .5), Percentile(ordered, .95),
                ordered.Length == 0 ? null : ordered[0], ordered.Length == 0 ? null : ordered[^1], null,
                ordered.Length == 0 ? 0 : 100, ordered.Length == 0 ? "UNSUPPORTED" : group.Any(r => r.Quality == "MEASURED") ? "MEASURED" : "ESTIMATED");
        }).ToArray();
    }

    private static double? Percentile(double[] sorted, double percentile)
    {
        if (sorted.Length == 0) return null;
        var index = (sorted.Length - 1) * percentile; var lower = (int)Math.Floor(index); var upper = (int)Math.Ceiling(index);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (index - lower);
    }

    private async Task VerifyValues(Guid scheme, PowerSettingValue[] changes, CancellationToken ct)
    {
        foreach (var change in changes)
            if (await platform.ReadValue(scheme, change.SubgroupGuid, change.SettingGuid, change.Ac, ct) != change.Value)
                throw new InvalidOperationException("Readback divergiu do parâmetro aprovado.");
    }

    private static bool TryChanges(string action, DiagnosticActionParameters parameters, PowerState state, out PowerSettingValue[] changes, out string? error)
    {
        changes = [];
        error = null;
        if (action == "power_plan_test_activate") return true;
        var setting = action switch
        {
            "cpu_boost_disable" => PowerGuids.Boost,
            "cpu_min_state_set" => PowerGuids.Minimum,
            "cpu_max_state_set" => PowerGuids.Maximum,
            _ => Guid.Empty
        };
        if (setting == Guid.Empty) { error = "Ação de energia não suportada."; return false; }
        var value = action == "cpu_boost_disable" ? 0 : parameters.Value!.Value;
        if (action == "cpu_min_state_set")
        {
            if (parameters.Ac == true && (!state.CpuMaxAc.HasValue || value > state.CpuMaxAc)) { error = "Novo mínimo AC excede o máximo atual."; return false; }
            if (parameters.Dc == true && (!state.CpuMaxDc.HasValue || value > state.CpuMaxDc)) { error = "Novo mínimo DC excede o máximo atual."; return false; }
        }
        if (action == "cpu_max_state_set")
        {
            if (parameters.Ac == true && (!state.CpuMinAc.HasValue || value < state.CpuMinAc)) { error = "Novo máximo AC é inferior ao mínimo atual."; return false; }
            if (parameters.Dc == true && (!state.CpuMinDc.HasValue || value < state.CpuMinDc)) { error = "Novo máximo DC é inferior ao mínimo atual."; return false; }
        }
        var selected = new List<PowerSettingValue>();
        if (parameters.Ac == true) selected.Add(new(PowerGuids.Processor, setting, true, value));
        if (parameters.Dc == true) selected.Add(new(PowerGuids.Processor, setting, false, value));
        if (selected.Count == 0 || selected.Any(change => ReadOriginal(state, change.SettingGuid, change.Ac) is null))
        { error = "Parâmetro de energia não está disponível no esquema ativo."; return false; }
        changes = selected.ToArray();
        return true;
    }

    private static int? ReadOriginal(PowerState state, Guid setting, bool ac)
        => setting == PowerGuids.Boost ? ac ? state.CpuBoostAc : state.CpuBoostDc
            : setting == PowerGuids.Minimum ? ac ? state.CpuMinAc : state.CpuMinDc
            : setting == PowerGuids.Maximum ? ac ? state.CpuMaxAc : state.CpuMaxDc : null;

    private static bool SameState(PowerState left, PowerState right)
        => left.ActiveSchemeGuid == right.ActiveSchemeGuid && left.CpuBoostAc == right.CpuBoostAc && left.CpuBoostDc == right.CpuBoostDc &&
           left.CpuMinAc == right.CpuMinAc && left.CpuMinDc == right.CpuMinDc && left.CpuMaxAc == right.CpuMaxAc && left.CpuMaxDc == right.CpuMaxDc;

    private static DiagnosticResult Failure(DiagnosticPlan plan, string message, string rollback)
        => new(1, plan.RunId, "FAILED", Action: new(plan.ActionId ?? "", "FAILED", "", null, false, rollback, [message]), Warnings: [message]);
    private static DiagnosticResult ActionResult(DiagnosticPlan plan, PowerRecoveryResult rollback, string outcome, string message, PowerJournal? journal = null,
        MetricAggregate[]? baseline = null, MetricAggregate[]? test = null, MetricAggregate[]? restored = null)
        => new(1, plan.RunId, outcome, Action: new(plan.ActionId ?? "", outcome, journal?.OriginalSchemeGuid.ToString() ?? "", journal?.TemporarySchemeGuid.ToString(),
            journal?.ReadbackVerified ?? false, rollback.RollbackState, [message], baseline, test, restored), Warnings: outcome == "COMPLETED" ? [] : [message]);
}
