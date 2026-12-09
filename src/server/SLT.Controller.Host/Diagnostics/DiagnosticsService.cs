using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Slt.Controller;

public sealed class DiagnosticsService
{
    private readonly Controller controller;
    private readonly Dictionary<string, List<DateTimeOffset>> requests = new(StringComparer.Ordinal);
    private static readonly string[] ActiveJobs = ["QUEUED", "RUNNING", "CANCELLING"];
    private static readonly string[] ActiveRuns = ["QUEUED", "RUNNING", "CANCELLING"];
    private static readonly string[] Actions = ["cpu_boost_disable", "cpu_boost_restore", "cpu_min_state_set", "cpu_max_state_set", "power_plan_test_activate"];

    public DiagnosticsService(Controller controller) => this.controller = controller;
    private Store Db => controller.Db;
    private static string Now() => DateTimeOffset.UtcNow.ToString("O");

    public void ReconcileAfterRestart()
    {
        foreach (var run in Db.All<DiagnosticRun>("diagnostic-run").Where(r => ActiveRuns.Contains(r.State)))
            Db.Put("diagnostic-run", run.Id, run with { State = "INTERRUPTED", CurrentJobId = null, CompletedAtUtc = DateTimeOffset.UtcNow, Error = "Controller reiniciado; nenhuma coleta ou alteração foi reenviada automaticamente." });
        foreach (var proposal in Db.All<DiagnosticProposal>("diagnostic-proposal").Where(p => p.State is "QUEUED" or "RUNNING" or "ROLLBACK_PENDING"))
            Db.Put("diagnostic-proposal", proposal.Id, proposal with { State = "INTERRUPTED", RollbackState = proposal.JobId == null ? "NOT_REQUIRED" : "ROLLBACK_REQUIRED", Error = "Reconciliação local do agente necessária; não houve reenvio automático." });
    }

    public AiSessionCreated CreateSession(CreateAiSessionRequest request)
    {
        var device = controller.Device(request.DeviceId);
        Controller.Ensure(device.TrustStatus == "TRUSTED", 403, "Dispositivo não autorizado.");
        Controller.Ensure(request.Consent && request.Purpose.Trim().Length is >= 3 and <= 500, 400, "Finalidade e consentimento do responsável são obrigatórios.");
        Controller.Ensure(request.Operator.Trim().Length is >= 2 and <= 128, 400, "Informe o operador local responsável.");
        Controller.Ensure(request.DurationMinutes is >= 1 and <= 480, 400, "Sessão deve durar de 1 minuto a 8 horas.");
        Controller.Ensure(request.DataPolicy is "LOCAL_ONLY" or "LOCAL_MODEL" or "EXTERNAL_REVIEWED", 400, "Política de dados inválida.");
        var scopes = (request.Scopes ?? DiagnosticScopes.Defaults).Distinct(StringComparer.Ordinal).ToArray();
        Controller.Ensure(scopes.Length > 0 && scopes.All(DiagnosticScopes.All.Contains), 400, "Escopo de sessão desconhecido.");
        Controller.Ensure(!scopes.Contains("actions:approve") && !scopes.Contains("admin"), 400, "Escopo administrativo não é permitido.");
        Controller.Ensure(request.Integration.Length is >= 2 and <= 64 && request.Integration.All(c => char.IsAsciiLetterOrDigit(c) || c is '_' or '-'), 400, "Identificação da integração inválida.");
        var credential = "sltai_" + Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var session = new AiDiagnosticSession(Guid.NewGuid().ToString(), $"{request.Operator.Trim()} (local: {Environment.UserName})", DiagnosticRedaction.Text(request.Purpose), true,
            [device.Id], scopes, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(request.DurationMinutes), request.DataPolicy, request.Integration, Wire.Hash(credential));
        Db.Put("ai-session", session.Id, session);
        Db.Log("local-admin", "ai.session.created", $"{session.Id} device={device.Id} expires={session.ExpiresAtUtc:O} scopes={string.Join(',', scopes)}");
        return new(Public(session), credential, "DPAPI_CURRENT_USER_PRIVATE_FILE", controller.AiLoopbackUrl, controller.Certificates.Pin);
    }

    public AiDiagnosticSession[] Sessions() => Db.All<AiDiagnosticSession>("ai-session").Select(Public).OrderByDescending(s => s.CreatedAtUtc).ToArray();

    public AiDiagnosticSession RenewSession(string id, int minutes)
    {
        Controller.Ensure(minutes is >= 1 and <= 480, 400, "Renovação deve ficar entre 1 minuto e 8 horas.");
        var session = Session(id); Controller.Ensure(session.RevokedAtUtc == null, 409, "Sessão revogada não pode ser renovada.");
        session = session with { ExpiresAtUtc = DateTimeOffset.UtcNow.AddMinutes(minutes), RenewedAtUtc = Now() };
        Db.Put("ai-session", id, session); Db.Log("local-admin", "ai.session.renewed", $"{id} expires={session.ExpiresAtUtc:O}");
        return Public(session);
    }

    public AiDiagnosticSession RevokeSession(string id)
    {
        var session = Session(id);
        if (session.RevokedAtUtc == null)
        {
            session = session with { RevokedAtUtc = DateTimeOffset.UtcNow };
            Db.Put("ai-session", id, session);
            foreach (var run in Db.All<DiagnosticRun>("diagnostic-run").Where(r => r.SessionId == id && ActiveRuns.Contains(r.State)))
            {
                if (run.CurrentJobId != null && Db.Get<Job>("job", run.CurrentJobId) is { } job && ActiveJobs.Contains(job.State)) controller.Cancel(job.Id);
                else Db.Put("diagnostic-run", run.Id, run with { State = "CANCELLED", CompletedAtUtc = DateTimeOffset.UtcNow });
            }
            foreach (var proposal in Db.All<DiagnosticProposal>("diagnostic-proposal").Where(p => p.SessionId == id && p.State is "AWAITING_APPROVAL" or "APPROVED" or "QUEUED"))
            {
                if (proposal.JobId != null && Db.Get<Job>("job", proposal.JobId) is { } job && ActiveJobs.Contains(job.State)) controller.Cancel(job.Id);
                Db.Put("diagnostic-proposal", proposal.Id, proposal with { State = proposal.JobId == null ? "CANCELLED" : "ROLLBACK_PENDING" });
            }
            Db.Log("local-admin", "ai.session.revoked", id);
        }
        return Public(session);
    }

