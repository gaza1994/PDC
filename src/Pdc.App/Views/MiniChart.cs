using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace Pdc.App.Views;

/// <summary>
/// A small line chart drawn in code (no chart library): a title, the latest value, and one or two
/// series as lines with a soft fill under the first. Gaps (NaN) break the line. With
/// <see cref="Hover"/>, pointing at the chart shows a guide line and the values at that time.
/// </summary>
public sealed class MiniChart : Grid
{
    private readonly TextBlock _title = new() { FontSize = 12, TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap };
    private readonly TextBlock _value = new() { HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(10, 0, 0, 0), TextWrapping = TextWrapping.NoWrap };
    private readonly Canvas _canvas = new() { Height = 64, Margin = new Thickness(0, 6, 0, 0) };
    private IReadOnlyList<double>[] _series = [];
    private Brush[] _brushes = [];
    private double? _max;

    // Hover readout
    private IReadOnlyList<DateTime>? _times;
    private (string Name, Func<double, string> Format)[] _hoverSeries = [];
    private readonly List<UIElement> _overlay = [];
    private int _hoverIndex = -1;

    public MiniChart()
    {
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        // Title on the left gives way (shortened with …) so the live figures on the right never overlap it.
        ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        SetColumn(_value, 1);
        SetColumnSpan(_canvas, 2);
        _title.Style = (Style)Application.Current.Resources["PdcLabel"];
        _value.Style = (Style)Application.Current.Resources["PdcMono"];
        Children.Add(_title);
        Children.Add(_value);
        SetRow(_canvas, 1);
        Children.Add(_canvas);
        _canvas.SizeChanged += (_, _) => Draw();
        // A background (even see-through) makes the whole canvas answer to the pointer, not just the lines.
        _canvas.Background = (Brush)Application.Current.Resources["PdcClearBrush"];
        _canvas.PointerMoved += (_, e) => ShowHover(e.GetCurrentPoint(_canvas).Position.X);
        _canvas.PointerExited += (_, _) => ClearHover();
        _canvas.PointerCanceled += (_, _) => ClearHover();
    }

    /// <summary>
    /// Turns on the hover readout: the time of each point, and a name and formatter per series
    /// (same order as in <see cref="Set"/>).
    /// </summary>
    public MiniChart Hover(IReadOnlyList<DateTime> times, params (string Name, Func<double, string> Format)[] series)
    {
        _times = times;
        _hoverSeries = series;
        return this;
    }

    private void ClearHover()
    {
        foreach (var e in _overlay) _canvas.Children.Remove(e);
        _overlay.Clear();
        _hoverIndex = -1;
    }

