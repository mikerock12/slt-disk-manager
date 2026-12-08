using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;

namespace SLT.Desktop;

public static class DiagnosticProposalSafety
{
    public static string Challenge(DiagnosticProposal proposal) => !string.IsNullOrWhiteSpace(proposal.Challenge)
        ? proposal.Challenge
        : $"AUTORIZAR {proposal.ActionId} {proposal.DeviceId} {proposal.PayloadHash}";

    public static bool CanApprove(DiagnosticProposal proposal, string typedChallenge, bool consent, DateTimeOffset now) =>
        proposal.State == "AWAITING_APPROVAL" && now < proposal.ExpiresAtUtc && consent &&
        proposal.PayloadHash.Length == 64 && proposal.PayloadHash.All(Uri.IsHexDigit) &&
        string.Equals(typedChallenge, Challenge(proposal), StringComparison.Ordinal);

    public static string Diff(DiagnosticProposal proposal)
    {
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web) { WriteIndented = true };
        var before = JsonSerializer.Serialize(proposal.Before, options);
        var after = JsonSerializer.Serialize(proposal.After ?? proposal.Parameters, options);
        return "ANTES — estado lido no dispositivo\n" + string.Join("\n", before.Split('\n').Select(line => "- " + line.TrimEnd())) +
            "\n\nDEPOIS — somente os parâmetros propostos\n" + string.Join("\n", after.Split('\n').Select(line => "+ " + line.TrimEnd()));
    }
}

public sealed class ProposalApprovalWindow : Window
{
    private readonly TextBox _challenge;
    private readonly CheckBox _consent;
    private readonly Button _approve;
    private readonly DiagnosticProposal _proposal;
    public string TypedChallenge => _challenge.Text;

    public ProposalApprovalWindow(DiagnosticProposal proposal, string hostname)
    {
        _proposal = proposal;
        Title = "Revisar proposta de diagnóstico";
        Style = (Style)Application.Current.FindResource("AppWindow");
        Width = 850; Height = 780; MinWidth = 700; MinHeight = 600;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var layout = new Grid { Margin = new Thickness(24) };
        layout.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
        layout.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        var content = new StackPanel();
        void Text(string value, double size = 15, bool bold = false, Brush? brush = null) => content.Children.Add(new TextBlock
        {
            Text = value, FontSize = size, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal,
            TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12), Foreground = brush ?? (Brush)Application.Current.FindResource("TextBrush")
        });
        Text(proposal.ActionLabel, 23, true);
        Text($"Dispositivo: {hostname}\nID: {proposal.DeviceId}\nProposta: {proposal.Id}\nOrigem: {proposal.Origin}\nExpira: {proposal.ExpiresAtUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss}");
        Text("MOTIVO APRESENTADO PELA IA\n" + proposal.Reason, 15, true);
        Text("EVIDÊNCIAS\n" + proposal.Evidence);
        Text("RISCO E RECUPERAÇÃO\n" + DiagnosticDisplay.Risk(proposal), 15, false, (Brush)Application.Current.FindResource("AccentTextBrush"));
        Text("DIFF E PARÂMETROS DO PLANO EXATO", 15, true);
        content.Children.Add(new TextBox
        {
            Text = DiagnosticProposalSafety.Diff(proposal), IsReadOnly = true, AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap, FontFamily = new FontFamily("Consolas"), FontSize = 12.5,
            MinHeight = 170, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Margin = new Thickness(0, 0, 0, 14)
        });
        Text("SHA-256 do payload (conferido novamente no envio):\n" + proposal.PayloadHash, 13, false, (Brush)Application.Current.FindResource("MutedBrush"));
        Text("Digite exatamente o desafio contextual. Ele fica vazio propositalmente e Enter não aprova:", 15, true);
        var challenge = DiagnosticProposalSafety.Challenge(proposal);
        Text(challenge, 14, true, (Brush)Application.Current.FindResource("AccentTextBrush"));
        _challenge = new TextBox { Text = "", MinHeight = 40, MaxLength = challenge.Length + 8, Margin = new Thickness(0, 0, 0, 14) };
        content.Children.Add(_challenge);
        _consent = new CheckBox
        {
            Content = new TextBlock { TextWrapping = TextWrapping.Wrap, Text = "Conferi o dispositivo, o diff, as evidências e o hash. Autorizo somente esta alteração temporária e o rollback previsto." },
            IsChecked = false, Margin = new Thickness(0, 0, 0, 16)
        };
        content.Children.Add(_consent);
        layout.Children.Add(new ScrollViewer { Content = content, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 16, 0, 0) };
        var cancel = new Button { Content = "Voltar sem alterar", Style = (Style)Application.Current.FindResource("SecondaryButton"), IsCancel = true, IsDefault = false };
        cancel.Click += (_, _) => DialogResult = false;
        _approve = new Button { Content = "Aprovar esta proposta", IsEnabled = false, IsDefault = false };
        void Update() => _approve.IsEnabled = DiagnosticProposalSafety.CanApprove(proposal, _challenge.Text, _consent.IsChecked == true, DateTimeOffset.UtcNow);
        _challenge.TextChanged += (_, _) => Update();
        _consent.Checked += (_, _) => Update();
        _consent.Unchecked += (_, _) => Update();
        _approve.Click += (_, _) => { Update(); if (_approve.IsEnabled) DialogResult = true; };
        buttons.Children.Add(cancel); buttons.Children.Add(_approve);
        Grid.SetRow(buttons, 1); layout.Children.Add(buttons);
        Content = layout;
        Update();
    }
}

public sealed class ProposalRejectionWindow : Window
{
    private readonly TextBox _reason;
    private readonly Button _reject;
    public string Reason => _reason.Text.Trim();

    public ProposalRejectionWindow(DiagnosticProposal proposal)
    {
        Title = "Rejeitar proposta de IA";
        Style = (Style)Application.Current.FindResource("AppWindow");
        Width = 650; SizeToContent = SizeToContent.Height; ResizeMode = ResizeMode.NoResize;
        WindowStartupLocation = WindowStartupLocation.CenterOwner;
        var content = new StackPanel { Margin = new Thickness(24) };
        content.Children.Add(new TextBlock { Text = "Rejeitar sem executar", FontSize = 22, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        content.Children.Add(new TextBlock { Text = $"{proposal.ActionLabel}\nDispositivo: {proposal.DeviceId}\nA rejeição não significa que um rollback já ocorreu.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) });
        content.Children.Add(new TextBlock { Text = "Motivo obrigatório", Style = (Style)Application.Current.FindResource("Caption") });
        _reason = new TextBox { MinHeight = 100, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, VerticalContentAlignment = VerticalAlignment.Top, MaxLength = 1000 };
        content.Children.Add(_reason);
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 18, 0, 0) };
        var cancel = new Button { Content = "Voltar", Style = (Style)Application.Current.FindResource("SecondaryButton"), IsCancel = true, IsDefault = false };
        cancel.Click += (_, _) => DialogResult = false;
        _reject = new Button { Content = "Rejeitar proposta", Style = (Style)Application.Current.FindResource("DangerButton"), IsEnabled = false, IsDefault = false };
        _reject.Click += (_, _) => { if (_reject.IsEnabled) DialogResult = true; };
        _reason.TextChanged += (_, _) => _reject.IsEnabled = Reason.Length >= 3;
        buttons.Children.Add(cancel); buttons.Children.Add(_reject); content.Children.Add(buttons);
        Content = content;
    }
}
