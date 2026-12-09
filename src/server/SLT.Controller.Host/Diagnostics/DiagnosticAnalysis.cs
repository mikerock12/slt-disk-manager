namespace Slt.Controller;

public static class DiagnosticAnalysis
{
    public static MetricAggregate Aggregate(string metricId, IEnumerable<DiagnosticSample> source, int durationSeconds, int intervalMilliseconds)
    {
        var samples = source.Where(s => s.MetricId == metricId).OrderBy(s => s.Sequence).ToArray();
        var valid = samples.Where(s => s.Value.HasValue && double.IsFinite(s.Value.Value) && s.Quality is "MEASURED" or "ESTIMATED").ToArray();
        var values = valid.Select(s => s.Value!.Value).Order().ToArray();
        var expected = Math.Max(1, durationSeconds * 1000.0 / Math.Max(250, intervalMilliseconds));
        var quality = valid.Length == 0 ? samples.FirstOrDefault()?.Quality ?? "UNSUPPORTED" : valid.Any(s => s.Quality == "MEASURED") ? "MEASURED" : "ESTIMATED";
        double? trend = null;
        if (valid.Length > 1)
        {
            var xMean = valid.Average(s => (double)s.ElapsedMs); var yMean = valid.Average(s => s.Value!.Value);
            var denominator = valid.Sum(s => Math.Pow(s.ElapsedMs - xMean, 2));
            if (denominator > 0) trend = valid.Sum(s => (s.ElapsedMs - xMean) * (s.Value!.Value - yMean)) / denominator * 60000;
        }
        return new(metricId, samples.FirstOrDefault()?.Unit ?? "", valid.Length,
            values.Length == 0 ? null : values.Average(), Percentile(values, .5), Percentile(values, .95),
            values.Length == 0 ? null : values[0], values.Length == 0 ? null : values[^1], trend,
            Math.Round(Math.Min(100, valid.Length / expected * 100), 2), quality);
    }

