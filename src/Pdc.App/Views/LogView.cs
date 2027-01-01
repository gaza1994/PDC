using System.Collections.Concurrent;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>
/// Live output of a container, or of all a stack's containers together. Follows the end unless you
/// scroll up or pause, and carries on by itself after a restart.
/// </summary>
internal sealed class LogView
{
    private const int Keep = 3000, Show = 800;
    private static readonly string[] Colours = ["PdcAccentTextBrush", "PdcBusyBrush", "PdcRunningBrush", "PdcLxcBrush", "PdcDangerBrush", "PdcTextBrush"];

    private readonly DockerService _docker;
    private readonly Func<string?, string> _command;
    private readonly Func<bool> _alive;
    private readonly bool _stack;
    private readonly ConcurrentQueue<DockerLogLine> _arrived = [];
    private readonly List<DockerLogLine> _lines = [];
    private readonly List<string> _names = [];
    private readonly DispatcherTimer _tick = new() { Interval = TimeSpan.FromMilliseconds(250) };
    private readonly RichTextBlock _text = new() { FontFamily = Mono, FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, Padding = new Thickness(14, 10, 24, 14) };
    private readonly ScrollViewer _scroll;
    private readonly WrapPanel _chips = new();
    private readonly TextBlock _note = Ui.Label("", 12);
    private readonly Button _pause;
    private string _search = "", _only = "";
    private bool _paused, _read;
    private int _waiting;
    private CancellationTokenSource? _stop;

    public Border View { get; }

    /// <param name="command">Follows the output, from a line's stamp or from the last few hundred lines.</param>
    /// <param name="alive">Whether something is running that could write more.</param>
    public LogView(DockerService docker, Func<string?, string> command, Func<bool> alive, bool stack, Action? terminal)
    {
        (_docker, _command, _alive, _stack) = (docker, command, alive, stack);
        _scroll = new ScrollViewer { Content = _text, Height = 480 };
        var search = new TextBox { PlaceholderText = "Search the log", Width = 220, CornerRadius = new CornerRadius(6) };
        search.TextChanged += (_, _) => { _search = search.Text.Trim(); Redraw(); };
        _pause = Ui.Button("Pause", () => { _paused = !_paused; _pause!.Content = _paused ? "Carry on" : "Pause"; if (!_paused) { _waiting = 0; Redraw(); } Note(); return Task.CompletedTask; });
        var bar = new Grid { ColumnSpacing = 12, Padding = new Thickness(14, 10, 14, 10), BorderBrush = Ui.Brush("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, 1) };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        _note.VerticalAlignment = VerticalAlignment.Center;
        bar.Children.Add(stack ? _chips : _note);
        Put(bar, 1, Buttons(stack ? _note : null, search, Copying.Button(Copied, "Copies the log, or only the lines that match your search"), _pause, terminal is null ? null : Ui.Button("Open in terminal", () => { terminal(); return Task.CompletedTask; })));
        View = new Border { Style = Ui.Style("PdcCard"), Padding = new Thickness(0), Child = Stacked(0, bar, _scroll) };
        _tick.Tick += (_, _) => DockerUi.Safely(Take);
        Note();
    }

    /// <summary>Fits the log to the page it's on.</summary>
    public void Fit(double page) => _scroll.Height = Math.Max(280, page - 330);

    public void Start()
    {
        if (_stop is not null || _docker.Session is not { } s) return;
        var ct = (_stop = new()).Token;
        _tick.Start();
        _ = Task.Run(async () =>
        {
            string? last = null;
            var seen = new HashSet<string>(); // lines at the last moment, which come again when carrying on from it
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await s.Ssh.FollowAsync(_command(last), raw =>
                    {
                        var l = DockerStacks.ParseLog(raw, _stack);
                        if (l.Stamp.Length > 0)
                        {
                            if (last is not null && string.CompareOrdinal(l.Stamp, last) < 0 && !_stack) return;
                            if (l.Stamp != last) { if (last is null || string.CompareOrdinal(l.Stamp, last) > 0) { last = l.Stamp; seen.Clear(); } }
                            if (!seen.Add(raw)) return;
                        }
                        _arrived.Enqueue(l);
                    }, ct);
                    _read = true;
                }
                catch (Exception ex) { Log.Write($"Docker: following a log failed: {ex.Message}"); }
                try { do await Task.Delay(2000, ct); while (!_alive()); } catch (OperationCanceledException) { return; }
            }
        }, CancellationToken.None);
    }

