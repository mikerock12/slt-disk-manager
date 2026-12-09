using Microsoft.Win32;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Controls;

namespace SLT.Desktop;

public partial class DiagnosticsPanel : UserControl, IDisposable
{
    private Func<ControllerClient>? _client;
    private Func<(string Endpoint, string ServerPin)>? _serverMetadata;
    private readonly AiCredentialStore _credentials = new();
    private CancellationTokenSource? _refreshCts;
    private Device[] _devices = [];
    private DiagnosticRun[] _runs = [];
    private DiagnosticSample[] _samples = [];
    private bool _busy;
    private bool _updating;
    private bool _trackMetrics;
    private string? _lastRunDeviceId;
    private string? _lastSessionDeviceId;

    public DiagnosticsPanel()
    {
        InitializeComponent();
        SessionOperator.Text = Environment.UserName;
        Loaded += (_, _) => UpdateButtons();
        IsVisibleChanged += (_, _) =>
        {
            if (!IsVisible)
            {
                _refreshCts?.Cancel();
                _refreshCts?.Dispose();
                _refreshCts = null;
            }
        };
        RunConsent.Click += (_, _) => UpdateButtons();
        SessionConsent.Click += (_, _) => UpdateButtons();
        UpdateButtons();
    }

    public void Configure(Func<ControllerClient> client, Func<(string Endpoint, string ServerPin)> serverMetadata)
    {
        _client = client;
        _serverMetadata = serverMetadata;
    }
    private ControllerClient Client => _client?.Invoke() ?? throw new InvalidOperationException("Conecte ao Controller local.");
    public int DefaultSessionDurationMinutes => 60;
    public string[] SelectedScopes => ScopeBoxes().Where(box => box.IsChecked == true).Select(box => (string)box.Tag).ToArray();
    public string CurrentGuide => (IntegrationTabs.SelectedItem as TabItem)?.Header?.ToString() switch
    {
        "Claude Code" => GuideClaude.Text, "Gemini" => GuideGemini.Text, "Grok" => GuideGrok.Text,
        "Outro" => GuideOther.Text, _ => GuideCodex.Text
    };

    public void UpdateDevices(Device[] devices)
    {
        _devices = devices.Where(device => device.TrustStatus == "TRUSTED").ToArray();
        var runId = (RunDevice.SelectedItem as Device)?.Id;
        var sessionId = (SessionDevice.SelectedItem as Device)?.Id;
        RunDevice.ItemsSource = _devices;
        SessionDevice.ItemsSource = _devices;
        RunDevice.SelectedItem = _devices.FirstOrDefault(device => device.Id == runId) ?? _devices.FirstOrDefault();
        SessionDevice.SelectedItem = _devices.FirstOrDefault(device => device.Id == sessionId) ?? _devices.FirstOrDefault();
        ApplyDeviceLabels();
        RunDeviceCapabilities.Text = RunDevice.SelectedItem is Device device
            ? $"Capacidades anunciadas: {(device.Inventory?.Capabilities is { Length: > 0 } capabilities ? string.Join(", ", capabilities) : "nenhuma informada")}. O Controller bloqueia recursos ausentes."
            : "Selecione um dispositivo para conferir suas capacidades anunciadas.";
        UpdateButtons();
    }

    public async Task RefreshAsync()
    {
        if (!IsVisible || _busy) return;
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = new CancellationTokenSource();
        await RunAsync(async ct =>
        {
            await LoadMetadataAsync(ct);
            if (_trackMetrics && Runs.SelectedItem is DiagnosticRun run && run.State is "QUEUED" or "RUNNING") await LoadMetricsCore(ct);
        }, _refreshCts.Token, refresh: true);
    }

    private async Task LoadMetadataAsync(CancellationToken ct)
    {
        var overview = await Client.GetOptionalAsync<DiagnosticOverview>("/api/v1/diagnostics/overview", ct);
        if (overview is null)
        {
            Status.Text = "Diagnóstico remoto indisponível neste Controller (404). O restante do painel continua atualizando normalmente.";
            return;
        }
        UpdateData(overview.Sessions, overview.Runs, overview.Proposals);
        Status.Text = $"Atualizado às {DateTime.Now:HH:mm:ss}. Nenhuma coleta foi iniciada.";
    }

