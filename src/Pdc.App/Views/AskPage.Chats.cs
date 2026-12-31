using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Controls;
using Pdc.App.Services;
using Pdc.App.Views.Kit;
using Pdc.Core.Mcp;

namespace Pdc.App.Views;

/// <summary>The Chats button: earlier chats with this server, to go back to or delete.</summary>
public sealed partial class AskPage
{
    private readonly StackPanel _list = new() { Spacing = 4, Padding = new Thickness(0, 0, 14, 0) };
    private Flyout? _chatsOpen;

    private Button ChatsButton()
    {
        var about = Ui.Label("Kept on this PC for 30 days after you last used them, encrypted for your Windows account. Carrying on with one sends all of it to Claude again.", 12);
        var all = Ui.Button("Delete all chats…", DeleteAllAsync, danger: true, tip: "On this PC, for every server");
        var p = new StackPanel { Spacing = 12, Width = 380 };
        p.Children.Add(new ScrollViewer { Content = _list, MaxHeight = 380 });
        p.Children.Add(about);
        p.Children.Add(all);
        _chatsOpen = new Flyout { Content = p, Placement = Microsoft.UI.Xaml.Controls.Primitives.FlyoutPlacementMode.BottomEdgeAlignedRight };
        _chatsOpen.Opening += (_, _) => DockerUi.Safely(ListChats);
        var b = new Button { Content = "Chats ▾", Style = Ui.Style("PdcButton"), Flyout = _chatsOpen };
        ToolTipService.SetToolTip(b, "Go back to an earlier chat");
        return b;
    }

    private void ListChats()
    {
        _list.Children.Clear();
        var saved = Chat.Saved;
        if (saved.Count == 0) _list.Children.Add(Ui.Label("No chats with this server yet."));
        foreach (var c in saved)
        {
            var g = new Grid { ColumnSpacing = 6 };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

            var name = new StackPanel { Spacing = 1 };
            name.Children.Add(new TextBlock { Text = c.Title, TextTrimming = TextTrimming.CharacterEllipsis, FontWeight = Microsoft.UI.Text.FontWeights.SemiBold, FontSize = 13 });
            name.Children.Add(Ui.Label((c.Id == Chat.Id ? "Open now · " : "") + When(c.Used), 12));
            var go = new Button { Content = name, Style = Ui.Style("PdcButton"), HorizontalAlignment = HorizontalAlignment.Stretch, HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(10, 6, 10, 6) };
            AutomationProperties.SetName(go, "Open chat: " + c.Title);
            ToolTipService.SetToolTip(go, c.Title);
            go.Click += (_, _) => DockerUi.Safely(() =>
            {
                _chatsOpen?.Hide();
                _follow = true;
                if (!Chat.Open(c.Id)) AppState.Current.Info("That chat can't be opened", "Its file is damaged or gone.");
                _box.Focus(FocusState.Programmatic);
            });
            g.Children.Add(go);

            // The second press deletes, so a slip on the way to a title doesn't.
            var del = new Button { Content = new FontIcon { Glyph = "\uE74D", FontSize = 13 }, Style = Ui.Style("PdcButton"), VerticalAlignment = VerticalAlignment.Stretch };
            AutomationProperties.SetName(del, "Delete chat: " + c.Title);
            ToolTipService.SetToolTip(del, "Delete this chat");
            var sure = false;
            del.LostFocus += (_, _) => { if (sure) { sure = false; del.Content = new FontIcon { Glyph = "\uE74D", FontSize = 13 }; del.ClearValue(ForegroundProperty); } };
            del.Click += (_, _) => DockerUi.Safely(() =>
            {
                if (!sure) { sure = true; del.Content = "Delete?"; del.Foreground = Ui.Brush("PdcDangerBrush"); return; }
                sure = false;
                if (!Chat.Delete(c.Id)) AppState.Current.Info("The chat is still there", "Windows wouldn't let PDC delete its file. Try again in a moment.");
                ListChats();
            });
            Grid.SetColumn(del, 1);
            g.Children.Add(del);
            _list.Children.Add(g);
        }
    }

    private static string When(DateTimeOffset at)
    {
        var (then, today) = (at.LocalDateTime, DateTime.Today);
        return then.Date == today ? $"Today {then:HH:mm}" : then.Date == today.AddDays(-1) ? $"Yesterday {then:HH:mm}" : then.ToString("ddd d MMM, HH:mm");
    }

    private async Task DeleteAllAsync()
    {
        _chatsOpen?.Hide();
        if (!await Dialogs.ConfirmAsync(XamlRoot, "Delete all chats?", "This deletes every Ask PDC chat on this PC, for every server, including the one that's open. It can't be undone.\n\nThe list of what AI asked for stays on the MCP page. What was sent to Anthropic isn't deleted by this.", "Delete all", destructive: true)) return;
        if (!Chat.DeleteAll()) AppState.Current.Info("Some chats are still there", "Windows wouldn't let PDC delete all the files. Try again in a moment.");
        Refresh();
    }
}