    public AiDiagnosticSession Authenticate(string authorization)
    {
        const string prefix = "Bearer sltai_";
        Controller.Ensure(authorization.StartsWith(prefix, StringComparison.Ordinal) && authorization.Length == prefix.Length + 64 && authorization[prefix.Length..].All(Uri.IsHexDigit), 401, "Credencial de sessão AI obrigatória.");
        var hash = Wire.Hash(authorization[7..]);
        var session = Db.All<AiDiagnosticSession>("ai-session").SingleOrDefault(s => Controller.SafeEquals(s.CredentialHash, hash)) ?? throw new ApiException(401, "Sessão AI inválida.");
        Controller.Ensure(session.RevokedAtUtc == null, 401, "Sessão AI revogada.");
        Controller.Ensure(session.ExpiresAtUtc > DateTimeOffset.UtcNow, 401, "Sessão AI expirada.");
        RateLimit(session.Id);
        if (session.LastAuthenticatedAtUtc == null || session.LastAuthenticatedAtUtc < DateTimeOffset.UtcNow.AddSeconds(-5))
        {
            session = session with { LastAuthenticatedAtUtc = DateTimeOffset.UtcNow };
            Db.Put("ai-session", session.Id, session);
        }
        return session;
    }

    private void RateLimit(string sessionId)
    {
        if (!requests.TryGetValue(sessionId, out var calls)) requests[sessionId] = calls = [];
        calls.RemoveAll(t => t < DateTimeOffset.UtcNow.AddMinutes(-1));
        Controller.Ensure(calls.Count < 120, 429, "Limite de 120 chamadas AI por minuto excedido.");
        Controller.Ensure(requests.Values.Sum(v => v.Count) < 1200, 429, "Limite global de chamadas AI excedido.");
        calls.Add(DateTimeOffset.UtcNow);
    }

    public AiDiagnosticSession RequireScope(AiDiagnosticSession session, string scope)
    {
        Controller.Ensure(session.Scopes.Contains(scope), 403, $"A sessão não possui o escopo {scope}.");
        Controller.Ensure(session.RevokedAtUtc == null && session.ExpiresAtUtc > DateTimeOffset.UtcNow, 401, "Sessão expirada ou revogada.");
        return session;
    }

    public AiDiagnosticSession SessionInfo(AiDiagnosticSession session) => Public(session);

    public Device[] Devices(AiDiagnosticSession session)
    {
        RequireScope(session, DiagnosticScopes.Inventory);
        return session.DeviceIds.Select(controller.Device).ToArray();
    }

    public object Inventory(AiDiagnosticSession session, string deviceId)
    {
        RequireScope(session, DiagnosticScopes.Inventory); DeviceInScope(session, deviceId);
        var device = controller.Device(deviceId);
        var latest = Db.All<DiagnosticRun>("diagnostic-run").Where(r => r.DeviceId == deviceId && r.SessionId == session.Id && r.Inventory != null).OrderByDescending(r => r.CreatedAtUtc).FirstOrDefault();
        var warnings = latest == null ? ["Inventário estendido ainda não coletado nesta sessão; inicie general_health ou thermal_idle. Os dados básicos são do último heartbeat."] : Array.Empty<string>();
        return new { device, inventory = latest?.Inventory, baseInventory = device.Inventory, collectedAtUtc = latest?.CompletedAtUtc, warnings };
    }

    public object Power(AiDiagnosticSession session, string deviceId)
    {
        RequireScope(session, DiagnosticScopes.Power); DeviceInScope(session, deviceId);
        var latest = LatestPower(deviceId, session.Id);
        if (latest == null) throw new ApiException(404, "Energia ainda não lida nesta sessão; execute power_efficiency ou thermal_idle.");
        return new { deviceId, power = latest.Power, collectedAtUtc = latest.CompletedAtUtc, warnings = latest.Power!.Warnings };
    }

    public object Sensors(AiDiagnosticSession session, string deviceId)
    {
        RequireScope(session, DiagnosticScopes.Sensors); DeviceInScope(session, deviceId);
        var latest = Db.All<DiagnosticRun>("diagnostic-run").Where(r => r.DeviceId == deviceId && r.SessionId == session.Id && r.SensorCapabilities != null).OrderByDescending(r => r.CreatedAtUtc).FirstOrDefault();
        if (latest == null) throw new ApiException(404, "Capacidades de sensores ainda não lidas; execute um perfil de diagnóstico.");
        return new { deviceId, sensors = latest.SensorCapabilities, collectedAtUtc = latest.CompletedAtUtc };
    }

    public DiagnosticRun StartRun(AiDiagnosticSession session, StartDiagnosticRequest request)
    {
        RequireScope(session, DiagnosticScopes.Run); DeviceInScope(session, request.DeviceId);
        RequireScopesForKinds(session, DiagnosticProfiles.Get(request.Profile).JobKinds);
        return CreateRun(session.Id, request, "AI");
    }

    public DiagnosticRun StartPanelRun(StartDiagnosticRequest request, string operatorName)
    {
        Controller.Ensure(request.Consent, 400, "Consentimento é obrigatório para diagnóstico pelo painel.");
        var run = CreateRun("", request, "PANEL_NATIVE");
        Db.Log("local-admin", "diagnostic.run.started", $"{run.Id} device={run.DeviceId} profile={run.Profile} operator={DiagnosticRedaction.Text(operatorName, 128)}");
        return run;
    }

