using System.Globalization;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;

namespace Pdc.App.Views.Kit;

public enum FieldKind { Text, Multiline, Number, Bool, Choice, EditChoice, Password, Multi, Info }

/// <summary>
/// One form field mapped to an API parameter. The form returns only what changed (and "delete"
/// for cleared values) when editing, or every set value when creating.
/// </summary>
public sealed record Field(string Key, string Label, FieldKind Kind = FieldKind.Text)
{
    public string? Hint { get; init; }
    public string? Placeholder { get; init; }
    public string? Default { get; init; }
    public bool Required { get; init; }
    /// <summary>Only set when creating (e.g. the ID); shown read-only when editing and never sent.</summary>
    public bool CreateOnly { get; init; }
    /// <summary>Never sent when empty on edit (e.g. a password that is only changed when typed).</summary>
    public bool KeepWhenEmpty { get; init; }
    public IReadOnlyList<(string Value, string Label)>? Options { get; init; }
    public Func<Task<IReadOnlyList<(string Value, string Label)>>>? LoadOptions { get; init; }
    /// <summary>Show only when another field has one of these values.</summary>
    public (string Key, string[] Values)? ShowIf { get; init; }
    public string TrueValue { get; init; } = "1";
    public string FalseValue { get; init; } = "0";
    public string Separator { get; init; } = ",";
    /// <summary>Section header above this field.</summary>
    public string? Group { get; init; }
    public Func<string, string>? Encode { get; init; }
    public Func<string, string>? Decode { get; init; }

    public static IReadOnlyList<(string, string)> Opts(params string[] values) => values.Select(v => (v, v)).ToList();
}

