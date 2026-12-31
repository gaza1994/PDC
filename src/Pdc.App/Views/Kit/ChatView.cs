using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Documents;
using Microsoft.UI.Xaml.Media;
using Pdc.Core.Mcp;
using Windows.ApplicationModel.DataTransfer;
using Block = Pdc.Core.Mcp.Block;
using Span = Pdc.Core.Mcp.Span;

namespace Pdc.App.Views.Kit;

/// <summary>Draws what Claude wrote. Text that belongs together is one box, so it can be selected in one go.</summary>
internal static class ChatView
{
    private static FontFamily Mono => (FontFamily)Application.Current.Resources["PdcMonoFont"];
    private static SolidColorBrush Dark => new(ColorHelper.FromArgb(255, 0x17, 0x17, 0x17));

    public static FrameworkElement Build(string text)
    {
        var all = new StackPanel { Spacing = 10 };
        RichTextBlock? open = null;
        foreach (var b in ChatText.Read(text))
        {
            if (b.Kind is BlockKind.Text or BlockKind.Heading or BlockKind.Item)
            {
                if (open is null) all.Children.Add(open = new RichTextBlock { FontSize = 14, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
                open.Blocks.Add(Words(b, open.Blocks.Count == 0));
                continue;
            }
            open = null;
            all.Children.Add(b.Kind switch
            {
                BlockKind.Code => Code(b.Code),
                BlockKind.Table => Table(b),
                _ => new Border { Height = 1, Background = Ui.Brush("PdcBorderBrush"), Margin = new Thickness(0, 2, 0, 2) },
            });
        }
        return all;
    }

    private static Paragraph Words(Block b, bool first)
    {
        var p = new Paragraph { Margin = new Thickness(0, first ? 0 : b.Kind == BlockKind.Item ? 3 : 9, 0, 0) };
        if (b.Kind == BlockKind.Heading)
        {
            p.FontWeight = FontWeights.SemiBold;
            p.FontSize = b.Level switch { 1 => 18, 2 => 16, _ => 15 };
        }
        if (b.Kind == BlockKind.Item)
        {
            // The marker hangs in the margin, so longer items line up under their own text.
            var room = b.Marker.Length > 1 ? 10 + 8 * b.Marker.Length : 14;
            p.Margin = new Thickness(room + 18 * b.Level, p.Margin.Top, 0, 0);
            p.TextIndent = -room;
            p.Inlines.Add(new Run { Text = b.Marker + "  ", Foreground = Ui.Brush("PdcTextSecondaryBrush") });
        }
        Fill(p.Inlines, b.Spans);
        return p;
    }

    private static void Fill(InlineCollection to, IReadOnlyList<Span> spans)
    {
        foreach (var s in spans)
        {
            var run = new Run { Text = s.Text };
            if (s.Bold) run.FontWeight = FontWeights.SemiBold;
            if (s.Code) run.FontFamily = Mono;
            if (s.Link is null) { to.Add(run); continue; }
            var link = new Hyperlink { NavigateUri = new Uri(s.Link), Foreground = Ui.Brush("PdcAccentTextBrush") };
            link.Inlines.Add(run);
            to.Add(link);
        }
    }

    private static FrameworkElement Code(string code)
    {
        var g = new Grid { ColumnSpacing = 8 };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.Children.Add(new TextBlock { Text = code, FontFamily = Mono, FontSize = 12, LineHeight = 18, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, VerticalAlignment = VerticalAlignment.Center });
        var copy = new Button { Content = "Copy", Style = Ui.Style("PdcButton"), Padding = new Thickness(9, 3, 9, 3), FontSize = 12, VerticalAlignment = VerticalAlignment.Top };
        copy.Click += (_, _) => DockerUi.Safely(() => { var d = new DataPackage(); d.SetText(code); Clipboard.SetContent(d); copy.Content = "Copied"; });
        Grid.SetColumn(copy, 1);
        g.Children.Add(copy);
        return new Border { Background = Dark, BorderBrush = Ui.Brush("PdcBorderBrush"), BorderThickness = new Thickness(1), CornerRadius = new CornerRadius(6), Padding = new Thickness(12, 8, 8, 8), Child = g };
    }

    private static FrameworkElement Table(Block b)
    {
        var g = new Grid();
        var wide = 0;
        for (var c = 0; c < b.Rows[0].Count; c++)
        {
            // Room by what's in it, but no column takes it all.
            var longest = Math.Clamp(b.Rows.Max(r => r[c].Sum(s => s.Text.Length)), 4, 36);
            wide += longest * 8 + 20;
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(longest + 2, GridUnitType.Star) });
        }
        g.MinWidth = Math.Min(560, wide);
        for (var r = 0; r < b.Rows.Count; r++)
        {
            g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            for (var c = 0; c < b.Rows[r].Count; c++)
            {
                var t = new TextBlock { FontSize = 13, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, TextAlignment = b.Right[c] ? TextAlignment.Right : TextAlignment.Left };
                if (r == 0) { t.FontWeight = FontWeights.SemiBold; t.Foreground = Ui.Brush("PdcTextSecondaryBrush"); }
                Fill(t.Inlines, b.Rows[r][c]);
                var cell = new Border { Child = t, Padding = new Thickness(c == 0 ? 0 : 10, 5, c == b.Rows[r].Count - 1 ? 0 : 10, 5), BorderBrush = Ui.Brush("PdcBorderBrush"), BorderThickness = new Thickness(0, r == 0 ? 0 : 1, 0, 0) };
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                g.Children.Add(cell);
            }
        }
        return g;
    }
}