    public DiagnosticRun StartProcesses(AiDiagnosticSession session, ProcessSummaryRequest request)
    {
        RequireScope(session, DiagnosticScopes.Processes); RequireScope(session, DiagnosticScopes.Run); DeviceInScope(session, request.DeviceId);
        RequireScopesForKinds(session, [DiagnosticProfile.Processes, DiagnosticProfile.Sample]);
        Controller.Ensure(request.WindowSeconds is >= 1 and <= 300, 400, "Janela de processos deve ficar entre 1 e 300 segundos.");
        return CreateRun(session.Id, new(request.DeviceId, "performance", request.WindowSeconds, 1000, ["cpu.usage.total", "memory.used.bytes"], [], 1), "AI", [DiagnosticProfile.Processes, DiagnosticProfile.Sample]);
    }

    public DiagnosticRun StartEvents(AiDiagnosticSession session, EventSummaryRequest request)
    {
        RequireScope(session, DiagnosticScopes.Events); RequireScope(session, DiagnosticScopes.Run); DeviceInScope(session, request.DeviceId);
        Controller.Ensure(request.LookbackHours is >= 1 and <= 168, 400, "Intervalo de eventos deve ficar entre 1 e 168 horas.");
        return CreateRun(session.Id, new(request.DeviceId, "stability", 30, 2000, [], request.ApprovedChannels, request.LookbackHours), "AI", [DiagnosticProfile.Events]);
    }

    private void RequireScopesForKinds(AiDiagnosticSession session, IEnumerable<string> kinds)
    {
        foreach (var kind in kinds.Distinct())
        {
            var scope = kind switch
            {
                DiagnosticProfile.Inventory => DiagnosticScopes.Inventory,
                DiagnosticProfile.Power => DiagnosticScopes.Power,
                DiagnosticProfile.Processes => DiagnosticScopes.Processes,
                DiagnosticProfile.Events => DiagnosticScopes.Events,
                DiagnosticProfile.Sample or DiagnosticProfile.Gpu => DiagnosticScopes.Sensors,
                _ => null
            };
            if (scope != null) RequireScope(session, scope);
        }
    }

    private DiagnosticRun CreateRun(string sessionId, StartDiagnosticRequest request, string origin, string[]? forcedKinds = null)
    {
        var profile = DiagnosticProfiles.Get(request.Profile);
        Controller.Ensure(request.DurationSeconds is >= 1 && request.DurationSeconds <= profile.MaximumDurationSeconds && request.DurationSeconds <= 1800, 400, "Duração fora dos limites do perfil.");
        Controller.Ensure(request.IntervalMilliseconds is >= 250 and <= 60000, 400, "Intervalo deve ficar entre 250 e 60000 ms.");
        Controller.Ensure(request.LookbackHours is >= 1 and <= 168, 400, "Lookback fora do limite.");
        var device = controller.Device(request.DeviceId);
        Controller.Ensure(device.TrustStatus == "TRUSTED" && device.Inventory != null && device.LastSeenAtUtc > DateTimeOffset.UtcNow.AddSeconds(-45), 409, "Agente offline ou não autorizado.");
        Controller.Ensure(!Db.All<Job>("job").Any(j => j.Plan.DeviceId == device.Id && ActiveJobs.Contains(j.State)), 409, "O dispositivo possui tarefa ativa; diagnóstico cede prioridade a operações existentes.");
        Controller.Ensure(!Db.All<DiagnosticRun>("diagnostic-run").Any(r => r.DeviceId == device.Id && ActiveRuns.Contains(r.State)), 409, "Já existe um perfil ativo neste dispositivo.");
        Controller.Ensure(Db.All<DiagnosticRun>("diagnostic-run").Count(r => ActiveRuns.Contains(r.State)) < 4, 429, "Limite de quatro diagnósticos simultâneos.");
        var requestedKinds = forcedKinds ?? profile.JobKinds;
        var kinds = requestedKinds.Where(k => device.Inventory!.Capabilities.Contains(k)).ToArray();
        var missing = requestedKinds.Except(kinds).Select(k => $"{k}: UNSUPPORTED").ToArray();
        Controller.Ensure(kinds.Length > 0, 409, "Agente não oferece capacidades de diagnóstico compatíveis.");
        var id = Guid.NewGuid().ToString(); var metrics = DiagnosticProfiles.ValidateMetrics(profile, request.MetricIds); var channels = DiagnosticProfiles.ValidateChannels(request.ApprovedChannels);
        var result = new DiagnosticResult(1, id, missing.Length == 0 ? "RUNNING" : "PARTIAL", Warnings: [], Limitations: missing);
        var run = new DiagnosticRun(id, sessionId, device.Id, profile.Id, "CREATED", DateTimeOffset.UtcNow, null, null, kinds, [], request.DurationSeconds,
            request.IntervalMilliseconds, metrics, channels, request.LookbackHours, LatestResult: result, Findings: [], Origin: origin);
        Db.Put("diagnostic-run", id, run);
        if (sessionId.Length > 0) Db.Log($"ai-session:{sessionId}", "diagnostic.run.started", $"{id} device={device.Id} profile={profile.Id}");
        return QueueNext(run);
    }

    private DiagnosticRun QueueNext(DiagnosticRun run)
    {
        if (run.PendingKinds.Length == 0) return CompleteRun(run);
        var kind = run.PendingKinds[0]; var device = controller.Device(run.DeviceId);
        Controller.Ensure(device.Inventory?.Capabilities.Contains(kind) == true, 409, "Capacidade de diagnóstico deixou de estar disponível.");
        Controller.Ensure(!Db.All<Job>("job").Any(j => j.Plan.DeviceId == device.Id && ActiveJobs.Contains(j.State)), 409, "Outra tarefa assumiu prioridade no dispositivo.");
        var jobId = Guid.NewGuid().ToString();
        var seconds = kind == DiagnosticProfile.Sample ? run.DurationSeconds : Math.Min(run.DurationSeconds, 60);
        var diagnostic = new DiagnosticPlan(1, run.Id, run.SessionId, run.Profile, seconds, run.IntervalMilliseconds, run.MetricIds, run.ApprovedChannels, run.LookbackHours);
        var expiry = DateTimeOffset.UtcNow.AddSeconds(seconds).AddMinutes(10);
        var plan = new JobPlan(jobId, kind, device.Id, "", "", 0, 512, "", "", expiry, true, Diagnostic: diagnostic);
        var job = new Job(jobId, plan, "QUEUED", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow);
        Db.Put("job", jobId, job);
        run = run with { State = "QUEUED", CurrentJobId = jobId };
        Db.Put("diagnostic-run", run.Id, run); Db.Log(device.Id, "diagnostic.job.queued", $"{jobId} {kind} run={run.Id}");
        return run;
    }

