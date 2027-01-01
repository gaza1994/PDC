using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using Pdc.App.Views.Kit;
using Pdc.Core.Docker;
using Windows.System;
using static Pdc.App.Views.DockerUi;

namespace Pdc.App.Views;

/// <summary>Ctrl+F in the compose file. Enter or F3 goes to the next match, with Shift the one before, and Esc closes it.</summary>
internal sealed partial class StackEditor
{
    private readonly TextBox _find = new() { PlaceholderText = "Find in compose.yaml", CornerRadius = new CornerRadius(6), IsSpellCheckEnabled = false };
    private readonly TextBlock _found = Ui.Label("", 12);
    private readonly Border _findBar = new() { Padding = new Thickness(10, 8, 10, 8), BorderBrush = Ui.Brush("PdcBorderBrush"), BorderThickness = new Thickness(0, 0, 0, 1), Visibility = Visibility.Collapsed };
    private Button? _findButton;

    private bool Finding => _findBar.Visibility == Visibility.Visible;

    private void StartFind(Grid tabs)
    {
        _findButton = Ui.Button("Find", () => { OpenFind(); return Task.CompletedTask; }, tip: "Find in the compose file (Ctrl+F)");
        _findButton.HorizontalAlignment = HorizontalAlignment.Right;
        tabs.Children.Add(_findButton);

        _found.VerticalAlignment = VerticalAlignment.Center;
        // The box takes what's left, so the buttons still fit in a small window.
        var bar = new Grid { ColumnSpacing = 10 };
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        bar.Children.Add(_find);
        Put(bar, 1, _found);
        Put(bar, 2, Buttons(
            Small("\uE70E", "Previous match (Shift+Enter)", () => Find(-1)),
            Small("\uE70D", "Next match (Enter)", () => Find(1)),
            Small("\uE711", "Close (Esc)", CloseFind)));
        _findBar.Child = bar;
        // From the arrows too; the find box and the file see to their own keys.
        _findBar.KeyDown += (_, e) => { if (e.Key == VirtualKey.Escape) { e.Handled = true; CloseFind(); } };
        AutomationProperties.SetName(_find, "Find in compose.yaml");
        AutomationProperties.SetLiveSetting(_found, AutomationLiveSetting.Polite);
        _yaml.SelectionHighlightColor = (SolidColorBrush)Ui.Brush("PdcMatchBrush");
        // The match stays highlighted while the cursor is in the find box.
        _yaml.SelectionHighlightColorWhenNotFocused = (SolidColorBrush)Ui.Brush("PdcClearBrush");

        _find.TextChanged += (_, _) => Safely(() => Find(0));
        _find.PreviewKeyDown += (_, e) =>
        {
            if (e.Key == VirtualKey.Enter) Safely(() => Find(Shifted() ? -1 : 1));
            else if (e.Key == VirtualKey.Escape) CloseFind();
            else return;
            e.Handled = true;
        };
        _yaml.TextChanged += (_, _) => { if (Finding) Count(); };

        void Key(VirtualKey key, VirtualKeyModifiers with, Action act)
        {
            var a = new KeyboardAccelerator { Key = key, Modifiers = with };
            a.Invoked += (_, e) => { e.Handled = true; Safely(act); };
            _root.KeyboardAccelerators.Add(a);
        }
        Key(VirtualKey.F, VirtualKeyModifiers.Control, OpenFind);
        Key(VirtualKey.F3, VirtualKeyModifiers.None, () => { if (Finding) Find(1); else OpenFind(); });
        Key(VirtualKey.F3, VirtualKeyModifiers.Shift, () => { if (Finding) Find(-1); else OpenFind(); });
        _root.KeyboardAcceleratorPlacementMode = KeyboardAcceleratorPlacementMode.Hidden;
    }

    private static bool Shifted() => InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Shift).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);

    private static Button Small(string glyph, string tip, Action act)
    {
        var b = new Button { Content = new FontIcon { Glyph = glyph, FontSize = 11 }, Style = Ui.Style("PdcButton"), Padding = new Thickness(8, 7, 8, 7) };
        ToolTipService.SetToolTip(b, tip);
        AutomationProperties.SetName(b, tip);
        b.Click += (_, _) => Safely(act);
        return b;
    }

    private void OpenFind()
    {
        if (s_view == "builder") { s_view = "split"; Arrange(); }
        File(env: false);
        // Words picked out in the file are usually what you're looking for.
        var picked = _yaml.FocusState != FocusState.Unfocused ? _yaml.SelectedText.Trim(' ') : ""; // double-clicking a word takes the space after it too
        _findBar.Visibility = Visibility.Visible;
        _yaml.SelectionHighlightColorWhenNotFocused = (SolidColorBrush)Ui.Brush("PdcMatchBrush");
        if (picked.Length > 0 && !picked.Contains('\r') && picked != _find.Text) _find.Text = picked; // finds it too
        else Find(0);
        _root.UpdateLayout();
        _find.Focus(FocusState.Programmatic);
        _find.SelectAll();
    }

    private void CloseFind()
    {
        _findBar.Visibility = Visibility.Collapsed;
        _yaml.SelectionHighlightColorWhenNotFocused = (SolidColorBrush)Ui.Brush("PdcClearBrush");
        _yaml.Focus(FocusState.Programmatic);
    }

    private void Find(int step)
    {
        if (!Finding) return;
        var hits = TextFind.All(_yaml.Text, _find.Text);
        var i = TextFind.Pick(hits, _yaml.SelectionStart, step);
        _yaml.Select(i < 0 ? _yaml.SelectionStart : hits[i], i < 0 ? 0 : _find.Text.Length);
        Count();
        if (i < 0) return;
        var (a, b) = (_yaml.GetRectFromCharacterIndex(hits[i], false), _yaml.GetRectFromCharacterIndex(hits[i] + _find.Text.Length - 1, true));
        // With room around it, and in the page as well as in the box.
        _yaml.StartBringIntoView(new BringIntoViewOptions
        {
            AnimationDesired = false,
            TargetRect = new(Math.Max(0, a.Left - 60), Math.Max(0, a.Top + _yaml.Padding.Top - 60), Math.Max(1, b.Right - a.Left) + 120, a.Height + 120),
        });
    }

    private void Count()
    {
        var hits = TextFind.All(_yaml.Text, _find.Text);
        var at = _yaml.SelectionLength == _find.Text.Length ? hits.ToList().IndexOf(_yaml.SelectionStart) : -1;
        var said = _find.Text.Length == 0 ? "" : hits.Count == 0 ? "No matches" : at >= 0 ? $"{at + 1} of {hits.Count}" : $"{hits.Count} match{(hits.Count == 1 ? "" : "es")}";
        if (said == _found.Text) return;
        _found.Text = said;
        // Screen readers only speak a live region when told it changed.
        if (said.Length > 0) FrameworkElementAutomationPeer.CreatePeerForElement(_found)?.RaiseAutomationEvent(AutomationEvents.LiveRegionChanged);
    }
}
