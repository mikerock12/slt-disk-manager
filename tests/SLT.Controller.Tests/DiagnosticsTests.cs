using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using Slt.Controller;

public static class DiagnosticsTests
{
    public static void Run(Action<bool, string> check)
    {
        var root = Path.Combine(Path.GetTempPath(), "slt-controller-tests-" + Guid.NewGuid());
        Directory.CreateDirectory(root);
        try
        {
            var certs = new Certificates(root, IPAddress.Loopback);
            using var db = new Store(root);
            var controller = new Controller(db, certs, Path.Combine(root, "repo"));
            var deviceA = AddDevice(controller, "windows-a");
            var deviceB = AddDevice(controller, "windows-b");
            var created = controller.Diagnostics.CreateSession(new(deviceA, "Técnico", "Diagnóstico térmico autorizado", true, 60));
            var session = created.Session;
            check(session.Status == "NOT_CONNECTED" && session.DeviceIds.SequenceEqual([deviceA]) && session.CredentialHash == "", "AI session defaults to one device and hides credential hash");
            check(!created.Credential.Contains(session.Id, StringComparison.Ordinal) && created.Credential.StartsWith("sltai_"), "AI credential is opaque and independent of session ID");
            check(db.Audit().All(a => !a.Details.Contains(created.Credential, StringComparison.Ordinal)), "AI credential never reaches audit log");
            var authenticated = controller.Diagnostics.Authenticate("Bearer " + created.Credential);
            check(authenticated.Status == "ACTIVE", "valid AI credential authenticates and marks real connection");
            Reject(() => controller.Diagnostics.Authenticate("Bearer sltai_" + new string('0', 64)), check, "wrong AI credential rejected");
            Reject(() => controller.Diagnostics.Authenticate("Bearer admin-token"), check, "admin credential rejected by AI authentication");

            var other = controller.Diagnostics.CreateSession(new(deviceB, "Técnico", "Outro atendimento autorizado", true, 60));
            Reject(() => controller.Diagnostics.Inventory(other.Session, deviceA), check, "session B cannot read device A inventory");
            Reject(() => controller.Diagnostics.Power(other.Session, deviceA), check, "session B cannot read device A power");

            var run = controller.Diagnostics.StartRun(authenticated, new(deviceA, "thermal_idle", 2, 250, null, ["System"], 24));
            check(run.State == "QUEUED" && run.CurrentJobId != null && run.PendingKinds.Length > 0, "thermal profile queues signed typed work");
            Reject(() => controller.Diagnostics.StartRun(authenticated, new(deviceA, "thermal_idle", 2, 250)), check, "one active diagnostic profile per device");
            var parallel = controller.Diagnostics.StartRun(other.Session, new(deviceB, "power_efficiency", 1, 250));
            check(parallel.DeviceId == deviceB, "different devices can run diagnostics concurrently");

            var first = controller.Next(deviceA)!;
            var plan = ReadPlan(first);
            check(plan.Kind == DiagnosticProfile.Inventory && plan.Diagnostic?.RunId == run.Id && plan.Diagnostic.SessionId == session.Id, "signed assignment contains bound diagnostic plan");
            var otherAssignment = controller.Next(deviceB)!;
            check(ReadPlan(otherAssignment).DeviceId == deviceB && ReadPlan(otherAssignment).Id != ReadPlan(first).Id, "polling isolates assignments by authenticated device");
            CompleteCurrent(controller, deviceA, run.Id, DiagnosticProfile.Inventory, inventory: JsonSerializer.SerializeToElement(new { cpu = "Fixture CPU", serialNumber = "do-not-publish", commandLine = "ignored" }), skipDispatch: true);
            run = controller.Diagnostics.GetRun(run.Id);
            check(run.Inventory?.GetProperty("serialNumber").GetString() == "<redigido>", "extended inventory is redacted before persistence");

            CompleteUntilSample(controller, deviceA, run.Id);
            run = controller.Diagnostics.GetRun(run.Id);
            check(run.Power?.BoostSupported == true && run.State == "QUEUED", "power readback is persisted before sampling");
            var sampleJob = controller.Next(deviceA)!;
            var samplePlan = ReadPlan(sampleJob);
            check(samplePlan.Kind == DiagnosticProfile.Sample, "sample job dispatched only after prerequisite reads");
            var sample = Sample(run.Id, deviceA, 1, 72.5, "cpu.package.temperature", "C");
            var batch = new DiagnosticBatch(1, Guid.NewGuid().ToString(), samplePlan.Id, run.Id, deviceA, [sample]);
            check(controller.Diagnostics.AcceptBatch(deviceA, samplePlan.Id, batch).Accepted == 1, "valid real-shaped sample accepted");
            var duplicate = controller.Diagnostics.AcceptBatch(deviceA, samplePlan.Id, batch);
            check(duplicate.Duplicate && duplicate.Accepted == 0, "identical metric batch is idempotent");
            Reject(() => controller.Diagnostics.AcceptBatch(deviceA, samplePlan.Id, batch with { Samples = [sample with { Value = 99 }] }), check, "reused batch ID with different payload rejected");
            Reject(() => controller.Diagnostics.AcceptBatch(deviceA, samplePlan.Id, batch with { BatchId = Guid.NewGuid().ToString(), Samples = [sample with { Value = double.NaN }] }), check, "NaN sample rejected");
            Reject(() => controller.Diagnostics.AcceptBatch(deviceA, samplePlan.Id, batch with { BatchId = Guid.NewGuid().ToString(), Samples = [sample with { CapturedAtUtc = DateTimeOffset.UtcNow.AddDays(-2) }] }), check, "stale timestamp rejected");
            var outOfOrder = new DiagnosticBatch(1, Guid.NewGuid().ToString(), samplePlan.Id, run.Id, deviceA, [Sample(run.Id, deviceA, 0, 70, "cpu.package.temperature", "C")]);
            check(controller.Diagnostics.AcceptBatch(deviceA, samplePlan.Id, outOfOrder).Accepted == 1, "out-of-order metric batch accepted with unique sequence");
            Reject(() => controller.Diagnostics.AcceptBatch(deviceA, samplePlan.Id, outOfOrder with { BatchId = Guid.NewGuid().ToString() }), check, "duplicate sequence in a new batch rejected");
            Reject(() => controller.Diagnostics.AcceptBatch(deviceB, samplePlan.Id, batch with { BatchId = Guid.NewGuid().ToString() }), check, "agent identity binds metric upload");
            CompleteCurrent(controller, deviceA, run.Id, DiagnosticProfile.Sample, outcome: "COMPLETED", sensors: [new("cpu", "cpu.package.temperature", "CPU package", "C", "fixture", true)], skipDispatch: true);
            CompleteRemaining(controller, deviceA, run.Id);
            run = controller.Diagnostics.GetRun(run.Id);
            check(run.State == "COMPLETED" && run.Findings!.Any(f => f.FindingId == "FAN_TELEMETRY_UNAVAILABLE"), "completed thermal run produces explainable finding and explicit absent fan telemetry");
            Reject(() => controller.Diagnostics.Run(other.Session, run.Id), check, "session B cannot read run A");
            Reject(() => controller.Diagnostics.GetJob(other.Session, samplePlan.Id), check, "session B cannot read job A");
            Reject(() => controller.Diagnostics.Metrics(other.Session, run.Id, new()), check, "session B cannot read metrics A");
            Reject(() => controller.Diagnostics.Report(other.Session, run.Id), check, "session B cannot read report A");

            var proposal = controller.Diagnostics.Propose(authenticated, new(deviceA, "cpu_boost_disable", new(Ac: true, Dc: true, TestDurationSeconds: 10), "Comparar temperatura sem boost", [], run.Id));
            check(proposal.State == "AWAITING_APPROVAL" && proposal.PayloadHash.Length == 64 && proposal.Challenge.Contains(deviceA == "" ? "" : "windows-a"), "AI can only propose a contextual power action");
            Reject(() => controller.Diagnostics.ApproveProposal(proposal.Id, new("wrong", proposal.PayloadHash)), check, "proposal requires exact typed challenge");
            Reject(() => controller.Diagnostics.ApproveProposal(proposal.Id, new(proposal.Challenge, new string('0', 64))), check, "proposal approval binds canonical payload hash");
            Reject(() => controller.Diagnostics.Proposal(other.Session, proposal.Id), check, "session B cannot read proposal A");
            var approved = controller.Diagnostics.ApproveProposal(proposal.Id, new(proposal.Challenge, proposal.PayloadHash, "Técnico"));
            check(approved.State == "QUEUED" && approved.JobId != null, "human approval queues the exact signed action");
            var actionJob = controller.Next(deviceA)!;
            var actionResult = new DiagnosticActionResult("cpu_boost_disable", "COMPLETED", "original-guid", "temporary-guid", true, "ROLLED_BACK", []);
            var actionDetails = Wire.Serialize(new DiagnosticResult(1, run.Id, "COMPLETED", Action: actionResult));
            controller.Result(deviceA, actionPlanId(actionJob), new(true, "Teste e restauração confirmados", actionDetails));
            proposal = controller.Diagnostics.GetProposal(proposal.Id);
            check(proposal.State == "COMPLETED" && proposal.RollbackState == "ROLLED_BACK", "proposal completes only after readback and rollback receipt");
            Reject(() => controller.Diagnostics.ApproveProposal(proposal.Id, new(proposal.Challenge, proposal.PayloadHash)), check, "approval cannot be replayed");

            var standalone = controller.Diagnostics.Propose(authenticated, new(deviceA, "cpu_boost_disable", new(Ac: true, TestDurationSeconds: 10), "Ação sem run de origem", [], null));
            standalone = controller.Diagnostics.ApproveProposal(standalone.Id, new(standalone.Challenge, standalone.PayloadHash));
            var standaloneAssignment = controller.Next(deviceA)!;
            var standalonePlan = ReadPlan(standaloneAssignment);
            check(db.Get<DiagnosticRun>("diagnostic-run", standalonePlan.Diagnostic!.RunId) == null, "standalone action uses an internal run identifier without inventing a diagnostic run");
            var standaloneResult = new DiagnosticResult(1, standalonePlan.Diagnostic.RunId, "COMPLETED", Action: actionResult);
            controller.Result(deviceA, standalonePlan.Id, new(true, "Ação e rollback concluídos", Wire.Serialize(standaloneResult)));
            check(controller.Diagnostics.GetProposal(standalone.Id).State == "COMPLETED", "proposal without source run reconciles action and rollback");
            var foreignSession = controller.Diagnostics.CreateSession(new(deviceA, "Outro operador", "Mesmo dispositivo, outra sessão", true, 10));
            var foreignProposal = standalone with { Id = Guid.NewGuid().ToString(), SessionId = foreignSession.Session.Id, Reason = "foreign-session-action" };
            db.Put("diagnostic-proposal", foreignProposal.Id, foreignProposal);
            var isolatedReport = Wire.Serialize(controller.Diagnostics.PanelReport(run.Id));
            check(isolatedReport.Contains(proposal.Id) && !isolatedReport.Contains(standalone.Id) && !isolatedReport.Contains(foreignProposal.Id) && !isolatedReport.Contains("foreign-session-action"), "report excludes standalone and foreign-session actions on the same device");

            var recoveryProposal = controller.Diagnostics.Propose(authenticated, new(deviceA, "cpu_boost_disable", new(Ac: true, TestDurationSeconds: 10), "Recuperação sintética", [], run.Id));
            recoveryProposal = controller.Diagnostics.ApproveProposal(recoveryProposal.Id, new(recoveryProposal.Challenge, recoveryProposal.PayloadHash));
            var recoveryJob = ReadPlan(controller.Next(deviceA)!).Id;
            var restarted = new Controller(db, certs, controller.Repository);
            check(restarted.Diagnostics.GetProposal(recoveryProposal.Id).State == "INTERRUPTED", "Controller restart marks action interrupted without replay");
            restarted.Diagnostics.AcceptRecovery(deviceA, recoveryJob, new(recoveryJob, "ROLLED_BACK", "Journal local restaurado sem reaplicar"));
            check(restarted.Diagnostics.GetProposal(recoveryProposal.Id).State == "COMPLETED", "local journal recovery receipt reconciles rollback without reapplying action");
            Reject(() => restarted.Diagnostics.AcceptRecovery(deviceB, recoveryJob, new(recoveryJob, "ROLLED_BACK", "wrong agent")), check, "recovery receipt is bound to original agent");
            controller = restarted;

            var readOnly = controller.Diagnostics.CreateSession(new(deviceA, "Técnico", "Somente inventário autorizado", true, 10, [DiagnosticScopes.Inventory]));
            Reject(() => controller.Diagnostics.Propose(readOnly.Session, new(deviceA, "cpu_boost_disable", new(Ac: true), "Não autorizado", [], run.Id)), check, "read-only scope cannot propose changes");
            var runOnly = controller.Diagnostics.CreateSession(new(deviceA, "Técnico", "Somente iniciar diagnóstico", true, 10, [DiagnosticScopes.Run]));
            Reject(() => controller.Diagnostics.StartRun(runOnly.Session, new(deviceA, "general_health", 1, 250)), check, "profile cannot gather inventory power processes or events without their data scopes");
            var processWithoutSensors = controller.Diagnostics.CreateSession(new(deviceA, "Técnico", "Processos sem sensores", true, 10, [DiagnosticScopes.Run, DiagnosticScopes.Processes]));
            Reject(() => controller.Diagnostics.StartProcesses(processWithoutSensors.Session, new(deviceA, 1)), check, "process workflow also requires diagnostics run and sensor sampling scopes");
            var expiring = controller.Diagnostics.CreateSession(new(deviceA, "Técnico", "Expiração autorizada", true, 10));
            db.Put("ai-session", expiring.Session.Id, db.Get<AiDiagnosticSession>("ai-session", expiring.Session.Id)! with { ExpiresAtUtc = DateTimeOffset.UtcNow.AddSeconds(-1) });
            Reject(() => controller.Diagnostics.Authenticate("Bearer " + expiring.Credential), check, "expired credential rejected immediately");
            var renewed = controller.Diagnostics.RenewSession(readOnly.Session.Id, 20);
            check(renewed.ExpiresAtUtc > DateTimeOffset.UtcNow.AddMinutes(19), "only administrative service renews session expiration");

            var html = DiagnosticReportBuilder.Html(run, controller.Diagnostics);
            check(!html.Contains("<script>", StringComparison.OrdinalIgnoreCase) && html.Contains("&lt;script&gt;", StringComparison.OrdinalIgnoreCase), "report HTML escapes untrusted event content");
            var csv = DiagnosticReportBuilder.Csv(run, controller.Diagnostics);
            check(csv.Contains("cpu.package.temperature", StringComparison.Ordinal) && csv.Contains("ev_", StringComparison.Ordinal), "CSV exports evidence-linked metrics");

            var cancelled = controller.Diagnostics.StartRun(authenticated, new(deviceA, "power_efficiency", 1, 250));
            var cancelledJob = controller.Diagnostics.CancelJob(authenticated, cancelled.CurrentJobId!);
            check(cancelledJob.State == "CANCELLED" && controller.Diagnostics.GetRun(cancelled.Id).State == "CANCELLED", "queued cancellation does not claim execution or rollback");
            var runningCancel = controller.Diagnostics.StartRun(authenticated, new(deviceA, "power_efficiency", 1, 250));
            var runningJob = ReadPlan(controller.Next(deviceA)!).Id;
            controller.Diagnostics.CancelJob(authenticated, runningJob);
            controller.Result(deviceA, runningJob, new(false, "Cancelamento local confirmado", "CANCELLED"));
            check(controller.Diagnostics.GetRun(runningCancel.Id).State == "CANCELLED", "textual agent cancellation reconciles run without JSON parsing failure");
            controller.Diagnostics.RevokeSession(session.Id);
            Reject(() => controller.Diagnostics.Authenticate("Bearer " + created.Credential), check, "revoked credential rejected immediately");
            Reject(() => controller.Diagnostics.RenewSession(session.Id, 60), check, "revoked session cannot be renewed");

            var legacyId = AddLegacyDevice(controller);
            var legacySession = controller.Diagnostics.CreateSession(new(legacyId, "Técnico", "Compatibilidade autorizada", true));
            Reject(() => controller.Diagnostics.StartRun(legacySession.Session, new(legacyId, "thermal_idle", 2, 250)), check, "legacy agent never receives unknown diagnostic jobs");
        }
        finally { TestCleanup.TryRemove(root, warning => Console.Error.WriteLine("WARN " + warning)); }
    }