    public void Revalidate(Job job)
    {
        var plan = job.Plan.Diagnostic ?? throw new ApiException(400, "Job de diagnóstico sem plano tipado.");
        Controller.Ensure(plan.SchemaVersion == 1 && Guid.TryParse(plan.RunId, out _) && plan.DurationSeconds is >= 1 and <= 1800 && plan.IntervalMilliseconds is >= 250 and <= 60000, 400, "Plano de diagnóstico inválido.");
        var run = Db.Get<DiagnosticRun>("diagnostic-run", plan.RunId);
        if (run == null) Controller.Ensure(plan.ProposalId != null && job.Plan.Kind is DiagnosticProfile.Apply or DiagnosticProfile.Rollback, 404, "Execução de diagnóstico não encontrada.");
        else Controller.Ensure(run.DeviceId == job.Plan.DeviceId && run.SessionId == plan.SessionId, 403, "Run não pertence ao dispositivo/sessão.");
        if (plan.SessionId.Length > 0) Session(plan.SessionId);
        Controller.Ensure(controller.Device(job.Plan.DeviceId).Inventory?.Capabilities.Contains(job.Plan.Kind) == true, 409, "Agente não suporta o job.");
        if (job.Plan.Kind == DiagnosticProfile.Apply || job.Plan.Kind == DiagnosticProfile.Rollback)
        {
            var proposal = Db.Get<DiagnosticProposal>("diagnostic-proposal", plan.ProposalId ?? "") ?? throw new ApiException(404, "Proposta não encontrada.");
            Controller.Ensure(proposal.State is "QUEUED" or "RUNNING" && proposal.ExpiresAtUtc > DateTimeOffset.UtcNow && proposal.DeviceId == job.Plan.DeviceId, 409, "Proposta expirada ou não aprovada.");
        }
    }

    public Job GetJob(AiDiagnosticSession session, string id)
    {
        RequireScope(session, DiagnosticScopes.Jobs);
        var job = controller.GetJob(id); var plan = job.Plan.Diagnostic ?? throw new ApiException(403, "Job fora do módulo de diagnóstico.");
        Controller.Ensure(plan.SessionId == session.Id, 403, "Job pertence a outra sessão.");
        return job;
    }

    public Job CancelJob(AiDiagnosticSession session, string id)
    {
        RequireScope(session, DiagnosticScopes.Cancel); _ = GetJob(session, id);
        var job = controller.Cancel(id); JobCancelled(job); return job;
    }

    public void JobCancelled(Job job)
    {
        if (job.Plan.Diagnostic is not { } plan || job.State != "CANCELLED") return;
        if (Db.Get<DiagnosticRun>("diagnostic-run", plan.RunId) is { } run && ActiveRuns.Contains(run.State))
            Db.Put("diagnostic-run", run.Id, run with { State = "CANCELLED", CurrentJobId = null, CompletedAtUtc = DateTimeOffset.UtcNow });
        if (plan.ProposalId != null && Db.Get<DiagnosticProposal>("diagnostic-proposal", plan.ProposalId) is { } proposal && proposal.JobId == job.Id)
            Db.Put("diagnostic-proposal", proposal.Id, proposal with { State = "CANCELLED", RollbackState = "NOT_REQUIRED" });
    }

    public void CompleteJob(Job job, JobResult result, string state)
    {
        if (job.Plan.Diagnostic is not { } plan) return;
        var diagnostic = ParseResult(result, plan.RunId);
        var run = Db.Get<DiagnosticRun>("diagnostic-run", plan.RunId);
        if (run == null)
        {
            Controller.Ensure(plan.ProposalId != null, 404, "Run do resultado não encontrado.");
            CompleteProposal(plan.ProposalId, job, result, diagnostic, state);
            return;
        }
        Controller.Ensure(run.SessionId == plan.SessionId && run.DeviceId == job.Plan.DeviceId, 403, "Resultado fora do escopo.");
        if (plan.ProposalId != null) CompleteProposal(plan.ProposalId, job, result, diagnostic, state);
        if (run.CurrentJobId != job.Id) return;
        if (!result.Success || state == "CANCELLED")
        {
            Db.Put("diagnostic-run", run.Id, run with { State = state == "CANCELLED" ? "CANCELLED" : "FAILED", CurrentJobId = null, CompletedAtUtc = DateTimeOffset.UtcNow, Error = DiagnosticRedaction.Text(result.Message) });
            return;
        }
        if (diagnostic != null)
        {
            diagnostic = diagnostic with
            {
                Warnings = (run.LatestResult?.Warnings ?? []).Concat(diagnostic.Warnings ?? []).Distinct(StringComparer.Ordinal).ToArray(),
                Limitations = (run.LatestResult?.Limitations ?? []).Concat(diagnostic.Limitations ?? []).Distinct(StringComparer.Ordinal).ToArray()
            };
            run = run with
            {
                LatestResult = diagnostic,
                Inventory = diagnostic.Inventory is { } inventory ? DiagnosticRedaction.SanitizeJson(inventory) : run.Inventory,
                Power = diagnostic.Power ?? run.Power,
                SensorCapabilities = diagnostic.SensorCapabilities ?? run.SensorCapabilities,
                Processes = diagnostic.Processes ?? run.Processes,
                Events = diagnostic.Events?.Select(DiagnosticRedaction.Event).ToArray() ?? run.Events
            };
        }
        run = run with { State = "RUNNING", CurrentJobId = null, PendingKinds = run.PendingKinds.Skip(1).ToArray(), CompletedKinds = [.. run.CompletedKinds, job.Plan.Kind] };
        Db.Put("diagnostic-run", run.Id, run); _ = QueueNext(run);
    }