    public void UpdateData(AiDiagnosticSession[] sessions, DiagnosticRun[] runs, DiagnosticProposal[] proposals)
    {
        _updating = true;
        try
        {
            var sessionId = (Sessions.SelectedItem as AiDiagnosticSession)?.Id;
            Sessions.ItemsSource = sessions;
            Sessions.SelectedItem = sessions.FirstOrDefault(session => session.Id == sessionId) ?? sessions.FirstOrDefault();
            var runId = (Runs.SelectedItem as DiagnosticRun)?.Id;
            _runs = runs.OrderByDescending(run => run.CreatedAtUtc).ToArray();
            Runs.ItemsSource = _runs;
            ReportRun.ItemsSource = _runs;
            Runs.SelectedItem = _runs.FirstOrDefault(run => run.Id == runId) ?? _runs.FirstOrDefault();
            ReportRun.SelectedItem = _runs.FirstOrDefault(run => run.Id == (ReportRun.SelectedItem as DiagnosticRun)?.Id) ?? _runs.FirstOrDefault();
            var proposalId = (Proposals.SelectedItem as DiagnosticProposal)?.Id;
            Proposals.ItemsSource = proposals.OrderByDescending(proposal => proposal.CreatedAtUtc).ToArray();
            Proposals.SelectedItem = proposals.FirstOrDefault(proposal => proposal.Id == proposalId) ?? proposals.FirstOrDefault();
            ApplyDeviceLabels();
            UpdateRunDetails();
            UpdateProposalDetails();
            UpdateIntegration();
        }
        finally { _updating = false; }
        UpdateButtons();
    }

    private void ApplyDeviceLabels()
    {
        if (_runs is not null) foreach (var run in _runs) run.DeviceLabel = NameOf(run.DeviceId);
        if (Proposals?.ItemsSource is IEnumerable<DiagnosticProposal> proposals) foreach (var proposal in proposals) proposal.DeviceLabel = NameOf(proposal.DeviceId);
    }

    private string NameOf(string id)
    {
        var device = _devices.FirstOrDefault(item => item.Id == id);
        return device is null ? id : $"{device.Hostname} • {device.OperatingSystem}";
    }

    private async Task RunAsync(Func<CancellationToken, Task> action, CancellationToken ct = default, bool refresh = false)
    {
        if (_busy) return;
        _busy = true;
        UpdateButtons();
        try { await action(ct); }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Status.Text = ex.Message;
            if (!refresh) MessageBox.Show(Window.GetWindow(this), ex.Message, "Diagnóstico remoto e IA", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { _busy = false; UpdateButtons(); }
    }

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await RefreshAsync();

    private async void StartRun_Click(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (RunDevice.SelectedItem is not Device device) throw new InvalidOperationException("Selecione um dispositivo pareado.");
        if (RunConsent.IsChecked != true) throw new InvalidOperationException("Registre a autorização do responsável antes de iniciar.");
        var profile = (RunProfile.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "general_health";
        if (!int.TryParse(RunDuration.Text, out var duration) || duration is < 1 or > 1800) throw new InvalidOperationException("A duração deve estar entre 1 e 1800 segundos.");
        if (!int.TryParse(RunInterval.Text, out var interval) || interval is < 250 or > 60000) throw new InvalidOperationException("O intervalo deve estar entre 250 e 60000 milissegundos.");
        var run = await Client.PostAsync<DiagnosticRun>("/api/v1/diagnostics/runs", new StartDiagnosticRequest(device.Id, profile, duration, interval, Purpose: "Diagnóstico nativo pelo painel; sem IA", Consent: true), ct);
        RunConsent.IsChecked = false;
        await LoadMetadataAsync(ct);
        Runs.SelectedItem = _runs.FirstOrDefault(item => item.Id == run.Id);
        Status.Text = "Diagnóstico de leitura solicitado. A disponibilidade de sensores será informada no resultado.";
    });

    private async void CancelRun_Click(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (Runs.SelectedItem is not DiagnosticRun run) throw new InvalidOperationException("Selecione uma execução.");
        if (string.IsNullOrWhiteSpace(run.CurrentJobId)) throw new InvalidOperationException("Esta execução não possui tarefa ativa para cancelar.");
        if (MessageBox.Show(Window.GetWindow(this), "Solicitar cancelamento cooperativo desta coleta? Isso não declara rollback concluído.", "Cancelar diagnóstico", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Client.PostAsync<JsonElement>($"/api/v1/jobs/{Uri.EscapeDataString(run.CurrentJobId)}/cancel", new { }, ct);
        await LoadMetadataAsync(ct);
        Status.Text = "Cancelamento solicitado. Consulte o estado real da execução e de eventual rollback.";
    });

    private void Runs_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || RunSummary is null) return;
        _trackMetrics = false;
        UpdateRunDetails();
        UpdateButtons();
    }

