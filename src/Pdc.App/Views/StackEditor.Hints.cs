using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Controls.Primitives;
using Microsoft.UI.Input;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using Windows.System;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>Suggestions under the cursor while typing YAML. The text box keeps the keyboard throughout.</summary>
internal sealed partial class StackEditor
{
    private const int Shown = 9;
    private readonly StackPanel _hintRows = new();
    private readonly Popup _hintBox = new();
    private IReadOnlyList<ComposeHint> _hints = [];
    private int _hintStart, _hintAt, _hintTop, _caret;
    private bool _filling;

    private void StartHints(Grid sheet)
    {
        _hintBox.Child = new Border { Child = _hintRows, MinWidth = 300, MaxWidth = 520, Padding = new Thickness(4), CornerRadius = new CornerRadius(8), BorderThickness = new Thickness(1), BorderBrush = Ui.Brush("PdcBorderBrush"), Background = Ui.Brush("PdcSurfaceHoverBrush") };
        Grid.SetColumn(_hintBox, 1);
        sheet.Children.Add(_hintBox);
        _yaml.TextChanged += (_, _) => { if (!_filling && _yaml.FocusState != FocusState.Unfocused && Ui.Lines(_yaml.Text) != _yamlShown) Safely(() => Suggest(false)); };
        _yaml.SelectionChanged += (_, _) => { if (_hintBox.IsOpen && _yaml.SelectionStart != _caret) CloseHints(); };
        _yaml.LostFocus += (_, _) => CloseHints();
        _yaml.Unloaded += (_, _) => CloseHints();
        _yamlScroll.ViewChanged += (_, _) => { if (_hintBox.IsOpen) PlaceHints(); };
    }

    private void CloseHints() => _hintBox.IsOpen = false;

    private void Suggest(bool asked)
    {
        _caret = _yaml.SelectionStart;
        if (_yaml.SelectionLength > 0) { CloseHints(); return; }
        var images = AppState.Current.Docker.Containers.Select(c => c.Image).Where(i => !i.StartsWith("sha256:", StringComparison.Ordinal));
        (_hintStart, _hints) = ComposeHints.For(_yaml.Text, _caret, _d.Files.Env.Values.Select(v => v.Name), images, asked);
        if (_hints.Count == 0) { CloseHints(); return; }
        (_hintAt, _hintTop) = (0, 0);
        DrawHints();
        PlaceHints();
        _hintBox.IsOpen = true;
    }

    private void PlaceHints()
    {
        if (_hintStart > _yaml.Text.Length || _yaml.Text.Length == 0) return;
        var end = _hintStart >= _yaml.Text.Length;
        var r = _yaml.GetRectFromCharacterIndex(end ? _yaml.Text.Length - 1 : _hintStart, end);
        var top = r.Top + _yaml.Padding.Top;
        var height = Math.Min(_hints.Count, Shown) * 27 + 10;
        // Above the line when there's no room under it.
        var y = _yaml.TransformToVisual(null).TransformPoint(new(0, top)).Y;
        var room = _yaml.XamlRoot.Size.Height - y - r.Height;
        _hintBox.HorizontalOffset = r.Left + _yaml.Padding.Left - 4;
        _hintBox.VerticalOffset = room < height + 8 && y > height ? top - height - 4 : top + r.Height + 2;
        if (y < 0 || y > _yaml.XamlRoot.Size.Height) CloseHints();
    }

    private void DrawHints()
    {
        _hintRows.Children.Clear();
        for (var i = _hintTop; i < Math.Min(_hints.Count, _hintTop + Shown); i++)
        {
            var (at, h) = (i, _hints[i]);
            var g = new Grid { ColumnSpacing = 18, Height = 27, Padding = new Thickness(8, 0, 8, 0), CornerRadius = new CornerRadius(5), Background = Ui.Brush(i == _hintAt ? "PdcAccentSubtleBrush" : "PdcClearBrush") };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            Put(g, 0, Text(h.Text.TrimEnd(' ', ':'), i == _hintAt ? "PdcAccentTextBrush" : "PdcTextBrush", 12, mono: true));
            Put(g, 1, Text(h.Note, "PdcTextTertiaryBrush", 12));
            // Not a button: that would take the keyboard from the text.
            g.PointerPressed += (_, e) => { e.Handled = true; Accept(at); };
            _hintRows.Children.Add(g);
        }
    }

    private void Accept(int at)
    {
        CloseHints();
        var put = _hints[at].Text;
        var end = _yaml.SelectionStart;
        // The } of a ${NAME} that was closed already.
        if (put.EndsWith('}') && end < _yaml.Text.Length && _yaml.Text[end] == '}') end++;
        _filling = true;
        try
        {
            _yaml.Select(_hintStart, Math.Max(0, end - _hintStart));
            _yaml.SelectedText = put;
            _yaml.Select(_hintStart + put.Length, 0);
        }
        finally { _filling = false; }
        // "restart: " leads straight to what can follow it.
        if (put.EndsWith(": ", StringComparison.Ordinal)) Suggest(false);
    }

    /// <summary>Keys the suggestions want. False for the ones that are just typing.</summary>
    private bool HintKey(VirtualKey key)
    {
        if (key == VirtualKey.Space && InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down)) { Suggest(true); return true; }
        if (!_hintBox.IsOpen) return false;
        switch (key)
        {
            case VirtualKey.Down or VirtualKey.Up:
                _hintAt = (_hintAt + (key == VirtualKey.Down ? 1 : _hints.Count - 1)) % _hints.Count;
                _hintTop = Math.Clamp(_hintTop, Math.Max(0, _hintAt - Shown + 1), _hintAt);
                DrawHints();
                return true;
            case VirtualKey.Enter or VirtualKey.Tab: Accept(_hintAt); return true;
            case VirtualKey.Escape: CloseHints(); return true;
            default: return false;
        }
    }
}
