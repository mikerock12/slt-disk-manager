using System.Globalization;
using System.Net;
using System.Text;

namespace Slt.Controller;

public static class DiagnosticReportBuilder
{
    public static object Structured(DiagnosticRun run, DiagnosticsService diagnostics)
    {
        var samples = diagnostics.ReportSamples(run.Id);
        var aggregates = diagnostics.Aggregates(run);
        var proposals = diagnostics.Proposals().Where(p => p.RunId == run.Id || p.DeviceId == run.DeviceId && p.ActionResult != null).ToArray();
        var pseudonym = "equipamento-" + Wire.Hash(run.DeviceId)[..12];
        return new
        {
            schemaVersion = 1,
            reportId = Guid.NewGuid().ToString(),
            generatedAtUtc = DateTimeOffset.UtcNow,
            serviceId = run.Id,
            device = new { id = pseudonym, mode = run.Origin },
            profile = run.Profile,
            status = run.State,
            startedAtUtc = run.CreatedAtUtc,
            completedAtUtc = run.CompletedAtUtc,
            coverage = new { samples = samples.Count, metrics = aggregates.Length, durationSeconds = run.DurationSeconds, intervalMilliseconds = run.IntervalMilliseconds },
            conditions = new { powerSource = run.Power?.PowerSource ?? "UNKNOWN", ambient = "NOT_PROVIDED" },
            power = run.Power,
            sensors = run.SensorCapabilities ?? [],
            aggregates,
            findings = run.Findings ?? [],
            events = run.Events ?? [],
            actions = proposals,
            limitations = run.LatestResult?.Limitations ?? [],
            warnings = run.LatestResult?.Warnings ?? [],
            aiAnalysis = (object?)null,
            privacy = "Relatório sanitizado. A revisão do operador é obrigatória antes de compartilhar com um host de IA externo.",
            evidence = samples.Select(s => new { s.EvidenceId, s.MetricId, s.Sequence, s.CapturedAtUtc, s.ElapsedMs, s.Value, s.Unit, s.Source, s.Quality, s.PowerSource, s.Flags }).ToArray()
        };
    }

    public static string Csv(DiagnosticRun run, DiagnosticsService diagnostics)
    {
        var output = new StringBuilder("schemaVersion,runId,evidenceId,sequence,capturedAtUtc,elapsedMs,metricId,value,unit,source,sensorId,quality,powerSource,flags\n");
        foreach (var s in diagnostics.ReportSamples(run.Id))
            output.AppendLine(string.Join(',', new[] { "1", run.Id, s.EvidenceId, s.Sequence.ToString(CultureInfo.InvariantCulture), s.CapturedAtUtc.ToString("O"), s.ElapsedMs.ToString(CultureInfo.InvariantCulture), s.MetricId, s.Value?.ToString("R", CultureInfo.InvariantCulture) ?? "", s.Unit, s.Source, s.SensorId, s.Quality, s.PowerSource, string.Join(' ', s.Flags) }.Select(EscapeCsv)));
        return output.ToString();
    }