    public static DiagnosticFinding[] Find(DiagnosticRun run, IReadOnlyList<DiagnosticSample> samples, IReadOnlyList<DiagnosticProposal> proposals)
    {
        var findings = new List<DiagnosticFinding>();
        var temperature = Aggregate("cpu.package.temperature", samples, run.DurationSeconds, run.IntervalMilliseconds);
        var cpu = Aggregate("cpu.usage.total", samples, run.DurationSeconds, run.IntervalMilliseconds);
        var power = Aggregate("cpu.package.power", samples, run.DurationSeconds, run.IntervalMilliseconds);
        var gpu = Aggregate("gpu.usage", samples, run.DurationSeconds, run.IntervalMilliseconds);
        string[] Evidence(string metric) => samples.Where(s => s.MetricId == metric && s.Value.HasValue).OrderByDescending(s => s.Value).Take(8).Select(s => s.EvidenceId).ToArray();

        if (run.Profile == "thermal_idle" && temperature.Count == 0)
            findings.Add(new("SENSOR_INCONCLUSIVE", "1", "Temperatura da CPU indisponível", "Não há amostras válidas de temperatura de package. A ausência não permite concluir superaquecimento ou funcionamento normal.", [], ["cpu.package.temperature"], "INFO", "INCONCLUSIVA", ["Revisar provedor e permissões; usar ferramenta de referência licenciada sem disputa de sensores.", "Homologar o hardware antes de interpretar limites."], "MEASUREMENT"));
        if (run.Profile == "thermal_idle" && cpu.Average >= 5)
        {
            var uptime = run.Inventory is { } inventory && inventory.TryGetProperty("uptimeSeconds", out var uptimeElement) && uptimeElement.TryGetDouble(out var seconds) ? (double?)seconds : null;
            if (uptime < 1800)
                findings.Add(new("THERMAL_BOOT_ACTIVITY", "1", "Atividade pós-boot durante a medição", $"O Windows estava ligado há aproximadamente {(uptime / 60):F0} minutos e a carga média de CPU foi {cpu.Average:F1}%. A fase pós-boot deve ser separada da fase estabilizada.", Evidence("cpu.usage.total"), ["Confirmação de processos pós-boot quando ausente"], "INFO", "OBSERVADA", ["Aguardar atualização, indexação e verificação de segurança; repetir a fase estabilizada sem gerar carga."], "MEASUREMENT"));
            findings.Add(new("IDLE_NOT_REACHED", "1", "Repouso controlado não alcançado", $"A utilização média de CPU foi {cpu.Average:F1}%, acima do critério operacional de 5%. A fase não deve ser tratada como ociosidade estabilizada.", Evidence("cpu.usage.total"), [], "INFO", "OBSERVADA", ["Repetir após a atividade pós-boot terminar e revisar o resumo de processos."], "MEASUREMENT"));
        }
        if (temperature.Median >= 80 && cpu.Average < 5 && power.Median >= 20)
            findings.Add(new("THERMAL_HIGH_IDLE_POWER", "1", "Temperatura elevada com consumo sustentado", "Temperatura mediana igual ou superior a 80 °C coincide com potência de package igual ou superior a 20 W sob baixa carga. Os limiares são operacionais, não limites do fabricante.", [.. Evidence("cpu.package.temperature"), .. Evidence("cpu.package.power"), .. Evidence("cpu.usage.total")], ["Temperatura ambiente", "Limite térmico do SKU"], "ATTENTION", "MODERADA", ["Comparar boost, plano de energia e atividade de processos; validar fonte dos sensores.", "Propor teste reversível somente se o suporte for comprovado."]));
        if (temperature.Median >= 80 && cpu.Average < 5 && power.P95 <= 15)
            findings.Add(new("THERMAL_LOW_POWER_HIGH_TEMP", "1", "Temperatura elevada com baixa potência medida", "Há temperatura sustentada com potência de package baixa. São hipóteses de refrigeração, contato, heatpipe, poeira ou ventilação, não confirmação de defeito mecânico.", [.. Evidence("cpu.package.temperature"), .. Evidence("cpu.package.power")], ["Temperatura ambiente", "Inspeção física", "RPM das ventoinhas"], "ATTENTION", "MODERADA", ["Conferir ventilação e ambiente.", "Solicitar inspeção física autorizada antes de atribuir causa."]));
        if (run.Profile is "thermal_idle" or "gpu_idle" && (gpu.Average >= 5 || Aggregate("gpu.power", samples, run.DurationSeconds, run.IntervalMilliseconds).Median >= 5))
            findings.Add(new("DGPU_ACTIVE_IDLE", "1", "GPU ativa durante a janela de baixa carga", "Foram observadas atividade ou potência de GPU. Consultas diretas podem despertar a dGPU; a fase e a fonte precisam ser consideradas.", [.. Evidence("gpu.usage"), .. Evidence("gpu.power")], ["Separação iGPU/dGPU quando ausente"], "INFO", "MODERADA", ["Correlacionar com processos e repetir com coleta passiva antes de consultar NVML/nvidia-smi."]));
        if (run.Profile == "thermal_idle" && !samples.Any(s => s.MetricId == "fan.rpm" && s.Quality == "MEASURED"))
            findings.Add(new("FAN_TELEMETRY_UNAVAILABLE", "1", "RPM das ventoinhas não disponível", "Nenhuma leitura válida de RPM foi fornecida. Isso não significa ventoinha parada nem comprova falha.", [], ["fan.rpm"], "INFO", "OBSERVADA", ["Usar somente interface EC/OEM documentada; não escrever em EC/MSR.", "Realizar inspeção física se houver indícios."], "MEASUREMENT"));
        var whea = (run.Events ?? []).Where(e => e.Provider.Contains("WHEA", StringComparison.OrdinalIgnoreCase) || e.Channel.Contains("WHEA", StringComparison.OrdinalIgnoreCase)).ToArray();
        if (whea.Length > 0)
            findings.Add(new("WHEA_CORRELATED", "1", "Eventos WHEA no período", $"{whea.Length} evento(s) WHEA foram filtrados no intervalo autorizado. Correlação temporal não identifica sozinha o componente causador.", whea.Select(e => e.EvidenceId).ToArray(), ["Detalhes técnicos necessários não coletados"], "ATTENTION", "MODERADA", ["Comparar timestamps com amostras e investigar drivers/firmware oficiais sem atualização automática."], "MEASUREMENT"));

        foreach (var proposal in proposals.Where(p => p.DeviceId == run.DeviceId && p.State == "COMPLETED"))
        {
            var action = proposal.ActionResult;
            if (action?.Baseline == null || action.Test == null) continue;
            var before = action.Baseline.SingleOrDefault(a => a.MetricId == "cpu.package.temperature")?.Median;
            var during = action.Test.SingleOrDefault(a => a.MetricId == "cpu.package.temperature")?.Median;
            var clockBefore = action.Baseline.SingleOrDefault(a => a.MetricId == "cpu.frequency.effective")?.Median;
            var clockDuring = action.Test.SingleOrDefault(a => a.MetricId == "cpu.frequency.effective")?.Median;
            if (before - during >= 5 && (clockBefore - clockDuring > 0 || action.Test.Any(a => a.MetricId == "cpu.package.power" && a.Median < action.Baseline.SingleOrDefault(b => b.MetricId == a.MetricId)?.Median)))
                findings.Add(new("BOOST_SENSITIVE", "1", "Resposta térmica ao teste reversível de boost", "A fase B apresentou queda térmica de pelo menos 5 °C com mudança coerente de frequência ou potência. O resultado descreve este teste A/B/A e não comprova defeito.", [proposal.Id], ["Temperatura ambiente e condições equivalentes"], "INFO", "MODERADA", ["Manter somente mediante nova aprovação explícita e documentar impacto de desempenho.", "Confirmar que o plano original foi restaurado."]));
        }
        return findings.GroupBy(f => f.FindingId).Select(g => g.First()).ToArray();
    }

    private static double? Percentile(double[] sorted, double percentile)
    {
        if (sorted.Length == 0) return null;
        var index = (sorted.Length - 1) * percentile; var lower = (int)Math.Floor(index); var upper = (int)Math.Ceiling(index);
        return sorted[lower] + (sorted[upper] - sorted[lower]) * (index - lower);
    }
}
