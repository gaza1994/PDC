using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;

namespace Pdc.App.Views.Kit;

using Row = Dictionary<string, string>;

public sealed record RowInfo(string Title, string? Sub = null, string? Glyph = null, string? Note = null, bool Muted = false, string GlyphBrush = "PdcAccentBrush");

public sealed record RowAction(string Label, Func<Row, Task<bool>> Act, Func<Row, bool>? When = null, bool Danger = false);

/// <summary>
/// A list of API rows with optional Add, Edit, Delete and custom actions. Everything that
/// changes something reloads the list afterwards.
/// </summary>
public sealed class ListSection
{
    public required string Title { get; init; }
    public string? Intro { get; init; }
    public string Empty { get; init; } = "Nothing here yet.";
    public required Func<Task<IReadOnlyList<Row>>> Load { get; init; }
    public required Func<Row, RowInfo> Describe { get; init; }

    public string? AddLabel { get; init; }
    /// <summary>Fields for the add/edit form; given the row when editing, null when adding.</summary>
    public Func<Row?, IReadOnlyList<Field>>? Fields { get; init; }
    public Func<Dictionary<string, string?>, Task>? Create { get; init; }
    public Func<Row, Dictionary<string, string?>, Task>? Update { get; init; }
    /// <summary>Loads the full record before editing (list endpoints often return a summary).</summary>
    public Func<Row, Task<Row>>? LoadForEdit { get; init; }
    public Func<Row, Task>? Delete { get; init; }
    public Func<Row, string>? DeleteWarning { get; init; }
    public Func<Row, bool>? CanEdit { get; init; }
    public Func<Row, bool>? CanDelete { get; init; }
    public List<RowAction> Actions { get; init; } = [];
    public List<(string Label, Func<Task<bool>> Act)> HeaderActions { get; init; } = [];
    public Func<IReadOnlyList<Row>, string?>? Banner { get; init; }
    public Func<Dictionary<string, string?>, string?>? Validate { get; init; }

    private readonly StackPanel _rows = new() { Spacing = 6 };
    private XamlRoot? _root;

    public FrameworkElement Build()
    {
        var panel = new StackPanel { Spacing = 10 };
        var head = new Grid();
        head.Children.Add(new TextBlock { Text = Title.ToUpperInvariant(), Style = Ui.Style("PdcCaps"), VerticalAlignment = VerticalAlignment.Center });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var (label, act) in HeaderActions)
            buttons.Children.Add(Ui.Button(label, async () => { if (await act()) await ReloadAsync(); }));
        if (AddLabel is not null && Fields is not null && Create is not null)
            buttons.Children.Add(Ui.Button("+ " + AddLabel, AddAsync, primary: true));
        buttons.Children.Add(Ui.Button("↻", ReloadAsync, tip: "Refresh"));
        head.Children.Add(buttons);
        panel.Children.Add(head);
        if (Intro is not null) panel.Children.Add(Ui.Label(Intro, 12));
        panel.Children.Add(_rows);
        panel.Loaded += async (_, _) => { _root = panel.XamlRoot; await ReloadAsync(); };
        return panel;
    }

    public async Task ReloadAsync()
    {
        _rows.Children.Clear();
        _rows.Children.Add(Ui.Ring());
        IReadOnlyList<Row> rows;
        try { rows = await Load(); }
        catch (Exception ex)
        {
            _rows.Children.Clear();
            _rows.Children.Add(Ui.Label(ex.Message));
            return;
        }
        _rows.Children.Clear();
        if (Banner?.Invoke(rows) is { } b) _rows.Children.Add(Ui.Banner(b));
        if (rows.Count == 0) _rows.Children.Add(Ui.Label(Empty));
        foreach (var r in rows)
        {
            var info = Describe(r);
            var acts = new List<FrameworkElement>();
            foreach (var a in Actions.Where(a => a.When?.Invoke(r) ?? true))
                acts.Add(Ui.Button(a.Label, async () => { if (await a.Act(r)) await ReloadAsync(); }, danger: a.Danger));
            if (Fields is not null && Update is not null && (CanEdit?.Invoke(r) ?? true))
                acts.Add(Ui.Button("Edit", () => EditAsync(r)));
            if (Delete is not null && (CanDelete?.Invoke(r) ?? true))
                acts.Add(Ui.Button("Delete", () => DeleteAsync(r, info), danger: true));
            _rows.Children.Add(Ui.Row(info.Glyph, info.Title, info.Sub, acts, info.Note, info.Muted, info.GlyphBrush));
        }
    }

    private async Task AddAsync()
    {
        if (_root is null) return;
        var form = await Form.ShowAsync(_root, $"Add {AddLabel!.ToLowerInvariant()}", Fields!(null), null, "Add", validate: Validate);
        if (form is null) return;
        try { await Create!(form); Ui.State.Info(Title, "Added"); }
        catch (Exception ex) { Ui.State.Error(Title, ex.Message); return; }
        await ReloadAsync();
    }

    private async Task EditAsync(Row r)
    {
        if (_root is null) return;
        var full = r;
        if (LoadForEdit is not null)
        {
            try { full = await LoadForEdit(r); }
            catch (Exception ex) { Ui.State.Error(Title, ex.Message); return; }
        }
        var form = await Form.ShowAsync(_root, $"Edit {Describe(r).Title}", Fields!(full), full, validate: Validate);
        if (form is null) return;
        if (form.Count == 0) { Ui.State.Info(Title, "Nothing changed"); return; }
        if (full.TryGetValue("digest", out var digest) && digest.Length > 0) form["digest"] = digest;
        try { await Update!(full, form); Ui.State.Info(Title, "Saved"); }
        catch (Exception ex) { Ui.State.Error(Title, ex.Message); return; }
        await ReloadAsync();
    }

    private async Task DeleteAsync(Row r, RowInfo info)
    {
        if (_root is null) return;
        var warn = DeleteWarning?.Invoke(r) ?? "This can't be undone.";
        if (!await Dialogs.ConfirmAsync(_root, $"Delete {info.Title}?", warn, "Delete", destructive: true)) return;
        try { await Delete!(r); Ui.State.Info(Title, "Deleted"); }
        catch (Exception ex) { Ui.State.Error(Title, ex.Message); return; }
        await ReloadAsync();
    }
}