    private static DiagnosticResult? ParseResult(JobResult result, string runId)
    {
        if (result.Details.Length == 0) return null;
        Controller.Ensure(result.Details.Length <= 2 * 1024 * 1024, 400, "Resultado de diagnóstico excede 2 MiB.");
        DiagnosticResult? diagnostic = null;
        try { diagnostic = Wire.Read<DiagnosticResult>(result.Details); }
        catch (JsonException e)
        {
            if (result.Success) throw new ApiException(400, "Resultado de diagnóstico inválido: " + e.Message);
            return new(1, runId, "FAILED", Warnings: [DiagnosticRedaction.Text(result.Message)], Limitations: ["O agente encerrou sem payload estruturado; nenhuma conclusão ou rollback foi presumido."]);
        }
        Controller.Ensure(diagnostic.SchemaVersion == 1 && diagnostic.RunId == runId && diagnostic.Outcome is "COMPLETED" or "PARTIAL" or "UNSUPPORTED" or "PERMISSION_DENIED" or "FAILED", 400, "Resultado de diagnóstico incompatível.");
        return diagnostic;
    }

    private DiagnosticRun CompleteRun(DiagnosticRun run)
    {
        var samples = Db.DiagnosticSamples(run.Id, limit: 200000);
        var proposals = Db.All<DiagnosticProposal>("diagnostic-proposal").Where(p => p.DeviceId == run.DeviceId && p.SessionId == run.SessionId).ToArray();
        var findings = DiagnosticAnalysis.Find(run, samples, proposals);
        var partial = run.LatestResult?.Outcome is "PARTIAL" or "UNSUPPORTED" or "PERMISSION_DENIED" || run.LatestResult?.Limitations?.Length > 0;
        run = run with { State = partial ? "PARTIAL" : "COMPLETED", CompletedAtUtc = DateTimeOffset.UtcNow, Findings = findings };
        Db.Put("diagnostic-run", run.Id, run); Db.Log("system", "diagnostic.run.completed", $"{run.Id} state={run.State} samples={samples.Count}"); return run;
    }

    public DiagnosticRun Run(AiDiagnosticSession session, string id)
    {
        RequireScope(session, DiagnosticScopes.Jobs); var run = GetRun(id);
        Controller.Ensure(run.SessionId == session.Id, 403, "Run pertence a outra sessão."); return run;
    }

    public object Metrics(AiDiagnosticSession session, string runId, MetricsQuery query)
    {
        RequireScope(session, DiagnosticScopes.Metrics); var run = Run(session, runId);
        Controller.Ensure(query.MaxPoints is >= 1 and <= 20000 && (query.MetricIds?.Length ?? 0) <= 64, 400, "Consulta de métricas excede limites.");
        Controller.Ensure(query.Aggregation == null || query.Aggregation is "AVERAGE" or "MEDIAN" or "P95" or "MINIMUM" or "MAXIMUM", 400, "Agregação desconhecida.");
        Controller.Ensure(query.IntervalMilliseconds == null || query.IntervalMilliseconds is >= 250 and <= 60000, 400, "Intervalo de consulta inválido.");
        var samples = Db.DiagnosticSamples(runId, query.MetricIds, query.MaxPoints);
        if (query.IntervalMilliseconds is int interval)
            samples = samples.GroupBy(s => (s.MetricId, Bucket: s.ElapsedMs / interval)).SelectMany(g => g.OrderBy(s => s.ElapsedMs).Take(1).Concat(g.OrderBy(s => s.ElapsedMs).TakeLast(1)).Distinct()).OrderBy(s => s.Sequence).Take(query.MaxPoints).ToList();
        var aggregates = (query.MetricIds?.Length > 0 ? query.MetricIds : samples.Select(s => s.MetricId).Distinct().ToArray()).Select(m => DiagnosticAnalysis.Aggregate(m, samples, run.DurationSeconds, run.IntervalMilliseconds)).ToArray();
        return new { runId, samples, aggregates, aggregation = query.Aggregation, intervalMilliseconds = query.IntervalMilliseconds, coverage = new { returned = samples.Count, total = Db.DiagnosticSampleCount(runId), truncated = samples.Count < Db.DiagnosticSampleCount(runId) } };
    }

    public DiagnosticFinding[] Findings(AiDiagnosticSession session, string runId)
    {
        RequireScope(session, DiagnosticScopes.Findings); return Run(session, runId).Findings ?? [];
    }

    public DiagnosticProposal Propose(AiDiagnosticSession session, ProposeActionRequest request)
    {
        RequireScope(session, DiagnosticScopes.Propose); return CreateProposal(session.Id, request, "AI");
    }

    public DiagnosticProposal ProposeFromPanel(ProposeActionRequest request, string operatorName)
    {
        Controller.Ensure(operatorName.Trim().Length >= 2, 400, "Operador obrigatório.");
        return CreateProposal("", request, "PANEL_NATIVE");
    }