    private static string actionPlanId(SignedAssignment assignment) => ReadPlan(assignment).Id;

    private static string AddDevice(Controller controller, string hostname)
    {
        var id = Guid.NewGuid().ToString();
        var capabilities = new[] { DiagnosticProfile.Inventory, DiagnosticProfile.Sample, DiagnosticProfile.Power, DiagnosticProfile.Processes, DiagnosticProfile.Events, DiagnosticProfile.Gpu, DiagnosticProfile.Apply, DiagnosticProfile.Rollback };
        var inventory = new Inventory(id, hostname, "Windows fixture", "WINDOWS", "0.1.0", capabilities, [], DateTimeOffset.UtcNow, ["SYNTHETIC_FIXTURE"]);
        controller.Db.Put("device", id, new Device(id, hostname, "WINDOWS", "TRUSTED", DateTimeOffset.UtcNow, inventory));
        return id;
    }

    private static string AddLegacyDevice(Controller controller)
    {
        var id = Guid.NewGuid().ToString();
        var inventory = new Inventory(id, "legacy", "Windows", "WINDOWS", "0.1.0", ["INVENTORY", "SMART"], [], DateTimeOffset.UtcNow, []);
        controller.Db.Put("device", id, new Device(id, "legacy", "WINDOWS", "TRUSTED", DateTimeOffset.UtcNow, inventory));
        return id;
    }