/// <summary>Settings shown as label/value pairs with an Edit button that opens a form.</summary>
public sealed class ObjectSection
{
    public required string Title { get; init; }
    public string? Intro { get; init; }
    public required Func<Task<Row>> Load { get; init; }
    public required IReadOnlyList<Field> Fields { get; init; }
    public Func<Dictionary<string, string?>, Task>? Save { get; init; }
    /// <summary>How to show a value (defaults to the raw value, "–" when empty).</summary>
    public Func<Field, Row, string>? Show { get; init; }
    public List<(string Label, Func<Task<bool>> Act)> Actions { get; init; } = [];

    private readonly StackPanel _body = new() { Spacing = 6 };

    public FrameworkElement Build()
    {
        var panel = new StackPanel { Spacing = 10 };
        var head = new Grid();
        head.Children.Add(new TextBlock { Text = Title.ToUpperInvariant(), Style = Ui.Style("PdcCaps"), VerticalAlignment = VerticalAlignment.Center });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        foreach (var (label, act) in Actions) buttons.Children.Add(Ui.Button(label, async () => { if (await act()) await ReloadAsync(); }));
        if (Save is not null) buttons.Children.Add(Ui.Button("Edit", () => EditAsync(panel.XamlRoot), primary: true));
        head.Children.Add(buttons);
        panel.Children.Add(head);
        if (Intro is not null) panel.Children.Add(Ui.Label(Intro, 12));
        panel.Children.Add(new Border { Background = Ui.Brush("PdcBgBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(14, 10, 14, 10), Child = _body });
        panel.Loaded += async (_, _) => await ReloadAsync();
        return panel;
    }

    private Row _current = [];

    public async Task ReloadAsync()
    {
        _body.Children.Clear();
        _body.Children.Add(Ui.Ring());
        try { _current = await Load(); }
        catch (Exception ex) { _body.Children.Clear(); _body.Children.Add(Ui.Label(ex.Message)); return; }
        _body.Children.Clear();
        foreach (var f in Fields.Where(f => f.Kind != FieldKind.Password))
        {
            if (f.ShowIf is { } c && !c.Values.Contains(_current.GetValueOrDefault(c.Key, ""))) continue;
            var g = new Grid { ColumnSpacing = 12 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.Children.Add(Ui.Label(f.Label));
            var raw = _current.GetValueOrDefault(f.Key, "");
            var text = Show?.Invoke(f, _current) ?? (f.Kind == FieldKind.Bool
                ? (raw.Length == 0 ? (f.Default is "1" or "true" ? "Yes (default)" : "No (default)") : raw == f.TrueValue || raw is "1" or "true" ? "Yes" : "No")
                : f.Options?.FirstOrDefault(o => o.Value == raw).Label ?? (raw.Length > 0 ? (f.Decode?.Invoke(raw) ?? raw) : f.Default is { } d ? $"{d} (default)" : "–"));
            var val = Ui.Mono(text);
            Grid.SetColumn(val, 1);
            g.Children.Add(val);
            _body.Children.Add(g);
        }
    }

    private async Task EditAsync(XamlRoot root)
    {
        var form = await Form.ShowAsync(root, $"Edit {Title.ToLowerInvariant()}", Fields, _current);
        if (form is null) return;
        if (form.Count == 0) { Ui.State.Info(Title, "Nothing changed"); return; }
        if (_current.TryGetValue("digest", out var digest) && digest.Length > 0) form["digest"] = digest;
        try { await Save!(form); Ui.State.Info(Title, "Saved"); }
        catch (Exception ex) { Ui.State.Error(Title, ex.Message); return; }
        await ReloadAsync();
    }
}

/// <summary>A scrolling, filterable block of text lines (logs, reports).</summary>
public sealed class TextSection
{
    public required string Title { get; init; }
    public required Func<Task<IReadOnlyList<string>>> Load { get; init; }
    public string? Intro { get; init; }
    public bool Tail { get; init; } = true;

    public FrameworkElement Build()
    {
        var panel = new StackPanel { Spacing = 10 };
        var filter = new TextBox { PlaceholderText = "Filter", MinWidth = 220 };
        // Padding: WinUI's scrollbars sit on top of the content, so leave room for them.
        var text = new TextBlock { Style = Ui.Style("PdcMono"), FontSize = 12, IsTextSelectionEnabled = true, TextWrapping = TextWrapping.NoWrap, Padding = new Thickness(0, 0, 18, 18) };
        var scroll = new ScrollViewer { Content = text, Height = 460, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollMode = ScrollMode.Auto };
        IReadOnlyList<string> lines = [];
        IReadOnlyList<string> Shown()
        {
            var q = filter.Text.Trim();
            return q.Length == 0 ? lines : lines.Where(l => l.Contains(q, StringComparison.OrdinalIgnoreCase)).ToList();
        }
        void Render()
        {
            var shown = Shown();
            text.Text = shown.Count == 0 ? "(nothing)" : string.Join("\n", shown);
            if (Tail) scroll.DispatcherQueue.TryEnqueue(() => scroll.ChangeView(null, scroll.ScrollableHeight, null, true));
        }
        async Task Reload()
        {
            text.Text = "Loading…";
            try { lines = await Load(); }
            catch (Exception ex) { lines = [ex.Message]; }
            Render();
        }
        filter.TextChanged += (_, _) => Render();
        var head = new Grid();
        head.Children.Add(new TextBlock { Text = Title.ToUpperInvariant(), Style = Ui.Style("PdcCaps"), VerticalAlignment = VerticalAlignment.Center });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, HorizontalAlignment = HorizontalAlignment.Right };
        buttons.Children.Add(filter);
        buttons.Children.Add(Copying.Button(() => string.Join("\n", Shown()), "Copies the log, or only the lines that match the filter"));
        buttons.Children.Add(Ui.Button("↻", Reload, tip: "Refresh"));
        head.Children.Add(buttons);
        panel.Children.Add(head);
        if (Intro is not null) panel.Children.Add(Ui.Label(Intro, 12));
        panel.Children.Add(new Border { Background = Ui.Brush("PdcBgBrush"), CornerRadius = new CornerRadius(8), Padding = new Thickness(12), Child = scroll });
        panel.Loaded += async (_, _) => await Reload();
        return panel;
    }
}

/// <summary>Stacks several sections vertically.</summary>
public static class Stack
{
    public static FrameworkElement Of(params FrameworkElement[] parts)
    {
        var sp = new StackPanel { Spacing = 22 };
        foreach (var p in parts) sp.Children.Add(p);
        return sp;
    }
}