public static class Form
{
    /// <summary>
    /// Shows a form. current = null creates; otherwise edits. Returns the parameters to send,
    /// or null when cancelled.
    /// </summary>
    public static async Task<Dictionary<string, string?>?> ShowAsync(XamlRoot root, string title, IEnumerable<Field> fields,
        IReadOnlyDictionary<string, string>? current = null, string? primary = null, string? intro = null, Func<Dictionary<string, string?>, string?>? validate = null)
    {
        var list = fields.ToList();
        var editing = current is not null;
        var cur = current ?? new Dictionary<string, string>();
        var panel = new StackPanel { Spacing = 12, MinWidth = 520 };
        if (intro is not null) panel.Children.Add(Ui.Label(intro));
        var inputs = new Dictionary<string, (Field F, FrameworkElement Box, FrameworkElement Wrapper)>();

        string Initial(Field f)
        {
            if (cur.TryGetValue(f.Key, out var v) && v.Length > 0) return f.Decode is null ? v : f.Decode(v);
            return editing && f.Kind != FieldKind.Bool ? "" : f.Default ?? "";
        }

        foreach (var f in list)
        {
            if (f.Group is not null) panel.Children.Add(Ui.Caps(f.Group));
            var initial = Initial(f);
            FrameworkElement box;
            switch (f.Kind)
            {
                case FieldKind.Multiline:
                    var ml = new TextBox { Header = f.Label, AcceptsReturn = true, Text = initial, TextWrapping = TextWrapping.Wrap, MinHeight = 90, MaxHeight = 260, PlaceholderText = f.Placeholder ?? "" };
                    ScrollViewer.SetVerticalScrollBarVisibility(ml, ScrollBarVisibility.Auto);
                    box = ml;
                    break;
                case FieldKind.Number:
                    box = new NumberBox
                    {
                        Header = f.Label, PlaceholderText = f.Placeholder ?? "",
                        Value = double.TryParse(initial, NumberStyles.Float, CultureInfo.InvariantCulture, out var n) ? n : double.NaN,
                        SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Hidden,
                    };
                    break;
                case FieldKind.Bool:
                    var on = cur.TryGetValue(f.Key, out var bv) && bv.Length > 0 ? bv == f.TrueValue || bv is "1" or "true" : f.Default == f.TrueValue || f.Default is "1" or "true";
                    box = new ToggleSwitch { Header = f.Label, IsOn = on };
                    break;
                case FieldKind.Choice or FieldKind.EditChoice:
                    var cb = new ComboBox { Header = f.Label, HorizontalAlignment = HorizontalAlignment.Stretch, IsEditable = f.Kind == FieldKind.EditChoice, PlaceholderText = f.Placeholder ?? "" };
                    FillChoice(cb, f.Options ?? [], initial);
                    if (f.LoadOptions is not null) _ = LoadChoiceAsync(cb, f, initial);
                    box = cb;
                    break;
                case FieldKind.Multi:
                    var chosen = initial.Split(f.Separator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
                    var wrap = new VariableSizedWrapGrid { Orientation = Orientation.Horizontal, ItemWidth = 170, ItemHeight = 34 };
                    void FillMulti(IEnumerable<(string Value, string Label)> opts)
                    {
                        wrap.Children.Clear();
                        foreach (var (v, l) in opts) wrap.Children.Add(new CheckBox { Content = l, Tag = v, IsChecked = chosen.Contains(v) });
                        foreach (var extra in chosen.Where(c => opts.All(o => o.Value != c))) wrap.Children.Add(new CheckBox { Content = extra, Tag = extra, IsChecked = true });
                    }
                    FillMulti(f.Options ?? []);
                    if (f.LoadOptions is not null) _ = Task.Run(async () => await f.LoadOptions()).ContinueWith(t =>
                    {
                        if (t.IsCompletedSuccessfully) wrap.DispatcherQueue.TryEnqueue(() => FillMulti(t.Result));
                    });
                    var mp = new StackPanel { Spacing = 4 };
                    mp.Children.Add(Ui.Label(f.Label));
                    mp.Children.Add(wrap);
                    mp.Tag = wrap;
                    box = mp;
                    break;
                case FieldKind.Password:
                    box = new PasswordBox { Header = f.Label, PlaceholderText = f.Placeholder ?? (editing ? "unchanged" : "") };
                    break;
                case FieldKind.Info:
                    var info = new StackPanel { Spacing = 2 };
                    info.Children.Add(Ui.Label(f.Label, 12));
                    info.Children.Add(Ui.Mono(initial.Length > 0 ? initial : "–"));
                    box = info;
                    break;
                default:
                    box = new TextBox { Header = f.Label, Text = initial, PlaceholderText = f.Placeholder ?? "" };
                    break;
            }
            if (editing && f.CreateOnly)
            {
                var ro = new StackPanel { Spacing = 2 };
                ro.Children.Add(Ui.Label(f.Label, 12));
                ro.Children.Add(Ui.Mono(initial.Length > 0 ? initial : "–"));
                box = ro;
            }
            FrameworkElement wrapper = box;
            if (f.Hint is not null)
            {
                var sp = new StackPanel { Spacing = 4 };
                sp.Children.Add(box);
                sp.Children.Add(Ui.Label(f.Hint, 12));
                wrapper = sp;
            }
            panel.Children.Add(wrapper);
            inputs[f.Key] = (f, box, wrapper);
        }

        string Read(Field f, FrameworkElement box) => box switch
        {
            TextBox t => Ui.Lines(t.Text).Trim(),
            PasswordBox p => p.Password,
            NumberBox n => double.IsNaN(n.Value) ? "" : n.Value.ToString(CultureInfo.InvariantCulture),
            ToggleSwitch s => s.IsOn ? f.TrueValue : f.FalseValue,
            ComboBox c => c.SelectedItem is ComboBoxItem { Tag: string tag } && (c.Text is null || c.Text == (c.SelectedItem as ComboBoxItem)?.Content as string || !c.IsEditable) ? tag : (c.Text ?? "").Trim(),
            StackPanel { Tag: VariableSizedWrapGrid w } => string.Join(f.Separator, w.Children.OfType<CheckBox>().Where(x => x.IsChecked == true).Select(x => (string)x.Tag)),
            _ => Initial(f),
        };

        void SyncVisibility()
        {
            foreach (var (f, _, wrapper) in inputs.Values)
            {
                if (f.ShowIf is not { } cond) continue;
                var other = inputs.GetValueOrDefault(cond.Key);
                var val = other.F is null ? cur.GetValueOrDefault(cond.Key, "") : Read(other.F, other.Box);
                wrapper.Visibility = cond.Values.Contains(val) ? Visibility.Visible : Visibility.Collapsed;
            }
        }
        foreach (var (_, box, _) in inputs.Values)
        {
            switch (box)
            {
                case ComboBox c: c.SelectionChanged += (_, _) => SyncVisibility(); break;
                case ToggleSwitch s: s.Toggled += (_, _) => SyncVisibility(); break;
            }
        }
        SyncVisibility();

        var error = new TextBlock { Foreground = Ui.Brush("PdcDangerBrush"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed };
        panel.Children.Add(error);
        var dlg = Dialogs.Create(root, title, new ScrollViewer { Content = panel, MaxHeight = 620, Padding = new Thickness(0, 0, 14, 0) }, primary ?? (editing ? "Save" : "Create"));
        dlg.Resources["ContentDialogMaxWidth"] = 760.0;

        Dictionary<string, string?>? result = null;
        dlg.PrimaryButtonClick += (_, args) =>
        {
            var form = new Dictionary<string, string?>();
            var delete = new List<string>();
            foreach (var (f, box, wrapper) in inputs.Values)
            {
                if (f.Kind == FieldKind.Info || (editing && f.CreateOnly)) continue;
                if (wrapper.Visibility == Visibility.Collapsed) continue;
                var raw = Read(f, box);
                var value = raw.Length > 0 && f.Encode is not null ? f.Encode(raw) : raw;
                if (f.Required && raw.Length == 0)
                {
                    error.Text = $"{f.Label} is required.";
                    error.Visibility = Visibility.Visible;
                    args.Cancel = true;
                    return;
                }
                if (!editing)
                {
                    if (f.Kind == FieldKind.Bool)
                    {
                        var def = f.Default == f.TrueValue || f.Default is "1" or "true";
                        if ((value == f.TrueValue) != def || f.Default is not null) form[f.Key] = value;
                    }
                    else if (value.Length > 0) form[f.Key] = value;
                    continue;
                }
                var old = cur.TryGetValue(f.Key, out var o) ? o : "";
                if (f.Kind == FieldKind.Bool)
                {
                    var wasOn = old.Length > 0 ? old == f.TrueValue || old is "1" or "true" : f.Default == f.TrueValue || f.Default is "1" or "true";
                    if ((value == f.TrueValue) != wasOn) form[f.Key] = value;
                    continue;
                }
                if (value.Length == 0)
                {
                    if (old.Length > 0 && !f.KeepWhenEmpty) delete.Add(f.Key);
                }
                else if (value != old) form[f.Key] = value;
            }
            if (delete.Count > 0) form["delete"] = string.Join(',', delete);
            if (validate?.Invoke(form) is { } problem)
            {
                error.Text = problem;
                error.Visibility = Visibility.Visible;
                args.Cancel = true;
                return;
            }
            result = form;
        };
        return await dlg.ShowAsync() == ContentDialogResult.Primary ? result : null;
    }

    private static void FillChoice(ComboBox cb, IEnumerable<(string Value, string Label)> options, string initial)
    {
        cb.Items.Clear();
        foreach (var (v, l) in options) cb.Items.Add(new ComboBoxItem { Content = l, Tag = v });
        var match = cb.Items.Cast<ComboBoxItem>().FirstOrDefault(i => (string)i.Tag == initial);
        if (match is null && initial.Length > 0)
        {
            if (cb.IsEditable) { cb.Text = initial; return; }
            match = new ComboBoxItem { Content = initial, Tag = initial };
            cb.Items.Add(match);
        }
        cb.SelectedItem = match ?? (cb.IsEditable ? null : cb.Items.FirstOrDefault());
    }

    private static async Task LoadChoiceAsync(ComboBox cb, Field f, string initial)
    {
        try
        {
            var opts = await f.LoadOptions!();
            FillChoice(cb, (f.Options ?? []).Concat(opts), initial);
        }
        catch (Exception ex) { Ui.State.Error(f.Label, ex.Message); }
    }
}
