using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Mcp;

namespace Pdc.App.Views;

/// <summary>
/// One request, with everything it will do. What PDC wrote and what the AI wrote never look the same.
/// It redraws itself when the request moves on, and keeps a half-typed reason while it does.
/// </summary>
internal sealed class RequestCard
{
    private readonly McpEntry _e;
    private readonly Border _root = new() { CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), Padding = new Thickness(16, 14, 16, 14) };
    private string _signature = "";
    private TextBlock? _left;
    private bool _rejecting;
    private readonly Dictionary<int, OutputBox> _boxes = [];
    private int _printed = -1;
    private EntryState? _drawn;

    /// <summary>When cards last moved. A click just after that was meant for whatever was there before.</summary>
    public static long Moved;
    private static bool JustMoved => Environment.TickCount64 - Moved < 700;
    private readonly TextBox _reason = new() { PlaceholderText = "Why not, or what instead? The AI gets this. You can leave it empty.", MaxLength = 400 };

    public FrameworkElement View => _root;

    public RequestCard(McpEntry e)
    {
        _e = e;
        _root.Background = Ui.Brush("PdcSurfaceBrush");
        Update();
    }

    private static McpHost Host => AppState.Current.Mcp.Host;

    public static string Word(StepKind k) => k switch
    {
        StepKind.Look => "Read", StepKind.Create => "Create", StepKind.Start => "Start", StepKind.Change => "Change", StepKind.Stop => "Stop", StepKind.Delete => "Delete", _ => "Run",
    };

    private static SolidColorBrush Rgb(uint c) => new(ColorHelper.FromArgb(255, (byte)(c >> 16), (byte)(c >> 8), (byte)c));

    public static Border Tag(StepKind k, string? word = null)
    {
        var (back, fore) = k switch
        {
            StepKind.Create or StepKind.Start => (0x1F3A2Cu, 0x7FD8A8u), StepKind.Change or StepKind.Stop => (0x3D3218u, 0xF0C77Au),
            StepKind.Delete => (0x472422u, 0xFFB4ACu), StepKind.Run => (0x1B2B3Bu, 0x8CC6FFu), _ => (0x303030u, 0xB6BCC5u),
        };
        return new Border
        {
            Background = Rgb(back), CornerRadius = new CornerRadius(4), Padding = new Thickness(8, 3, 8, 3), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = (word ?? Word(k)).ToUpperInvariant(), FontSize = 11, FontWeight = FontWeights.Bold, CharacterSpacing = 50, Foreground = Rgb(fore) },
        };
    }

    /// <summary>The title. A job's comes from the AI, so it's in quotes.</summary>
    public static string TitleOf(McpEntry e) => e.Steps.Count > 1 ? $"Job with {e.Steps.Count} steps: “{e.Title}”" : e.Title;

    private int MinutesLeft => Math.Max(0, (int)Math.Ceiling((Host.LivesFor - (DateTimeOffset.UtcNow - e_At)).TotalMinutes));
    private DateTimeOffset e_At => _e.At;
    private string TimeLeft => $"Ends by itself in {MinutesLeft} min";

    public void Update()
    {
        var sig = $"{_e.State}|{_e.StepsDone}|{_e.Doing}|{_e.Checking}|{_e.ChangedSince}|{_rejecting}|{McpHost.Signature(_e.Steps)}";
        if (sig == _signature)
        {
            // Drawing it all again each minute would take the focus from someone typing a reason.
            if (_left is not null) _left.Text = TimeLeft;
            // More was printed: only its box changes, so a scroll or a selection elsewhere stays.
            if (_e.PrintedTimes != _printed && Enumerable.Range(0, _e.Steps.Count).All(i => !HasOutput(_e, i) || _boxes.ContainsKey(i))) { Print(); return; }
            if (_e.PrintedTimes == _printed) return;
        }
        _signature = sig;
        _left = null;
        if (_drawn != _e.State || _e.ChangedSince) Moved = Environment.TickCount64;
        _drawn = _e.State;
        // The box is used again, so it has to be let go of first.
        if (_reason.Parent is Panel p) p.Children.Remove(_reason);
        foreach (var b in _boxes.Values) if (b.View.Parent is Panel q) q.Children.Remove(b.View);
        _root.BorderBrush = _e.State == EntryState.Waiting ? Rgb(0x6E4517) : Ui.Brush("PdcBorderBrush");
        var body = new StackPanel { Spacing = 11 };

        var head = new Grid { ColumnSpacing = 10 };
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        head.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        head.Children.Add(Tag(_e.Kind, _e.Steps.Count > 1 ? "Job" : null));
        var title = Ui.Strong(TitleOf(_e), 15);
        title.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(title, 1);
        head.Children.Add(title);
        var who = Ui.Label($"{_e.App} · {_e.At.LocalDateTime:HH:mm} · {_e.Id}", 12);
        who.VerticalAlignment = VerticalAlignment.Center;
        ToolTipService.SetToolTip(who, $"Request {_e.Id}");
        Grid.SetColumn(who, 2);
        head.Children.Add(who);
        body.Children.Add(head);

        if (_e is { ChangedSince: true, State: EntryState.Waiting })
            body.Children.Add(Ui.Banner("Something changed since this was asked, so it wasn't done. These are the details now. Approve again if they're still right."));
        body.Children.Add(Steps(_e, i => { if (!_boxes.TryGetValue(i, out var b)) _boxes[i] = b = new OutputBox(); return b; }));
        _printed = _e.PrintedTimes;
        if (_e.Why.Length > 0) body.Children.Add(WhyBox(_e));
        body.Children.Add(Foot());
        _root.Child = body;
    }

    private static bool Now(McpEntry e, int step) => e.State == EntryState.Running && step == e.StepsDone;
    // A script gets its box straight away, so it's clear where the output will be.
    private static bool HasOutput(McpEntry e, int step) => (step < e.Printed.Count && e.Printed[step].Length > 0) || (Now(e, step) && e.Steps[step].Tool is ("run_in_vm" or "run_in_container"));

    private void Print()
    {
        _printed = _e.PrintedTimes;
        foreach (var (i, b) in _boxes) b.Set(_e.Output(i), Now(_e, i));
    }

    /// <summary>Every step with every setting, and what it printed.</summary>
    public static FrameworkElement Steps(McpEntry e, Func<int, OutputBox>? boxes = null)
    {
        var all = new StackPanel { Spacing = 14 };
        for (var i = 0; i < e.Steps.Count; i++)
        {
            var s = e.Steps[i];
            var panel = new StackPanel { Spacing = 8 };
            if (e.Steps.Count > 1)
            {
                var line = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 9 };
                var (mark, brush) = i < e.StepsDone ? ("✓", "PdcRunningBrush") : e.State == EntryState.Failed && i == e.StepsDone ? ("✕", "PdcDangerBrush") : ($"{i + 1}.", "PdcTextSecondaryBrush");
                line.Children.Add(new TextBlock { Text = mark, FontWeight = FontWeights.SemiBold, Foreground = Ui.Brush(brush), MinWidth = 16, VerticalAlignment = VerticalAlignment.Center });
                line.Children.Add(Tag(s.Kind));
                line.Children.Add(new TextBlock { Text = s.Title, FontWeight = FontWeights.SemiBold, VerticalAlignment = VerticalAlignment.Center });
                if (e.State == EntryState.Running && i == e.StepsDone) line.Children.Add(new ProgressRing { IsActive = true, Width = 14, Height = 14 });
                panel.Children.Add(line);
            }
            var rows = new StackPanel();
            foreach (var r in s.Rows)
            {
                var g = new Grid { ColumnSpacing = 12, Padding = new Thickness(0, 6, 0, 6), BorderBrush = Ui.Brush("PdcSurfaceHoverBrush"), BorderThickness = new Thickness(0, 1, 0, 0) };
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(150) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
                g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                g.Children.Add(Ui.Label(r.Label));
                var v = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true };
                if (r.Before is not null)
                {
                    v.Inlines.Add(new Run { Text = r.Before, Foreground = Ui.Brush("PdcTextSecondaryBrush"), TextDecorations = Windows.UI.Text.TextDecorations.Strikethrough });
                    v.Inlines.Add(new Run { Text = "  →  ", Foreground = Ui.Brush("PdcTextSecondaryBrush") });
                }
                v.Inlines.Add(new Run { Text = r.Value });
                Grid.SetColumn(v, 1);
                g.Children.Add(v);
                if (r.Chosen)
                {
                    var chip = new Border { BorderBrush = Ui.Brush("TextControlBorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(4), Padding = new Thickness(5, 1, 5, 1), VerticalAlignment = VerticalAlignment.Top, Child = Ui.Label("chosen by PDC", 11) };
                    Grid.SetColumn(chip, 2);
                    g.Children.Add(chip);
                }
                rows.Children.Add(g);
            }
            if (s.Rows.Count > 0) panel.Children.Add(rows);
            foreach (var t in s.Texts)
            {
                var lines = t.Text.Count(c => c == '\n') + 1;
                var text = new TextBlock { Text = t.Text, FontFamily = (FontFamily)Application.Current.Resources["PdcMonoFont"], FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, Padding = new Thickness(0, 0, 16, 0) };
                var box = new Border { Background = Ui.Brush("PdcCodeBrush"), BorderBrush = Ui.Brush("PdcBorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 10, 0, 10) };
                box.Child = lines > 40 ? new ScrollViewer { Content = text, MaxHeight = 560 } : text;
                var part = new StackPanel { Spacing = 5 };
                part.Children.Add(Ui.Label(lines > 40 ? $"{t.Label} ({lines} lines: scroll to read all of it)" : $"{t.Label}, word for word", 12));
                part.Children.Add(box);
                panel.Children.Add(part);
            }
            foreach (var w in s.Warnings)
                panel.Children.Add(new Border { Background = Rgb(0x3A2220), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8, 12, 8), Child = new TextBlock { Text = w, FontSize = 13, TextWrapping = TextWrapping.Wrap, Foreground = Rgb(0xFFB4AC) } });
            foreach (var n in s.Notes) panel.Children.Add(Ui.Label(n, 12));
            if (HasOutput(e, i))
            {
                var box = boxes?.Invoke(i) ?? new OutputBox();
                box.Set(e.Output(i), Now(e, i));
                panel.Children.Add(box.View);
            }
            if (e.Steps.Count > 1 && i > 0) all.Children.Add(new Border { Height = 1, Background = Ui.Brush("PdcBorderBrush") });
            all.Children.Add(panel);
        }
        return all;
    }

    /// <summary>The AI's words, set apart from PDC's.</summary>
    public static FrameworkElement WhyBox(McpEntry e)
    {
        var p = new StackPanel { Spacing = 3 };
        p.Children.Add(Ui.Label("Why, in the AI's words", 11));
        p.Children.Add(new TextBlock { Text = $"“{e.Why}”", FontSize = 13, FontStyle = Windows.UI.Text.FontStyle.Italic, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        return new Border { BorderBrush = Ui.Brush("TextControlBorderBrush"), BorderThickness = new Thickness(3, 0, 0, 0), Padding = new Thickness(12, 2, 0, 2), Child = p };
    }

    private FrameworkElement Foot()
    {
        var row = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        if (_e.State == EntryState.Waiting && _rejecting)
        {
            var back = new StackPanel { Spacing = 8 };
            back.Children.Add(_reason);
            row.Children.Add(Click("Reject", () => { Host.Reject(_e, Ui.Lines(_reason.Text)); }, danger: true));
            row.Children.Add(Click("Back", () => { _rejecting = false; Update(); }));
            back.Children.Add(row);
            return back;
        }
        if (_e.State == EntryState.Waiting)
        {
            if (_e.Checking) { row.Children.Add(new ProgressRing { IsActive = true, Width = 18, Height = 18 }); row.Children.Add(Ui.Label("Checking that nothing has changed…")); return row; }
            var seen = McpHost.Signature(_e.Steps);
            var delete = _e.Steps.Any(s => s.Kind == StepKind.Delete);
            var word = _e.Steps.Count > 1 ? $"Approve all {_e.Steps.Count} steps" : _e.Kind switch { StepKind.Delete => "Approve and delete", StepKind.Run => "Approve and run", _ => "Approve" };
            var yes = Click(word, async () => { if (!JustMoved) await Host.ApproveAsync(_e, seen); }, primary: !delete);
            if (delete) { yes.Background = Rgb(0x7A2E29); yes.Foreground = Rgb(0xFFFFFF); }
            row.Children.Add(yes);
            row.Children.Add(Click("Reject…", () => { _rejecting = true; Update(); _reason.Focus(FocusState.Programmatic); }));
            var left = _left = Ui.Label(TimeLeft, 12);
            left.VerticalAlignment = VerticalAlignment.Center;
            left.Margin = new Thickness(6, 0, 0, 0);
            row.Children.Add(left);
            return row;
        }
        if (_e.State == EntryState.Running)
        {
            row.Children.Add(new ProgressRing { IsActive = true, Width = 18, Height = 18 });
            row.Children.Add(Ui.Label(_e.Doing.Length > 0 ? _e.Doing + "…" : "Working on it…"));
            return row;
        }
        var end = new StackPanel { Spacing = 4 };
        var (state, brush) = Ending(_e);
        end.Children.Add(new TextBlock { Text = state, FontWeight = FontWeights.SemiBold, Foreground = Ui.Brush(brush) });
        if (_e.Outcome.Length > 0) end.Children.Add(new TextBlock { Text = _e.Outcome, FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        return end;
    }

    public static (string Text, string Brush) Ending(McpEntry e) => e.State switch
    {
        EntryState.Done => ("Done", "PdcRunningBrush"), EntryState.Failed => ("Failed", "PdcDangerBrush"), EntryState.Rejected => ("Rejected", "PdcDangerBrush"),
        EntryState.Expired => ("Not answered", "PdcTextSecondaryBrush"), EntryState.Cancelled => ("Taken back", "PdcTextSecondaryBrush"), EntryState.Running => ("Working on it", "PdcBusyBrush"),
        EntryState.Waiting => ("Waiting", "PdcAccentTextBrush"), _ => ("Allowed", "PdcTextSecondaryBrush"),
    };

    private static Button Click(string text, Action act, bool primary = false, bool danger = false)
    {
        var b = new Button { Content = text, Style = Ui.Style(primary ? "PdcPrimaryButton" : "PdcButton") };
        if (danger) b.Foreground = Ui.Brush("PdcDangerBrush");
        b.Click += (_, _) => DockerUi.Safely(act);
        return b;
    }
}
