using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;

namespace SLT.Desktop;

public static class MetricDownsampler
{
    public static DiagnosticSample[] Downsample(IEnumerable<DiagnosticSample> source, int maxPoints)
    {
        if (maxPoints < 4) throw new ArgumentOutOfRangeException(nameof(maxPoints), "Use ao menos quatro pontos.");
        var ordered = source.OrderBy(s => s.CapturedAtUtc).ThenBy(s => s.Sequence).ToArray();
        if (ordered.Length <= maxPoints) return ordered;
        var selected = new Dictionary<long, DiagnosticSample>();
        void Add(DiagnosticSample? sample) { if (sample is not null) selected[sample.Sequence] = sample; }
        Add(ordered[0]);
        Add(ordered[^1]);
        if (maxPoints == 4)
        {
            Add(ordered.Where(s => IsValid(s.Value)).MinBy(s => s!.Value));
            Add(ordered.Where(s => IsValid(s.Value)).MaxBy(s => s!.Value));
            return selected.Values.OrderBy(s => s.CapturedAtUtc).ThenBy(s => s.Sequence).ToArray();
        }
        var buckets = Math.Max(1, (maxPoints - 2) / 3);
        for (var bucket = 0; bucket < buckets; bucket++)
        {
            var start = (int)((long)bucket * ordered.Length / buckets);
            var end = (int)((long)(bucket + 1) * ordered.Length / buckets);
            if (end <= start) continue;
            var items = ordered[start..end];
            Add(items.Where(s => IsValid(s.Value)).MinBy(s => s!.Value));
            Add(items.Where(s => IsValid(s.Value)).MaxBy(s => s!.Value));
            Add(items.FirstOrDefault(s => !IsValid(s.Value)));
        }
        return selected.Values.OrderBy(s => s.CapturedAtUtc).ThenBy(s => s.Sequence).ToArray();
    }

    private static bool IsValid(double? value) => value is { } number && double.IsFinite(number);
}

public sealed class DiagnosticChart : FrameworkElement
{
    private DiagnosticSample[] _samples = [];
    private DiagnosticSample[] _drawn = [];
    private Rect _plot;
    private double _minimum;
    private double _maximum;
    private DateTimeOffset _start;
    private DateTimeOffset _end;

    public int OriginalPointCount => _samples.Length;
    public int DrawnPointCount => _drawn.Length;
    public int AvailableValueCount => _samples.Count(s => s.Value is { } value && double.IsFinite(value));
    public string Unit { get; private set; } = "";
    public string SourceSummary => string.Join(" • ", _samples.Select(s => s.Source).Where(s => !string.IsNullOrWhiteSpace(s)).Distinct().Take(3));
    public string QualitySummary => string.Join(" • ", _samples.GroupBy(s => s.Quality).Select(g => $"{DiagnosticDisplay.Quality(g.Key)}: {g.Count()}"));