    public void Stop()
    {
        _stop?.Cancel();
        _stop = null;
        _tick.Stop();
    }

    private bool Wanted(DockerLogLine l) => (_only.Length == 0 || l.Who == _only) && (_search.Length == 0 || l.Text.Contains(_search, StringComparison.OrdinalIgnoreCase) || l.Who.Contains(_search, StringComparison.OrdinalIgnoreCase));

    private void Take()
    {
        var fresh = new List<DockerLogLine>();
        while (fresh.Count < 2000 && _arrived.TryDequeue(out var l)) fresh.Add(l);
        if (fresh.Count == 0) { Note(); return; }
        // compose prints each container's past in one go: put a first batch in order of time.
        if (_stack && _lines.Count == 0) fresh = [.. fresh.OrderBy(l => l.At ?? DateTime.MinValue)];
        _lines.AddRange(fresh);
        if (_lines.Count > Keep) _lines.RemoveRange(0, _lines.Count - Keep);
        foreach (var who in fresh.Select(l => l.Who).Where(w => w.Length > 0 && !_names.Contains(w)).Distinct().ToList()) { _names.Add(who); Chips(); }
        if (_paused) { _waiting += fresh.Count(Wanted); Note(); return; }
        var end = _scroll.VerticalOffset >= _scroll.ScrollableHeight - 40;
        foreach (var l in fresh.Where(Wanted).TakeLast(Show)) _text.Blocks.Add(Line(l));
        while (_text.Blocks.Count > Show) _text.Blocks.RemoveAt(0);
        if (end) ToEnd();
        Note();
    }

    private void Redraw()
    {
        _text.Blocks.Clear();
        foreach (var l in _lines.Where(Wanted).TakeLast(Show)) _text.Blocks.Add(Line(l));
        ToEnd();
        Note();
    }

    private void ToEnd()
    {
        _scroll.UpdateLayout();
        _scroll.ChangeView(null, _scroll.ScrollableHeight, null, true);
    }

    private void Note() => _note.Text = _paused ? (_waiting == 0 ? "Paused" : $"Paused, {_waiting} new line{(_waiting == 1 ? "" : "s")}")
        : _lines.Count == 0 ? (_read ? "It hasn't written anything yet" : "Reading…")
        : _text.Blocks.Count == 0 ? "No lines match" : _alive() ? "Live" : "Not running";

    private void Chips()
    {
        _chips.Children.Clear();
        foreach (var name in _names.Prepend(""))
        {
            var b = new Button { Content = name.Length == 0 ? "All" : name, Style = Ui.Style("PdcChip") };
            Ui.Highlight(b, _only == name);
            if (name.Length > 0 && _only != name) b.Foreground = Ui.Brush(Colour(name));
            b.Click += (_, _) => { _only = name; Chips(); Redraw(); };
            _chips.Children.Add(b);
        }
    }

    private static string When(DateTime at) => at.Date == DateTime.Today ? at.ToString("HH:mm:ss") : at.ToString("d MMM HH:mm:ss");

    /// <summary>Every line that matches, including ones too far back to be on screen.</summary>
    private string Copied() => string.Join("\n", _lines.Where(Wanted).Select(l => string.Join("  ", new[] { l.At is { } at ? When(at) : "", l.Who, l.Text }.Where(x => x.Length > 0))));

    private string Colour(string who) => Colours[Math.Max(0, _names.IndexOf(who)) % Colours.Length];

    private Paragraph Line(DockerLogLine l)
    {
        var p = new Paragraph();
        void Add(string text, string brush) => p.Inlines.Add(new Run { Text = text, Foreground = Ui.Brush(brush) });
        if (l.At is { } at) Add(When(at) + "  ", "PdcTextTertiaryBrush");
        if (l.Who.Length > 0) Add(l.Who + "  ", Colour(l.Who));
        Add(l.Text, l.Level switch { LogLevel.Error => "PdcDangerBrush", LogLevel.Warning => "PdcLxcBrush", _ => "PdcTextBrush" });
        return p;
    }
}