    public static string Html(DiagnosticRun run, DiagnosticsService diagnostics)
    {
        var aggregates = diagnostics.Aggregates(run); var samples = diagnostics.ReportSamples(run.Id);
        var html = new StringBuilder("<!doctype html><html lang=\"pt-BR\"><head><meta charset=\"utf-8\"><meta name=\"viewport\" content=\"width=device-width\"><title>Relatório SLT Disk Manager</title><style>body{font-family:Segoe UI,Arial;background:#111;color:#eee;max-width:1180px;margin:auto;padding:28px}h1,h2{color:#ff9d52}table{border-collapse:collapse;width:100%;margin:12px 0 28px}th,td{border:1px solid #444;padding:8px;text-align:left;vertical-align:top}th{background:#252525}.card{background:#1c1c1c;border:1px solid #3b3b3b;border-radius:8px;padding:16px;margin:12px 0}.muted{color:#bbb}svg{background:#181818;width:100%;height:220px}@media print{body{background:white;color:black;max-width:none}h1,h2{color:#7b3e00}.card,th{background:white}svg{background:white}}</style></head><body>");
        html.Append("<h1>SLT Disk Manager — diagnóstico remoto</h1>");
        html.Append($"<div class=\"card\"><strong>Atendimento:</strong> {E(run.Id)}<br><strong>Equipamento:</strong> equipamento-{E(Wire.Hash(run.DeviceId)[..12])}<br><strong>Perfil:</strong> {E(run.Profile)}<br><strong>Estado:</strong> {E(run.State)}<br><strong>Início:</strong> {E(run.CreatedAtUtc.ToString("O"))}<br><strong>Alimentação:</strong> {E(run.Power?.PowerSource ?? "UNKNOWN")}<br><strong>Ambiente:</strong> não informado</div>");
        html.Append("<p class=\"muted\">Medições, inferências e recomendações são diferenciadas. Este documento não é homologação física nem confirmação de defeito mecânico.</p><h2>Cobertura e agregações</h2><table><thead><tr><th>Métrica</th><th>Unidade</th><th>Amostras</th><th>Média</th><th>Mediana</th><th>P95</th><th>Mín.</th><th>Máx.</th><th>Cobertura</th><th>Qualidade</th></tr></thead><tbody>");
        foreach (var a in aggregates) html.Append($"<tr><td>{E(a.MetricId)}</td><td>{E(a.Unit)}</td><td>{a.Count}</td><td>{N(a.Average)}</td><td>{N(a.Median)}</td><td>{N(a.P95)}</td><td>{N(a.Minimum)}</td><td>{N(a.Maximum)}</td><td>{a.CoveragePercent.ToString("F2", CultureInfo.InvariantCulture)}%</td><td>{E(a.Quality)}</td></tr>");
        html.Append("</tbody></table>");
        foreach (var aggregate in aggregates.Where(a => a.Count > 1 && a.Unit is "C" or "W" or "MHz" or "%" or "RPM")) html.Append(Chart(aggregate.MetricId, samples));
        html.Append("<h2>Hipóteses explicáveis</h2>");
        foreach (var f in run.Findings ?? []) html.Append($"<div class=\"card\"><strong>{E(f.Title)}</strong> ({E(f.Classification)}, confiança {E(f.Confidence)})<p>{E(f.Description)}</p><p><strong>Evidências:</strong> {E(string.Join(", ", f.EvidenceIds))}</p><p><strong>Dados ausentes:</strong> {E(string.Join(", ", f.MissingData))}</p><p><strong>Próximos passos:</strong> {E(string.Join(" ", f.NextSteps))}</p></div>");
        html.Append("<h2>Eventos técnicos sanitizados</h2><table><thead><tr><th>Data</th><th>Canal/provedor</th><th>Evento</th><th>Mensagem</th><th>Evidência</th></tr></thead><tbody>");
        foreach (var e in run.Events ?? []) html.Append($"<tr><td>{E(e.TimestampUtc.ToString("O"))}</td><td>{E(e.Channel)} / {E(e.Provider)}</td><td>{E(e.EventId)}</td><td>{E(e.Message)}</td><td>{E(e.EvidenceId)}</td></tr>");
        html.Append("</tbody></table><h2>Ações e restauração</h2><table><thead><tr><th>Ação</th><th>Estado</th><th>Rollback</th><th>Leitura de volta</th><th>Plano original</th></tr></thead><tbody>");
        foreach (var p in diagnostics.Proposals().Where(p => p.RunId == run.Id || p.DeviceId == run.DeviceId && p.ActionResult != null)) html.Append($"<tr><td>{E(p.ActionId)}</td><td>{E(p.State)}</td><td>{E(p.RollbackState ?? "UNKNOWN")}</td><td>{E(p.ActionResult?.ReadbackVerified.ToString() ?? "UNKNOWN")}</td><td>{E(p.ActionResult?.OriginalSchemeGuid ?? "")}</td></tr>");
        html.Append("</tbody></table><h2>Limitações e privacidade</h2>");
        foreach (var limitation in run.LatestResult?.Limitations ?? []) html.Append($"<p>{E(limitation)}</p>");
        html.Append("<p>Relatório sanitizado. O operador deve revisar antes de compartilhar com inferência externa. Nenhuma análise de IA foi incorporada automaticamente.</p><p>JSON e CSV contêm as referências de evidência. Impressão/PDF pode ser feita pelo mecanismo local do navegador, sem conteúdo remoto.</p></body></html>");
        return html.ToString();
    }

    private static string Chart(string metricId, IReadOnlyList<DiagnosticSample> samples)
    {
        var points = samples.Where(s => s.MetricId == metricId && s.Value.HasValue && double.IsFinite(s.Value.Value)).OrderBy(s => s.ElapsedMs).ToArray();
        if (points.Length < 2) return "";
        var minX = points.Min(s => s.ElapsedMs); var maxX = Math.Max(minX + 1, points.Max(s => s.ElapsedMs));
        var minY = points.Min(s => s.Value!.Value); var maxY = Math.Max(minY + .0001, points.Max(s => s.Value!.Value));
        var polyline = string.Join(' ', points.Select(s => $"{(20 + (s.ElapsedMs - minX) * 960.0 / (maxX - minX)).ToString("F2", CultureInfo.InvariantCulture)},{(190 - (s.Value!.Value - minY) * 160.0 / (maxY - minY)).ToString("F2", CultureInfo.InvariantCulture)}"));
        return $"<h3>{E(metricId)} ({E(points[0].Unit)})</h3><svg viewBox=\"0 0 1000 220\" role=\"img\" aria-label=\"Série temporal de {E(metricId)}\"><line x1=\"20\" y1=\"190\" x2=\"980\" y2=\"190\" stroke=\"#777\"/><polyline fill=\"none\" stroke=\"#ff9d52\" stroke-width=\"2\" points=\"{polyline}\"/><text x=\"20\" y=\"215\" fill=\"currentColor\">0 → {(maxX / 1000.0).ToString("F1", CultureInfo.InvariantCulture)} s; mín. {N(minY)} / máx. {N(maxY)} {E(points[0].Unit)}</text></svg>";
    }

    private static string E(object? value) => WebUtility.HtmlEncode(value?.ToString() ?? "");
    private static string N(double? value) => value?.ToString("F3", CultureInfo.InvariantCulture) ?? "indisponível";
    private static string EscapeCsv(string value) => $"\"{value.Replace("\"", "\"\"")}\"";
}