    private DiagnosticProposal CreateProposal(string sessionId, ProposeActionRequest request, string origin)
    {
        if (sessionId.Length > 0) DeviceInScope(Session(sessionId), request.DeviceId);
        var device = controller.Device(request.DeviceId);
        Controller.Ensure(Actions.Contains(request.ActionId), 400, "Ação não permitida.");
        Controller.Ensure(device.Inventory?.Capabilities.Contains(DiagnosticProfile.Apply) == true, 409, "Agente não oferece mudança reversível de energia.");
        ValidateAction(request.ActionId, request.Parameters);
        Controller.Ensure(request.EvidenceIds.Length <= 32 && request.EvidenceIds.All(e => e.Length <= 128), 400, "Evidências inválidas.");
        if (request.RunId != null)
        {
            var run = GetRun(request.RunId); Controller.Ensure(run.DeviceId == request.DeviceId && run.SessionId == sessionId, 403, "Run fora do escopo.");
            if (request.EvidenceIds.Length > 0)
            {
                var known = Db.DiagnosticSamples(run.Id, limit: 200000).Select(s => s.EvidenceId).Concat((run.Events ?? []).Select(e => e.EvidenceId)).Concat((run.Findings ?? []).Select(f => f.FindingId)).ToHashSet();
                Controller.Ensure(request.EvidenceIds.All(known.Contains), 400, "Evidência não pertence ao run informado.");
            }
        }
        else Controller.Ensure(request.EvidenceIds.Length == 0, 400, "Evidências exigem runId.");
        var power = LatestPower(request.DeviceId, sessionId)?.Power ?? throw new ApiException(409, "Leia energia nesta sessão antes de propor mudança.");
        if (request.ActionId.StartsWith("cpu_boost", StringComparison.Ordinal)) Controller.Ensure(power.BoostSupported, 409, "Boost não está disponível no plano atual.");
        var id = Guid.NewGuid().ToString(); var expires = DateTimeOffset.UtcNow.AddMinutes(15);
        var canonical = new { request.DeviceId, request.ActionId, request.Parameters, request.RunId, evidence = request.EvidenceIds, reason = DiagnosticRedaction.Text(request.Reason, 1000), expires };
        var hash = Wire.Hash(Wire.Serialize(canonical));
        var proposal = new DiagnosticProposal(id, sessionId, device.Id, request.RunId, request.ActionId, request.Parameters, DiagnosticRedaction.Text(request.Reason, 1000), request.EvidenceIds,
            "AWAITING_APPROVAL", DateTimeOffset.UtcNow, expires, hash, Before: power, After: request.Parameters, RollbackState: "NOT_STARTED", Origin: origin,
            Challenge: $"APLICAR {request.ActionId} {device.Hostname} {id[..8]}");
        Db.Put("diagnostic-proposal", id, proposal); Db.Log(origin == "AI" ? $"ai-session:{sessionId}" : "local-admin", "diagnostic.proposal.created", $"{id} action={request.ActionId} device={device.Id} hash={hash}");
        return proposal;
    }

    private static void ValidateAction(string action, DiagnosticActionParameters p)
    {
        Controller.Ensure(p.TestDurationSeconds == null || p.TestDurationSeconds is >= 10 and <= 1800, 400, "Duração do teste deve ficar entre 10 e 1800 segundos.");
        if (action.StartsWith("cpu_boost", StringComparison.Ordinal))
            Controller.Ensure(p.Value == null && (p.Ac != null || p.Dc != null || action == "cpu_boost_restore"), 400, "Boost exige AC e/ou DC explícito.");
        if (action is "cpu_min_state_set" or "cpu_max_state_set")
        {
            Controller.Ensure(p.Value is >= 0 and <= 100 && (p.Ac != null || p.Dc != null), 400, "Estado de CPU exige valor 0–100 e AC/DC explícito.");
            Controller.Ensure(action != "cpu_min_state_set" || p.Value <= 100, 400, "Mínimo inválido.");
        }
    }

    public DiagnosticProposal Proposal(AiDiagnosticSession session, string id)
    {
        RequireScope(session, DiagnosticScopes.Jobs); var proposal = GetProposal(id);
        Controller.Ensure(proposal.SessionId == session.Id, 403, "Proposta pertence a outra sessão."); return proposal;
    }

    public DiagnosticProposal ApproveProposal(string id, ApproveProposalRequest request)
    {
        var proposal = GetProposal(id); Controller.Ensure(proposal.State == "AWAITING_APPROVAL" && proposal.ExpiresAtUtc > DateTimeOffset.UtcNow, 409, "Proposta expirada ou já processada.");
        Controller.Ensure(Controller.SafeEquals(proposal.PayloadHash, request.PayloadHash), 409, "Payload mudou; aprovação anterior é inválida.");
        Controller.Ensure(Controller.SafeEquals(proposal.Challenge, request.Challenge), 400, "Confirmação contextual incorreta.");
        if (proposal.SessionId.Length > 0) Session(proposal.SessionId);
        var current = LatestPower(proposal.DeviceId, proposal.SessionId)?.Power;
        Controller.Ensure(current != null && Wire.Serialize(current) == Wire.Serialize(proposal.Before), 409, "Estado de energia mudou; faça nova leitura e nova proposta.");
        Controller.Ensure(!Db.All<Job>("job").Any(j => j.Plan.DeviceId == proposal.DeviceId && ActiveJobs.Contains(j.State)), 409, "Dispositivo já possui tarefa ativa.");
        var jobId = Guid.NewGuid().ToString(); var runId = proposal.RunId ?? Guid.NewGuid().ToString();
        var plan = new DiagnosticPlan(1, runId, proposal.SessionId, "power_efficiency", proposal.Parameters.TestDurationSeconds ?? 120, 2000,
            ["cpu.package.temperature", "cpu.package.power", "cpu.frequency.effective", "cpu.usage.total"], [], 1, proposal.ActionId, proposal.Id, proposal.Parameters);
        var jobPlan = new JobPlan(jobId, proposal.ActionId == "cpu_boost_restore" ? DiagnosticProfile.Rollback : DiagnosticProfile.Apply, proposal.DeviceId, "", "", 0, 512, "", proposal.Challenge,
            DateTimeOffset.UtcNow.AddSeconds(3L * (proposal.Parameters.TestDurationSeconds ?? 120) + 600), true, Diagnostic: plan);
        Db.Put("job", jobId, new Job(jobId, jobPlan, "QUEUED", DateTimeOffset.UtcNow, DateTimeOffset.UtcNow));
        proposal = proposal with { State = "QUEUED", JobId = jobId, ApprovedBy = DiagnosticRedaction.Text(request.Operator, 128), ApprovedAtUtc = DateTimeOffset.UtcNow };
        Db.Put("diagnostic-proposal", id, proposal); Db.Log("local-admin", "diagnostic.proposal.approved", $"{id} hash={proposal.PayloadHash} job={jobId} operator={proposal.ApprovedBy}"); return proposal;
    }