    private static JobPlan ReadPlan(SignedAssignment assignment) => Wire.Read<JobPlan>(System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(assignment.Payload)));

    private static DiagnosticSample Sample(string runId, string deviceId, long sequence, double value, string metric, string unit) => new(1, runId, deviceId, sequence, DateTimeOffset.UtcNow, sequence * 250, metric, value, unit, "fixture-provider", "fixture-sensor", "MEASURED", "AC", []);

    private static void CompleteUntilSample(Controller controller, string deviceId, string runId)
    {
        while (true)
        {
            var run = controller.Diagnostics.GetRun(runId);
            if (run.PendingKinds.FirstOrDefault() == DiagnosticProfile.Sample) return;
            var kind = run.PendingKinds.First();
            if (kind == DiagnosticProfile.Power)
                CompleteCurrent(controller, deviceId, runId, kind, power: new("original-guid", "Fixture plan", "AC", 2, 2, 5, 5, 100, 100, true, []));
            else CompleteCurrent(controller, deviceId, runId, kind);
        }
    }

    private static void CompleteRemaining(Controller controller, string deviceId, string runId)
    {
        for (var i = 0; i < 10 && controller.Diagnostics.GetRun(runId).State is "QUEUED" or "RUNNING"; i++)
        {
            var assignment = controller.Next(deviceId) ?? throw new Exception("Expected remaining diagnostic assignment");
            var kind = ReadPlan(assignment).Kind;
            CompleteCurrent(controller, deviceId, runId, kind, skipDispatch: true);
        }
    }

    private static void CompleteCurrent(Controller controller, string deviceId, string runId, string kind, string outcome = "COMPLETED", JsonElement? inventory = null, PowerState? power = null, SensorCapability[]? sensors = null, bool skipDispatch = false)
    {
        string jobId;
        if (skipDispatch) jobId = controller.Diagnostics.GetRun(runId).CurrentJobId!;
        else jobId = ReadPlan(controller.Next(deviceId)!).Id;
        var result = new DiagnosticResult(1, runId, outcome, inventory, power, sensors, Events: [new("event-1", "System", "1", DateTimeOffset.UtcNow, "Information", "Fixture", "<script>alert(1)</script>")]);
        controller.Result(deviceId, jobId, new(true, "Leitura concluída", Wire.Serialize(result)));
    }

    private static void Reject(Action action, Action<bool, string> check, string message)
    {
        try { action(); } catch (ApiException) { check(true, message); return; } throw new Exception("Expected rejection: " + message);
    }
}
