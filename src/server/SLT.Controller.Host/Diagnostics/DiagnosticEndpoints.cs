namespace Slt.Controller;

public static class DiagnosticEndpoints
{
    public static void Map(WebApplication app, Controller controller)
    {
        var d = controller.Diagnostics;
        T Locked<T>(Func<T> action) { lock (controller.Gate) return action(); }
        AiDiagnosticSession Ai(HttpContext ctx) => (AiDiagnosticSession)ctx.Items["aiSession"]!;
        IResult Report(DiagnosticRun run, string format, Func<object> structured)
        {
            return format.ToLowerInvariant() switch
            {
                "json" => Results.Json(structured()),
                "csv" => Results.Text(DiagnosticReportBuilder.Csv(run, d), "text/csv; charset=utf-8"),
                "html" => Results.Text(DiagnosticReportBuilder.Html(run, d), "text/html; charset=utf-8"),
                _ => throw new ApiException(400, "Formato de relatório deve ser json, csv ou html.")
            };
        }

        app.MapGet("/api/v1/diagnostics/profiles", () => DiagnosticProfiles.All);
        app.MapGet("/api/v1/diagnostics/overview", () => Locked(() => new { sessions = d.Sessions(), runs = d.Runs(), proposals = d.Proposals() }));
        app.MapPost("/api/v1/diagnostics/sessions", (CreateAiSessionRequest request) => Locked(() => d.CreateSession(request)));
        app.MapPost("/api/v1/diagnostics/sessions/{id}/renew", (string id, AiSessionRenewRequest request) => Locked(() => d.RenewSession(id, request.DurationMinutes)));
        app.MapPost("/api/v1/diagnostics/sessions/{id}/revoke", (string id) => Locked(() => d.RevokeSession(id)));
        app.MapPost("/api/v1/diagnostics/runs", (StartDiagnosticRequest request, HttpContext ctx) => Locked(() => d.StartPanelRun(request, Environment.UserName)));
        app.MapGet("/api/v1/diagnostics/runs/{id}", (string id) => Locked(() => d.GetRun(id)));
        app.MapGet("/api/v1/diagnostics/runs/{id}/metrics", (string id, int? maxPoints) => Locked(() =>
        {
            var run = d.GetRun(id); var samples = d.ReportSamples(id).TakeLast(Math.Clamp(maxPoints ?? 20000, 1, 20000)).ToArray();
            return new { runId = id, samples, aggregates = d.Aggregates(run), coverage = new { returned = samples.Length, total = d.ReportSamples(id).Count } };
        }));
        app.MapDelete("/api/v1/diagnostics/runs/{id}", (string id) => Locked(() => d.DeleteRun(id)));
        app.MapGet("/api/v1/diagnostics/runs/{id}/report", (string id, string format) => Locked(() => Report(d.GetRun(id), format, () => d.PanelReport(id))));
        app.MapGet("/api/v1/diagnostics/proposals/{id}", (string id) => Locked(() => d.GetProposal(id)));
        app.MapPost("/api/v1/diagnostics/proposals", (ProposeActionRequest request) => Locked(() => d.ProposeFromPanel(request, Environment.UserName)));
        app.MapPost("/api/v1/diagnostics/proposals/{id}/approve", (string id, ApproveProposalRequest request) => Locked(() => d.ApproveProposal(id, request)));
        app.MapPost("/api/v1/diagnostics/proposals/{id}/reject", (string id, RejectProposalRequest request) => Locked(() => d.RejectProposal(id, request)));

        app.MapGet("/ai/v1/session", (HttpContext ctx) => Locked(() => d.SessionInfo(Ai(ctx))));
        app.MapGet("/ai/v1/devices", (HttpContext ctx) => Locked(() =>
        {
            var devices = d.Devices(Ai(ctx));
            var state = ctx.Request.Query["state"].ToString();
            if (state.Length == 0) return devices;
            return state.ToUpperInvariant() switch
            {
                "ONLINE" => devices.Where(device => device.TrustStatus == "TRUSTED" && device.LastSeenAtUtc > DateTimeOffset.UtcNow.AddSeconds(-45)).ToArray(),
                "OFFLINE" => devices.Where(device => device.TrustStatus != "TRUSTED" || device.LastSeenAtUtc <= DateTimeOffset.UtcNow.AddSeconds(-45)).ToArray(),
                "WINDOWS" or "RESCUE" or "WINPE" => devices.Where(device => device.Mode == state.ToUpperInvariant()).ToArray(),
                _ => throw new ApiException(400, "Filtro deve ser ONLINE, OFFLINE, WINDOWS, RESCUE ou WINPE.")
            };
        }));
        app.MapGet("/ai/v1/devices/{id}/inventory", (string id, HttpContext ctx) => Locked(() => d.Inventory(Ai(ctx), id)));
        app.MapGet("/ai/v1/devices/{id}/power", (string id, HttpContext ctx) => Locked(() => d.Power(Ai(ctx), id)));
        app.MapGet("/ai/v1/devices/{id}/sensors", (string id, HttpContext ctx) => Locked(() => d.Sensors(Ai(ctx), id)));
        app.MapPost("/ai/v1/runs", (StartDiagnosticRequest request, HttpContext ctx) => Locked(() => d.StartRun(Ai(ctx), request)));
        app.MapGet("/ai/v1/runs/{id}", (string id, HttpContext ctx) => Locked(() => d.Run(Ai(ctx), id)));
        app.MapGet("/ai/v1/jobs/{id}", (string id, HttpContext ctx) => Locked(() => d.GetJob(Ai(ctx), id)));
        app.MapPost("/ai/v1/jobs/{id}/cancel", (string id, HttpContext ctx) => Locked(() => d.CancelJob(Ai(ctx), id)));
        app.MapGet("/ai/v1/runs/{id}/metrics", (string id, HttpContext ctx) => Locked(() =>
        {
            var metrics = ctx.Request.Query["metricIds"].SelectMany(value => value?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) ?? []).ToArray();
            var maxPoints = int.TryParse(ctx.Request.Query["maxPoints"], out var limit) ? limit : 2000;
            int? interval = int.TryParse(ctx.Request.Query["intervalMilliseconds"], out var parsedInterval) ? parsedInterval : null;
            var aggregation = ctx.Request.Query["aggregation"].ToString();
            return d.Metrics(Ai(ctx), id, new(metrics, aggregation.Length == 0 ? null : aggregation.ToUpperInvariant(), maxPoints, interval));
        }));
        app.MapPost("/ai/v1/runs/{id}/metrics", (string id, MetricsQuery query, HttpContext ctx) => Locked(() => d.Metrics(Ai(ctx), id, query)));
        app.MapPost("/ai/v1/devices/{id}/processes", (string id, ProcessSummaryRequest request, HttpContext ctx) => Locked(() => d.StartProcesses(Ai(ctx), request with { DeviceId = id })));
        app.MapPost("/ai/v1/devices/{id}/events", (string id, EventSummaryRequest request, HttpContext ctx) => Locked(() => d.StartEvents(Ai(ctx), request with { DeviceId = id })));
        app.MapGet("/ai/v1/runs/{id}/findings", (string id, HttpContext ctx) => Locked(() => d.Findings(Ai(ctx), id)));
        app.MapPost("/ai/v1/proposals", (ProposeActionRequest request, HttpContext ctx) => Locked(() => d.Propose(Ai(ctx), request)));
        app.MapGet("/ai/v1/proposals/{id}", (string id, HttpContext ctx) => Locked(() => d.Proposal(Ai(ctx), id)));
        app.MapGet("/ai/v1/runs/{id}/report", (string id, string format, HttpContext ctx) => Locked(() => Report(d.Run(Ai(ctx), id), format, () => d.Report(Ai(ctx), id))));

        app.MapPost("/agent/v1/jobs/{id}/diagnostics/samples", (string id, DiagnosticBatch batch, HttpContext ctx) => Locked(() => d.AcceptBatch((string)ctx.Items["deviceId"]!, id, batch)));
        app.MapPost("/agent/v1/jobs/{id}/diagnostics/recovery", (string id, DiagnosticRecoveryReceipt receipt, HttpContext ctx) => Locked(() => d.AcceptRecovery((string)ctx.Items["deviceId"]!, id, receipt)));
    }
}