    public void SetSamples(IEnumerable<DiagnosticSample> samples, int maxPoints = 600)
    {
        _samples = samples.OrderBy(s => s.CapturedAtUtc).ThenBy(s => s.Sequence).ToArray();
        Unit = _samples.Select(s => s.Unit).FirstOrDefault(u => !string.IsNullOrWhiteSpace(u)) ?? "";
        _drawn = MetricDownsampler.Downsample(_samples, Math.Max(4, maxPoints));
        ToolTip = null;
        InvalidateVisual();
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        base.OnRender(drawingContext);
        var width = ActualWidth;
        var height = ActualHeight;
        if (width < 160 || height < 120) return;
        var culture = CultureInfo.GetCultureInfo("pt-BR");
        var foreground = (Brush)Application.Current.FindResource("TextBrush");
        var muted = (Brush)Application.Current.FindResource("MutedBrush");
        var border = (Brush)Application.Current.FindResource("BorderBrush");
        var typeface = new Typeface("Segoe UI");
        void Label(string text, double x, double y, double size = 12, Brush? brush = null)
        {
            var formatted = new FormattedText(text, culture, FlowDirection.LeftToRight, typeface, size, brush ?? muted, VisualTreeHelper.GetDpi(this).PixelsPerDip);
            drawingContext.DrawText(formatted, new Point(x, y));
        }
        var valid = _drawn.Where(s => s.Value is { } value && double.IsFinite(value)).ToArray();
        if (valid.Length == 0)
        {
            Label(_samples.Length == 0 ? "Sem amostras para esta métrica." : "Nenhum valor disponível. Ausências e erros não são convertidos em zero.", 16, 16, 14, foreground);
            return;
        }
        _minimum = valid.Min(s => s.Value!.Value);
        _maximum = valid.Max(s => s.Value!.Value);
        if (_minimum == _maximum) { _minimum -= 1; _maximum += 1; }
        var margin = (_maximum - _minimum) * 0.08;
        _minimum -= margin;
        _maximum += margin;
        _start = _drawn.Min(s => s.CapturedAtUtc);
        _end = _drawn.Max(s => s.CapturedAtUtc);
        _plot = new Rect(76, 22, Math.Max(10, width - 96), Math.Max(10, height - 78));
        for (var line = 0; line <= 4; line++)
        {
            var y = _plot.Top + _plot.Height * line / 4;
            drawingContext.DrawLine(new Pen(border, 0.7), new Point(_plot.Left, y), new Point(_plot.Right, y));
            var value = _maximum - (_maximum - _minimum) * line / 4;
            Label($"{value:0.##} {Unit}", 4, y - 8);
        }
        drawingContext.DrawRectangle(null, new Pen(border, 1), _plot);
        Label(_start.ToLocalTime().ToString("HH:mm:ss", culture), _plot.Left, _plot.Bottom + 9);
        var endText = _end.ToLocalTime().ToString("HH:mm:ss", culture);
        var endFormatted = new FormattedText(endText, culture, FlowDirection.LeftToRight, typeface, 12, muted, VisualTreeHelper.GetDpi(this).PixelsPerDip);
        Label(endText, Math.Max(_plot.Left, _plot.Right - endFormatted.Width), _plot.Bottom + 9);
        var pen = new Pen((Brush)Application.Current.FindResource("AccentBrush"), 2);
        List<Point>? segment = null;
        foreach (var sample in _drawn)
        {
            if (sample.Value is not { } value || !double.IsFinite(value))
            {
                if (segment is { Count: 1 }) drawingContext.DrawEllipse(null, pen, segment[0], 2.5, 2.5);
                segment = null;
                continue;
            }
            var x = _plot.Left + (_end == _start ? 0 : (sample.CapturedAtUtc - _start).TotalMilliseconds / (_end - _start).TotalMilliseconds * _plot.Width);
            var y = _plot.Bottom - (value - _minimum) / (_maximum - _minimum) * _plot.Height;
            segment ??= [];
            segment.Add(new Point(x, y));
            if (segment.Count > 1)
            {
                for (var i = 1; i < segment.Count; i++) drawingContext.DrawLine(pen, segment[i - 1], segment[i]);
                segment = [segment[^1]];
            }
        }
        if (segment is { Count: 1 }) drawingContext.DrawEllipse(null, pen, segment[0], 2.5, 2.5);
        Label($"Eixo Y: {Unit} • {_drawn.Length}/{_samples.Length} pontos (picos preservados)", _plot.Left, 2, 12, foreground);
        var quality = QualitySummary;
        if (quality.Length > 0) Label(quality, _plot.Left, height - 20);
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drawn.Length == 0 || !_plot.Contains(e.GetPosition(this))) { ToolTip = null; return; }
        var position = e.GetPosition(this);
        var nearest = _drawn.Where(s => s.Value is { } value && double.IsFinite(value)).MinBy(s =>
        {
            var x = _plot.Left + (_end == _start ? 0 : (s.CapturedAtUtc - _start).TotalMilliseconds / (_end - _start).TotalMilliseconds * _plot.Width);
            return Math.Abs(x - position.X);
        });
        if (nearest is null) { ToolTip = null; return; }
        ToolTip = $"{nearest.CapturedAtUtc.ToLocalTime():dd/MM/yyyy HH:mm:ss.fff}\n{nearest.ValueLabel}\nFonte: {nearest.Source}\nSensor: {nearest.SensorId}\nQualidade: {nearest.QualityLabel}\nEnergia: {nearest.PowerSource}\nEvidência: {nearest.EvidenceId}";
    }
}