    public DiagnosticProposal RejectProposal(string id, RejectProposalRequest request)
    {
        var proposal = GetProposal(id); Controller.Ensure(proposal.State == "AWAITING_APPROVAL", 409, "Somente proposta pendente pode ser rejeitada.");
        Controller.Ensure(request.Reason.Trim().Length is >= 3 and <= 500, 400, "Informe o motivo da rejeição.");
        proposal = proposal with { State = "REJECTED", Error = DiagnosticRedaction.Text(request.Reason), ApprovedBy = DiagnosticRedaction.Text(request.Operator, 128) };
        Db.Put("diagnostic-proposal", id, proposal); Db.Log("local-admin", "diagnostic.proposal.rejected", $"{id} {proposal.Error}"); return proposal;
    }

    private void CompleteProposal(string id, Job job, JobResult result, DiagnosticResult? diagnostic, string state)
    {
        var proposal = GetProposal(id); if (proposal.JobId != job.Id) return;
        var action = diagnostic?.Action;
        var rollback = action?.RollbackState ?? (result.Success ? "ROLLBACK_REQUIRED" : "ROLLBACK_REQUIRED");
        var restored = rollback is "ROLLED_BACK" or "NOT_REQUIRED";
        var newState = state == "CANCELLED" && restored ? "CANCELLED" : result.Success && restored && action?.ReadbackVerified == true ? "COMPLETED" : rollback == "ROLLBACK_FAILED" ? "ROLLBACK_FAILED" : restored ? "FAILED" : "ROLLBACK_REQUIRED";
        proposal = proposal with { State = newState, RollbackState = rollback, Error = newState == "COMPLETED" ? null : DiagnosticRedaction.Text(result.Message), ActionResult = action };
        Db.Put("diagnostic-proposal", id, proposal); Db.Log(job.Plan.DeviceId, "diagnostic.proposal.finished", $"{id} state={newState} rollback={rollback}");
    }

    public object AcceptRecovery(string deviceId, string jobId, DiagnosticRecoveryReceipt receipt)
    {
        var job = controller.GetJob(jobId);
        Controller.Ensure(job.Plan.DeviceId == deviceId && job.Plan.Kind is DiagnosticProfile.Apply or DiagnosticProfile.Rollback && job.State is "INTERRUPTED" or "CANCELLING" or "CANCELLED" or "FAILED", 403, "Recuperação não pertence a uma ação interrompida deste agente.");
        Controller.Ensure(receipt.JobId == jobId && receipt.RollbackState is "ROLLED_BACK" or "ROLLBACK_REQUIRED" or "ROLLBACK_FAILED", 400, "Recibo de recuperação inválido.");
        var proposal = GetProposal(job.Plan.Diagnostic?.ProposalId ?? "");
        var restored = receipt.RollbackState == "ROLLED_BACK";
        var state = restored ? "COMPLETED" : receipt.RollbackState;
        Db.Put("diagnostic-proposal", proposal.Id, proposal with { State = state, RollbackState = receipt.RollbackState, Error = restored ? null : DiagnosticRedaction.Text(receipt.Message) });
        Db.Log(deviceId, "diagnostic.recovery.receipt", $"{jobId} proposal={proposal.Id} rollback={receipt.RollbackState}; nenhuma alteração reaplicada");
        return new { ok = true, proposalId = proposal.Id, state, rollbackState = receipt.RollbackState };
    }

    public DiagnosticBatchReceipt AcceptBatch(string deviceId, string jobId, DiagnosticBatch batch)
    {
        var job = controller.AgentJob(deviceId, jobId, DiagnosticProfile.Sample, DiagnosticProfile.Apply, DiagnosticProfile.Gpu);
        var plan = job.Plan.Diagnostic ?? throw new ApiException(400, "Job sem diagnóstico.");
        Controller.Ensure(batch.SchemaVersion == 1 && Guid.TryParse(batch.BatchId, out _) && batch.JobId == jobId && batch.RunId == plan.RunId && batch.DeviceId == deviceId, 400, "Lote não corresponde ao job/dispositivo.");
        Controller.Ensure(batch.Samples.Length is >= 1 and <= 256, 400, "Lote de amostras vazio ou excessivo.");
        int batchBytes;
        try { batchBytes = Wire.Serialize(batch).Length; } catch (ArgumentException e) { throw new ApiException(400, "Lote contém número ou valor inválido: " + e.Message); }
        Controller.Ensure(batchBytes <= 1024 * 1024, 400, "Lote de amostras excede 1 MiB.");
        var run = GetRun(plan.RunId); Controller.Ensure(run.DeviceId == deviceId && run.SessionId == plan.SessionId, 403, "Run fora do escopo.");
        Controller.Ensure(Db.DiagnosticBytes() < 2L * 1024 * 1024 * 1024, 429, "Quota global de diagnóstico atingida; exporte/exclua dados expirados.");
        Controller.Ensure(Wire.Serialize(Db.DiagnosticSamples(run.Id, limit: 200000)).Length < 100 * 1024 * 1024, 429, "Limite de 100 MiB por run atingido.");
        var seen = new HashSet<long>(); long previousElapsed = -1;
        var normalized = new List<DiagnosticSample>();
        foreach (var sample in batch.Samples)
        {
            Controller.Ensure(sample.SchemaVersion == 1 && sample.RunId == run.Id && sample.DeviceId == deviceId && sample.Sequence >= 0 && seen.Add(sample.Sequence), 400, "Amostra ou sequência inválida.");
            Controller.Ensure(sample.ElapsedMs >= previousElapsed && sample.ElapsedMs <= run.DurationSeconds * 1000L + 60000, 400, "Tempo monotônico inválido."); previousElapsed = sample.ElapsedMs;
            Controller.Ensure(sample.CapturedAtUtc > DateTimeOffset.UtcNow.AddHours(-24) && sample.CapturedAtUtc < DateTimeOffset.UtcNow.AddMinutes(5), 400, "Timestamp de amostra fora da janela razoável.");
            Controller.Ensure(run.MetricIds.Contains(sample.MetricId) || run.MetricIds.Length == 0 || sample.MetricId.StartsWith("gpu.", StringComparison.Ordinal) || sample.MetricId.StartsWith("fan.", StringComparison.Ordinal), 400, "Métrica não autorizada pelo perfil.");
            Controller.Ensure(sample.Quality is "MEASURED" or "ESTIMATED" or "UNSUPPORTED" or "PERMISSION_DENIED" or "ERROR" or "STALE", 400, "Qualidade inválida.");
            Controller.Ensure(sample.Value == null || double.IsFinite(sample.Value.Value), 400, "NaN/Infinity não são aceitos.");
            if (sample.Quality is not ("MEASURED" or "ESTIMATED")) Controller.Ensure(sample.Value == null, 400, "Amostra indisponível deve usar value=null.");
            Controller.Ensure(sample.MetricId.Length <= 128 && sample.Unit.Length <= 24 && sample.Source.Length <= 128 && sample.SensorId.Length <= 256 && sample.Flags.Length <= 16, 400, "Metadados de amostra excessivos.");
            var evidence = "ev_" + Wire.Hash($"{run.Id}|{sample.Sequence}|{sample.MetricId}|{sample.CapturedAtUtc:O}")[..24];
            normalized.Add(sample with { EvidenceId = evidence, OriginalLabel = DiagnosticRedaction.Text(sample.OriginalLabel, 256), Flags = sample.Flags.Select(f => DiagnosticRedaction.Text(f, 64)).ToArray() });
        }
        var normalizedBatch = batch with { Samples = normalized.ToArray() };
        try
        {
            var added = Db.AddDiagnosticBatch(normalizedBatch);
            return new(batch.BatchId, added ? batch.Samples.Length : 0, Db.DiagnosticSampleCount(run.Id), !added);
        }
        catch (Microsoft.Data.Sqlite.SqliteException e) when (e.SqliteErrorCode == 19) { throw new ApiException(409, "Sequência de amostra já recebida ou lote divergente."); }
    }

