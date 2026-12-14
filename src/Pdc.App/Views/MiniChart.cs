using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Shapes;
using Windows.Foundation;

namespace Pdc.App.Views;

/// <summary>
/// A small line chart drawn in code (no chart library): a title, the latest value, and one or two
/// series as lines with a soft fill under the first. Gaps (NaN) break the line.
/// </summary>
public sealed class MiniChart : Grid
{
    private readonly TextBlock _title = new() { FontSize = 12 };
    private readonly TextBlock _value = new() { HorizontalAlignment = HorizontalAlignment.Right };
    private readonly Canvas _canvas = new() { Height = 64, Margin = new Thickness(0, 6, 0, 0) };
    private IReadOnlyList<double>[] _series = [];
    private Brush[] _brushes = [];
    private double? _max;

    public MiniChart()
    {
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        _title.Style = (Style)Application.Current.Resources["PdcLabel"];
        _value.Style = (Style)Application.Current.Resources["PdcMono"];
        Children.Add(_title);
        Children.Add(_value);
        SetRow(_canvas, 1);
        Children.Add(_canvas);
        _canvas.SizeChanged += (_, _) => Draw();
    }

    public string Title { get => _title.Text; set => _title.Text = value; }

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
        double w = _canvas.ActualWidth, h = _canvas.Height;
        var track = (Brush)Application.Current.Resources["PdcTrackBrush"];
        _canvas.Children.Add(new Line { X1 = 0, X2 = w, Y1 = h - 0.5, Y2 = h - 0.5, Stroke = track, StrokeThickness = 1 });
        if (w <= 0 || _series.Length == 0) return;

        var top = _max ?? _series.SelectMany(s => s).Where(v => !double.IsNaN(v)).DefaultIfEmpty(0).Max();
        if (top <= 0) top = 1;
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
                run.Add(new Point(i * step, h - Math.Clamp(v / top, 0, 1) * (h - 2) - 1));
            }
            Flush();
        }
    }
}