    private void UpdateRunDetails()
    {
        if (Runs.SelectedItem is not DiagnosticRun run)
        {
            RunSummary.Text = "Selecione uma execução. Dados indisponíveis permanecem ausentes, nunca viram zero.";
            Sensors.ItemsSource = Array.Empty<object>();
            Findings.ItemsSource = Array.Empty<object>();
            return;
        }
        var result = run.Result;
        var warnings = (result?.Warnings ?? []).Concat(result?.Limitations ?? []).Concat(run.Error is null ? [] : [run.Error]).ToArray();
        RunSummary.Text = $"{NameOf(run.DeviceId)}\nPerfil: {run.ProfileLabel} • duração {run.DurationSeconds}s • intervalo {run.IntervalMilliseconds}ms\n" +
            $"Resultado: {DiagnosticDisplay.RunState(result?.Outcome ?? run.State)} • fonte: {(run.Origin == "AI" ? "Sessão de IA autorizada" : "Diagnóstico nativo")}\n" +
            (warnings.Length == 0 ? "Sem avisos adicionais no resultado." : "Avisos/limitações: " + string.Join(" • ", warnings));
        Sensors.ItemsSource = run.Sensors;
        Findings.ItemsSource = run.RunFindings;
    }

    private void RunDetails_Click(object sender, RoutedEventArgs e)
    {
        if (Runs.SelectedItem is not DiagnosticRun run) { Status.Text = "Selecione uma execução."; return; }
        var details = new
        {
            run.Id, run.DeviceId, run.Profile, run.State, run.CreatedAtUtc, run.CompletedAtUtc, run.PendingKinds, run.CompletedKinds,
            inventário = run.Inventory ?? run.Result?.Inventory, energia = run.Power ?? run.Result?.Power,
            processos = run.Processes ?? run.Result?.Processes, eventos = run.Events ?? run.Result?.Events,
            achados = run.RunFindings, avisos = run.Result?.Warnings, limitações = run.Result?.Limitations, erro = run.Error
        };
        new DetailsWindow("Inventário e limitações do diagnóstico", JsonSerializer.Serialize(details, new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true })) { Owner = Window.GetWindow(this) }.ShowDialog();
    }

    private async void LoadMetrics_Click(object sender, RoutedEventArgs e)
    {
        _trackMetrics = true;
        await RunAsync(LoadMetricsCore);
    }

    private async Task LoadMetricsCore(CancellationToken ct)
    {
        if (Runs.SelectedItem is not DiagnosticRun run) throw new InvalidOperationException("Selecione uma execução para consultar as amostras já recebidas.");
        var response = await Client.GetOptionalAsync<DiagnosticMetricsResponse>($"/api/v1/diagnostics/runs/{Uri.EscapeDataString(run.Id)}/metrics?maxPoints=20000", ct);
        if (response is null) { Status.Text = "Este Controller não oferece a consulta administrativa de métricas (404)."; return; }
        var samples = response.Samples;
        _samples = samples;
        var selectedMetric = (MetricChoice.SelectedItem as MetricSeries)?.MetricId;
        var series = samples.GroupBy(sample => sample.MetricId).OrderBy(group => group.Key).Select(group => new MetricSeries(group.Key, group.ToArray())).ToArray();
        _updating = true;
        try
        {
            MetricChoice.ItemsSource = series;
            MetricChoice.SelectedItem = series.FirstOrDefault(item => item.MetricId == selectedMetric) ?? series.FirstOrDefault();
        }
        finally { _updating = false; }
        DrawSelectedMetric();
        Status.Text = samples.Length == 0 ? "A execução não possui amostras. Ausência de dados não é zero." : $"{samples.Length} de {response.Coverage.Total} amostras reais carregadas; nenhum sensor foi acionado por esta consulta.";
    }

    private void MetricChoice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_updating && MetricsChart is not null) DrawSelectedMetric();
    }

    private void DrawSelectedMetric()
    {
        if (MetricChoice.SelectedItem is not MetricSeries series)
        {
            MetricsChart.SetSamples([]);
            MetricsSummary.Text = "Nenhuma métrica disponível. Valores ausentes não são substituídos por zero.";
            return;
        }
        MetricsChart.SetSamples(series.Samples);
        MetricsSummary.Text = $"Métrica: {series.MetricId} • unidade: {MetricsChart.Unit}\nFonte(s): {MetricsChart.SourceSummary}\nQualidade: {MetricsChart.QualitySummary}\n" +
            $"Valores presentes: {MetricsChart.AvailableValueCount} de {MetricsChart.OriginalPointCount}; exibidos {MetricsChart.DrawnPointCount} com preservação de mínimos/máximos e lacunas.";
    }

    private async void CreateSession_Click(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (SessionDevice.SelectedItem is not Device device) throw new InvalidOperationException("Selecione exatamente um dispositivo autorizado.");
        if (SessionConsent.IsChecked != true) throw new InvalidOperationException("Registre o consentimento do responsável antes de criar a sessão.");
        if (!int.TryParse(SessionDuration.Text, out var duration) || duration is < 1 or > 480) throw new InvalidOperationException("A sessão deve durar de 1 a 480 minutos (8 horas).");
        if (SessionPurpose.Text.Trim().Length < 3) throw new InvalidOperationException("Informe a finalidade do diagnóstico.");
        if (SessionOperator.Text.Trim().Length < 2) throw new InvalidOperationException("Informe o operador local responsável.");
        var scopes = SelectedScopes;
        if (scopes.Length == 0) throw new InvalidOperationException("Selecione ao menos um escopo de leitura.");
        var integration = (SessionIntegration.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "GENERIC_MCP";
        var metadata = _serverMetadata?.Invoke() ?? throw new InvalidOperationException("A conexão atual não fornece os metadados públicos necessários ao Bridge.");
        if (metadata.ServerPin.Length != 64) throw new InvalidOperationException("Atualize a conexão do Controller antes de criar a sessão.");
        var created = await Client.PostAsync<AiSessionCreated>("/api/v1/diagnostics/sessions", new
        {
            deviceId = device.Id, @operator = SessionOperator.Text.Trim(), purpose = SessionPurpose.Text.Trim(), consent = true,
            durationMinutes = duration, scopes, dataPolicy = "LOCAL_ONLY", integration
        }, ct);
        try { _credentials.Save(created.Session.Id, created.Credential, metadata.Endpoint, metadata.ServerPin); }
        catch
        {
            try { await Client.PostAsync<JsonElement>($"/api/v1/diagnostics/sessions/{Uri.EscapeDataString(created.Session.Id)}/revoke", new { }, CancellationToken.None); } catch { }
            throw new InvalidOperationException("Não foi possível proteger a credencial com DPAPI e ACL. A sessão foi revogada; nenhum segredo foi exibido ou copiado.");
        }
        SessionConsent.IsChecked = false;
        SessionPurpose.Clear();
        await LoadMetadataAsync(ct);
        Sessions.SelectedItem = Sessions.Items.Cast<AiDiagnosticSession>().FirstOrDefault(session => session.Id == created.Session.Id);
        UpdateIntegration();
        Status.Text = "Sessão criada. Credencial protegida por DPAPI CurrentUser e ACL privada; não exibida, copiada ou registrada em logs.";
    });

    private async void RenewSession_Click(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (Sessions.SelectedItem is not AiDiagnosticSession session) throw new InvalidOperationException("Selecione uma sessão.");
        if (session.EffectiveStatus == "REVOKED") throw new InvalidOperationException("Uma sessão revogada não pode ser renovada. Crie outra com consentimento.");
        await Client.PostAsync<AiDiagnosticSession>($"/api/v1/diagnostics/sessions/{Uri.EscapeDataString(session.Id)}/renew", new AiSessionRenewRequest(60), ct);
        await LoadMetadataAsync(ct);
        Sessions.SelectedItem = Sessions.Items.Cast<AiDiagnosticSession>().FirstOrDefault(item => item.Id == session.Id);
        Status.Text = "Renovação por 60 minutos solicitada pelo painel. A credencial não foi revelada novamente.";
    });

    private async void RevokeSession_Click(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (Sessions.SelectedItem is not AiDiagnosticSession session) throw new InvalidOperationException("Selecione uma sessão.");
        if (MessageBox.Show(Window.GetWindow(this), $"Encerrar a sessão {session.Id}?\n\nA credencial deixa de ser aceita e coletas são canceladas pelo Controller. Rollback depende do recibo do agente e pode ficar pendente se o cliente estiver offline.", "Encerrar sessão IA", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Client.PostAsync<JsonElement>($"/api/v1/diagnostics/sessions/{Uri.EscapeDataString(session.Id)}/revoke", new { }, ct);
        _credentials.Delete(session.Id);
        await LoadMetadataAsync(ct);
        Status.Text = "Sessão revogada e arquivo local removido. Consulte propostas para confirmar qualquer rollback pendente.";
    });

    private void Sessions_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || CredentialStatus is null) return;
        UpdateIntegration();
        UpdateButtons();
    }

    private void UpdateIntegration()
    {
        if (Sessions.SelectedItem is not AiDiagnosticSession session)
        {
            GuideCodex.Text = GuideClaude.Text = GuideGemini.Text = GuideGrok.Text = GuideOther.Text = "";
            CredentialStatus.Text = "Nenhuma sessão selecionada. O segredo nunca é exibido nem copiado.";
            return;
        }
        GuideCodex.Text = AiIntegrationGuide.Build("Codex", session.Id);
        GuideClaude.Text = AiIntegrationGuide.Build("Claude Code", session.Id);
        GuideGemini.Text = AiIntegrationGuide.Build("Gemini", session.Id);
        GuideGrok.Text = AiIntegrationGuide.Build("Grok", session.Id);
        GuideOther.Text = AiIntegrationGuide.Build("Outro", session.Id);
        CredentialStatus.Text = $"Sessão {session.Id} • {session.StatusLabel} • credencial local: {(_credentials.IsValid(session.Id) ? "arquivo DPAPI válido" : "não presente neste usuário ou inacessível")}.\n" +
            $"Pasta protegida: {_credentials.DirectoryPath}\nO segredo não aparece em nenhuma configuração e não pode ser copiado pelo painel.";
    }

    private void CopyGuide_Click(object sender, RoutedEventArgs e)
    {
        if (Sessions.SelectedItem is null || string.IsNullOrWhiteSpace(CurrentGuide)) { Status.Text = "Selecione uma sessão para gerar a configuração."; return; }
        Clipboard.SetText(CurrentGuide);
        Status.Text = "Configuração sanitizada copiada. Ela contém somente o ID público da sessão, sem credencial.";
    }

    private void Proposals_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updating || ProposalReason is null) return;
        UpdateProposalDetails();
        UpdateButtons();
    }

    private void UpdateProposalDetails()
    {
        if (Proposals.SelectedItem is not DiagnosticProposal proposal)
        {
            ProposalReason.Text = ProposalRisk.Text = ProposalDiff.Text = "";
            return;
        }
        ProposalReason.Text = $"Ação: {proposal.ActionLabel}\nMotivo: {proposal.Reason}\nEvidências: {proposal.Evidence}\nEstado: {proposal.StateLabel}\nHash: {proposal.PayloadHash}\nErro: {proposal.Error ?? "nenhum"}";
        ProposalRisk.Text = DiagnosticDisplay.Risk(proposal) + $"\nRollback: {proposal.RollbackLabel}";
        ProposalDiff.Text = DiagnosticProposalSafety.Diff(proposal);
    }

    private async void ApproveProposal_Click(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (Proposals.SelectedItem is not DiagnosticProposal selected) throw new InvalidOperationException("Selecione uma proposta.");
        var proposal = await Client.GetAsync<DiagnosticProposal>($"/api/v1/diagnostics/proposals/{Uri.EscapeDataString(selected.Id)}", ct);
        var dialog = new ProposalApprovalWindow(proposal, NameOf(proposal.DeviceId)) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        if (!DiagnosticProposalSafety.CanApprove(proposal, dialog.TypedChallenge, true, DateTimeOffset.UtcNow)) throw new InvalidOperationException("A proposta mudou, expirou ou o desafio não confere. Atualize antes de aprovar.");
        await Client.PostAsync<JsonElement>($"/api/v1/diagnostics/proposals/{Uri.EscapeDataString(proposal.Id)}/approve",
            new ApproveProposalRequest(dialog.TypedChallenge, proposal.PayloadHash, SessionOperator.Text.Trim()), ct);
        await LoadMetadataAsync(ct);
        Status.Text = "Aprovação do payload exato enviada. Execução e rollback são estados separados; acompanhe os recibos.";
    });

    private async void RejectProposal_Click(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (Proposals.SelectedItem is not DiagnosticProposal proposal) throw new InvalidOperationException("Selecione uma proposta.");
        var dialog = new ProposalRejectionWindow(proposal) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        await Client.PostAsync<JsonElement>($"/api/v1/diagnostics/proposals/{Uri.EscapeDataString(proposal.Id)}/reject",
            new RejectProposalRequest(dialog.Reason, SessionOperator.Text.Trim()), ct);
        await LoadMetadataAsync(ct);
        Status.Text = "Proposta rejeitada sem autorizar nova execução. O estado de rollback continua sendo informado separadamente.";
    });

    private async void RefreshProposal_Click(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (Proposals.SelectedItem is not DiagnosticProposal proposal) throw new InvalidOperationException("Selecione uma proposta.");
        var current = await Client.GetAsync<DiagnosticProposal>($"/api/v1/diagnostics/proposals/{Uri.EscapeDataString(proposal.Id)}", ct);
        await LoadMetadataAsync(ct);
        Proposals.SelectedItem = Proposals.Items.Cast<DiagnosticProposal>().FirstOrDefault(item => item.Id == current.Id);
        Status.Text = $"Estado atualizado: {current.StateLabel}. Rollback: {current.RollbackLabel}. Nenhuma conclusão foi presumida pelo painel.";
    });

    private async void PreviewReport_Click(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (ReportRun.SelectedItem is not DiagnosticRun run) throw new InvalidOperationException("Selecione uma execução com relatório.");
        var format = SelectedReportFormat();
        var report = await Client.GetContentAsync($"/api/v1/diagnostics/runs/{Uri.EscapeDataString(run.Id)}/report?format={format}", ct);
        var content = FilterReport(report.Content, format);
        ReportPreview.Text = Encoding.UTF8.GetString(content);
        Status.Text = $"Prévia {format.ToUpperInvariant()} recebida do Controller ({report.ContentType}). Nenhum envio externo foi realizado.";
    });

    private async void ExportReport_Click(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (ReportRun.SelectedItem is not DiagnosticRun run) throw new InvalidOperationException("Selecione uma execução com relatório.");
        var format = SelectedReportFormat();
        var report = await Client.GetContentAsync($"/api/v1/diagnostics/runs/{Uri.EscapeDataString(run.Id)}/report?format={format}", ct);
        var picker = new SaveFileDialog
        {
            Title = "Exportar relatório de diagnóstico", FileName = $"slt-diagnostico-{run.Id}.{format}", AddExtension = true, DefaultExt = format,
            Filter = format switch { "json" => "Relatório JSON|*.json", "csv" => "Métricas CSV|*.csv", _ => "Relatório HTML|*.html" }
        };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        await File.WriteAllBytesAsync(picker.FileName, FilterReport(report.Content, format), ct);
        Status.Text = "Relatório exportado localmente. Revise a política de retenção e privacidade antes de compartilhar.";
    });

    private async void ProposeNative_Click(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (Runs.SelectedItem is not DiagnosticRun run || run.Power?.BoostSupported != true)
            throw new InvalidOperationException("Selecione uma execução com leitura de energia e suporte a boost confirmado.");
        var evidences = run.RunFindings.SelectMany(f => f.EvidenceIds).Distinct().Take(32).ToArray();
        var request = new ProposeActionRequest(run.DeviceId, "cpu_boost_disable", new(Ac: true, Dc: true, TestDurationSeconds: 60),
            "Teste A/B/A reversível solicitado pelo operador pelo painel nativo, sem IA.", evidences, run.Id);
        var proposal = await Client.PostAsync<DiagnosticProposal>("/api/v1/diagnostics/proposals", request, ct);
        await LoadMetadataAsync(ct);
        Proposals.SelectedItem = Proposals.Items.Cast<DiagnosticProposal>().FirstOrDefault(item => item.Id == proposal.Id);
        Status.Text = "Proposta nativa criada, ainda não aprovada nem executada. Revise o diff e confirme manualmente.";
    });

    private async void ImportProposal_Click(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        var picker = new OpenFileDialog { Title = "Importar proposta JSON sem executar", Filter = "Proposta JSON|*.json" };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        var file = new FileInfo(picker.FileName);
        if (file.Length <= 0 || file.Length > 256 * 1024) throw new InvalidOperationException("A proposta JSON deve ter no máximo 256 KiB.");
        var request = JsonSerializer.Deserialize<ProposeActionRequest>(await File.ReadAllTextAsync(file.FullName, ct), new JsonSerializerOptions(JsonSerializerDefaults.Web))
            ?? throw new InvalidOperationException("Proposta JSON vazia.");
        if (!_devices.Any(device => device.Id == request.DeviceId)) throw new InvalidOperationException("A proposta pertence a um dispositivo não pareado neste Controller.");
        var proposal = await Client.PostAsync<DiagnosticProposal>("/api/v1/diagnostics/proposals", request, ct);
        await LoadMetadataAsync(ct);
        Proposals.SelectedItem = Proposals.Items.Cast<DiagnosticProposal>().FirstOrDefault(item => item.Id == proposal.Id);
        Status.Text = "Proposta importada como pendente. O Controller revalidou dispositivo, ação, parâmetros e evidências; nada foi aprovado ou executado.";
    });

    public static byte[] SelectReportFields(byte[] content, bool includeSamples, bool includeEvents, bool includeActions)
    {
        var report = JsonNode.Parse(content) as JsonObject ?? throw new InvalidOperationException("Relatório JSON inválido.");
        if (!includeSamples) report.Remove("evidence");
        if (!includeEvents) report.Remove("events");
        if (!includeActions) report.Remove("actions");
        return Encoding.UTF8.GetBytes(report.ToJsonString(new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true }));
    }

    private byte[] FilterReport(byte[] content, string format)
    {
        if (format != "json") return content;
        return SelectReportFields(content, IncludeSamples.IsChecked == true, IncludeEvents.IsChecked == true, IncludeActions.IsChecked == true);
    }

    private async void DeleteReport_Click(object sender, RoutedEventArgs e) => await RunAsync(async ct =>
    {
        if (ReportRun.SelectedItem is not DiagnosticRun run) throw new InvalidOperationException("Selecione uma execução para excluir.");
        if (run.State is "QUEUED" or "RUNNING" or "CANCELLING") throw new InvalidOperationException("Cancele e aguarde a conclusão antes de excluir os dados.");
        if (MessageBox.Show(Window.GetWindow(this), $"Excluir amostras e relatório da execução {run.Id}?\n\nA auditoria mínima da ação será preservada. Esta exclusão local não pode ser desfeita.", "Excluir dados de diagnóstico", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        await Client.DeleteAsync($"/api/v1/diagnostics/runs/{Uri.EscapeDataString(run.Id)}", ct);
        ReportPreview.Clear();
        await LoadMetadataAsync(ct);
        Status.Text = "Execução e amostras excluídas localmente; a auditoria mínima foi preservada.";
    });

    private string SelectedReportFormat() => (ReportFormat.SelectedItem as ComboBoxItem)?.Tag?.ToString() ?? "json";

    private IEnumerable<CheckBox> ScopeBoxes() => [ScopeInventory, ScopePower, ScopeSensors, ScopeRun, ScopeJobs, ScopeCancel, ScopeMetrics, ScopeProcesses, ScopeEvents, ScopeFindings, ScopePropose, ScopeReports];

    private void RunProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RunDuration is null) return;
        RunDuration.Text = (RunProfile.SelectedItem as ComboBoxItem)?.Tag?.ToString() switch
        {
            "thermal_idle" => "600", "storage_health" => "60", "power_efficiency" or "gpu_idle" or "performance" => "300", _ => "120"
        };
    }

    private void SessionDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var selected = (SessionDevice.SelectedItem as Device)?.Id;
        if (_lastSessionDeviceId != null && selected != _lastSessionDeviceId) SessionConsent.IsChecked = false;
        _lastSessionDeviceId = selected;
        UpdateButtons();
    }

    private void RunDevice_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RunDeviceCapabilities is null) return;
        var selected = (RunDevice.SelectedItem as Device)?.Id;
        if (_lastRunDeviceId != null && selected != _lastRunDeviceId) RunConsent.IsChecked = false;
        _lastRunDeviceId = selected;
        RunDeviceCapabilities.Text = RunDevice.SelectedItem is Device device
            ? $"Capacidades anunciadas: {(device.Inventory?.Capabilities is { Length: > 0 } capabilities ? string.Join(", ", capabilities) : "nenhuma informada")}. O Controller bloqueia recursos ausentes."
            : "Selecione um dispositivo para conferir suas capacidades anunciadas.";
        UpdateButtons();
    }

    private void UpdateButtons()
    {
        if (StartRunButton is null) return;
        StartRunButton.IsEnabled = !_busy && RunConsent.IsChecked == true && RunDevice.SelectedItem is Device;
        CancelRunButton.IsEnabled = !_busy && Runs.SelectedItem is DiagnosticRun { CurrentJobId: not null } run && run.State is "RUNNING" or "QUEUED";
        LoadMetricsButton.IsEnabled = !_busy && Runs.SelectedItem is DiagnosticRun;
        CreateSessionButton.IsEnabled = !_busy && SessionConsent.IsChecked == true && SessionDevice.SelectedItem is Device;
        RenewSessionButton.IsEnabled = !_busy && Sessions.SelectedItem is AiDiagnosticSession session && session.EffectiveStatus != "REVOKED";
        RevokeSessionButton.IsEnabled = !_busy && Sessions.SelectedItem is AiDiagnosticSession selected && selected.EffectiveStatus != "REVOKED";
        CopyGuideButton.IsEnabled = !_busy && Sessions.SelectedItem is AiDiagnosticSession;
        ApproveProposalButton.IsEnabled = !_busy && Proposals.SelectedItem is DiagnosticProposal approve && approve.State == "AWAITING_APPROVAL";
        RejectProposalButton.IsEnabled = !_busy && Proposals.SelectedItem is DiagnosticProposal reject && reject.State == "AWAITING_APPROVAL";
        RefreshProposalButton.IsEnabled = !_busy && Proposals.SelectedItem is DiagnosticProposal;
        PreviewReportButton.IsEnabled = ExportReportButton.IsEnabled = !_busy && ReportRun.SelectedItem is DiagnosticRun;
        RefreshButton.IsEnabled = !_busy;
    }

    public void ResetConnection()
    {
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = null;
        UpdateDevices([]);
        UpdateData([], [], []);
        _samples = [];
        _trackMetrics = false;
        MetricChoice.ItemsSource = null;
        MetricsChart.SetSamples([]);
        ReportPreview.Clear();
        SessionConsent.IsChecked = false;
        RunConsent.IsChecked = false;
        Status.Text = "Conexão alterada. Estados de diagnóstico anteriores foram descartados; nenhuma coleta foi iniciada.";
    }

    public void Dispose()
    {
        _refreshCts?.Cancel();
        _refreshCts?.Dispose();
        _refreshCts = null;
    }

    private sealed record MetricSeries(string MetricId, DiagnosticSample[] Samples);
}