    public DiagnosticRun[] Runs() => Db.All<DiagnosticRun>("diagnostic-run").OrderByDescending(r => r.CreatedAtUtc).ToArray();
    public DiagnosticProposal[] Proposals() => Db.All<DiagnosticProposal>("diagnostic-proposal").OrderByDescending(p => p.CreatedAtUtc).ToArray();
    public DiagnosticRun GetRun(string id) => Db.Get<DiagnosticRun>("diagnostic-run", id) ?? throw new ApiException(404, "Execução não encontrada.");
    public DiagnosticProposal GetProposal(string id) => Db.Get<DiagnosticProposal>("diagnostic-proposal", id) ?? throw new ApiException(404, "Proposta não encontrada.");

    public object DeleteRun(string id)
    {
        var run = GetRun(id); Controller.Ensure(!ActiveRuns.Contains(run.State), 409, "Não exclua um diagnóstico ativo; cancele primeiro.");
        Db.DeleteDiagnosticSamplesBefore(id, DateTimeOffset.UtcNow.AddYears(100));
        Db.Delete("diagnostic-run", id); Db.Log("local-admin", "diagnostic.run.deleted", id);
        return new { ok = true, id };
    }

    public object Report(AiDiagnosticSession session, string runId)
    {
        RequireScope(session, DiagnosticScopes.Reports); return DiagnosticReportBuilder.Structured(Run(session, runId), this);
    }
    public object PanelReport(string runId) => DiagnosticReportBuilder.Structured(GetRun(runId), this);
    internal IReadOnlyList<DiagnosticSample> ReportSamples(string runId) => Db.DiagnosticSamples(runId, limit: 200000);
    internal MetricAggregate[] Aggregates(DiagnosticRun run) => run.MetricIds.Select(m => DiagnosticAnalysis.Aggregate(m, Db.DiagnosticSamples(run.Id, limit: 200000), run.DurationSeconds, run.IntervalMilliseconds)).ToArray();

    public void Cleanup()
    {
        var active = Db.All<DiagnosticRun>("diagnostic-run").Where(r => ActiveRuns.Contains(r.State)).Select(r => r.Id).ToHashSet();
        var cutoff = DateTimeOffset.UtcNow.AddDays(-7);
        foreach (var run in Db.All<DiagnosticRun>("diagnostic-run").Where(r => !active.Contains(r.Id)))
        {
            Db.DeleteDiagnosticSamplesBefore(run.Id, cutoff);
            if (run.CompletedAtUtc < DateTimeOffset.UtcNow.AddDays(-90)) Db.Delete("diagnostic-run", run.Id);
        }
        foreach (var session in Db.All<AiDiagnosticSession>("ai-session").Where(s => s.ExpiresAtUtc < DateTimeOffset.UtcNow.AddDays(-180)))
        {
            Db.Delete("ai-session", session.Id);
        }
        Db.Log("system", "diagnostic.retention", $"cutoff={cutoff:O}");
    }

    private DiagnosticRun? LatestPower(string deviceId, string sessionId) => Db.All<DiagnosticRun>("diagnostic-run")
        .Where(r => r.DeviceId == deviceId && r.SessionId == sessionId && r.Power != null && r.CompletedAtUtc > DateTimeOffset.UtcNow.AddMinutes(-15)).OrderByDescending(r => r.CompletedAtUtc).FirstOrDefault();
    private AiDiagnosticSession Session(string id)
    {
        var session = Db.Get<AiDiagnosticSession>("ai-session", id) ?? throw new ApiException(404, "Sessão AI não encontrada.");
        Controller.Ensure(session.RevokedAtUtc == null && session.ExpiresAtUtc > DateTimeOffset.UtcNow, 401, "Sessão expirada ou revogada."); return session;
    }
    private void DeviceInScope(AiDiagnosticSession session, string deviceId) => Controller.Ensure(session.DeviceIds.Contains(deviceId), 403, "Dispositivo fora do escopo da sessão.");
    private static AiDiagnosticSession Public(AiDiagnosticSession session) => session with { CredentialHash = "" };
}