    private void ShowHover(double x)
    {
        var count = _series.Length == 0 ? 0 : _series.Max(v => v.Count);
        double w = _canvas.ActualWidth, h = _canvas.Height;
        if (count < 2 || w <= 0) return;
        var step = w / (count - 1);
        var i = (int)Math.Clamp(Math.Round(x / step), 0, count - 1);
        if (i == _hoverIndex) return;
        ClearHover();
        _hoverIndex = i;
        var top = Top();
        var px = i * step;
        var res = Application.Current.Resources;

        void Add(UIElement e) { _overlay.Add(e); _canvas.Children.Add(e); }
        Add(new Line { X1 = px, X2 = px, Y1 = 0, Y2 = h, Stroke = (Brush)res["PdcTextSecondaryBrush"], StrokeThickness = 1, Opacity = 0.6, StrokeDashArray = [3, 3] });

        var lines = new StackPanel { Spacing = 2 };
        if (_times is { } t && i < t.Count)
        {
            var when = t[i];
            lines.Children.Add(new TextBlock
            {
                Text = when.Date == DateTime.Today ? when.ToString("HH:mm") : when.ToString("ddd d MMM, HH:mm"),
                FontSize = 11, Foreground = (Brush)res["PdcTextSecondaryBrush"],
            });
        }
        for (var si = 0; si < _series.Length; si++)
        {
            var values = _series[si];
            var v = i < values.Count ? values[i] : double.NaN;
            if (!double.IsNaN(v))
            {
                var dot = new Ellipse { Width = 7, Height = 7, Fill = _brushes[si], Stroke = (Brush)res["PdcBgBrush"], StrokeThickness = 1.5 };
                Canvas.SetLeft(dot, px - 3.5);
                Canvas.SetTop(dot, Y(v, top, h) - 3.5);
                Add(dot);
            }
            var (name, format) = si < _hoverSeries.Length ? _hoverSeries[si] : ("", (Func<double, string>)(d => d.ToString("0.##")));
            var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
            row.Children.Add(new Rectangle { Width = 8, Height = 8, RadiusX = 2, RadiusY = 2, Fill = _brushes[si], VerticalAlignment = VerticalAlignment.Center });
            row.Children.Add(new TextBlock
            {
                Text = (name.Length > 0 ? name + "  " : "") + (double.IsNaN(v) ? "–" : format(v)),
                FontSize = 12, FontFamily = (FontFamily)res["PdcMonoFont"],
            });
            lines.Children.Add(row);
        }

        var card = new Border
        {
            Child = lines, Padding = new Thickness(8, 5, 8, 6), CornerRadius = new CornerRadius(6),
            Background = new SolidColorBrush(Microsoft.UI.ColorHelper.FromArgb(0xF2, 0x14, 0x14, 0x14)),
            BorderBrush = (Brush)res["PdcBorderBrush"], BorderThickness = new Thickness(1),
            IsHitTestVisible = false,
        };
        card.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
        var cw = card.DesiredSize.Width;
        // Beside the guide line, flipping to the left near the right edge; above the chart if it's taller.
        Canvas.SetLeft(card, px + 10 + cw > w ? Math.Max(0, px - 10 - cw) : px + 10);
        Canvas.SetTop(card, Math.Min(0, h - card.DesiredSize.Height));
        Add(card);
    }

    private double Top()
    {
        var top = _max ?? _series.SelectMany(s => s).Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Max();
        return top <= 0 ? 1 : top;
    }

    private static double Y(double v, double top, double h) => h - Math.Clamp(v / top, 0, 1) * (h - 2) - 1;

    public string Title { get => _title.Text; set { _title.Text = value; ToolTipService.SetToolTip(_title, value); } }

    /// <summary>Series share one scale: max (e.g. 100 for %) or the largest value seen.</summary>
    public void Set(string valueText, double? max, (IReadOnlyList<double> Values, string Brush)[] series)
    {
        _value.Text = valueText;
        _max = max;
        _series = series.Select(s => s.Values).ToArray();
        _brushes = series.Select(s => (Brush)Application.Current.Resources[s.Brush]).ToArray();
        Draw();
    }

    private void Draw()
    {
        _canvas.Children.Clear();
        _overlay.Clear();
        _hoverIndex = -1;
        double w = _canvas.ActualWidth, h = _canvas.Height;
        var track = (Brush)Application.Current.Resources["PdcTrackBrush"];
        _canvas.Children.Add(new Line { X1 = 0, X2 = w, Y1 = h - 0.5, Y2 = h - 0.5, Stroke = track, StrokeThickness = 1 });
        if (w <= 0 || _series.Length == 0) return;

        var top = Top();
        for (var si = _series.Length - 1; si >= 0; si--)
        {
            var values = _series[si];
            if (values.Count < 2) continue;
            var step = w / (values.Count - 1);
            // One polyline per unbroken run, so gaps show as gaps.
            var run = new List<Point>();
            void Flush()
            {
                if (run.Count >= 2)
                {
                    var line = new Polyline { Stroke = _brushes[si], StrokeThickness = 1.5, StrokeLineJoin = PenLineJoin.Round };
                    foreach (var p in run) line.Points.Add(p);
                    if (si == 0)
                    {
                        var fill = new Polygon { Fill = _brushes[si], Opacity = 0.15 };
                        foreach (var p in run) fill.Points.Add(p);
                        fill.Points.Add(new Point(run[^1].X, h));
                        fill.Points.Add(new Point(run[0].X, h));
                        _canvas.Children.Add(fill);
                    }
                    _canvas.Children.Add(line);
                }
                run.Clear();
            }
            for (var i = 0; i < values.Count; i++)
            {
                var v = values[i];
                if (double.IsNaN(v)) { Flush(); continue; }
                run.Add(new Point(i * step, Y(v, top, h)));
            }
            Flush();
        }
    }
}
