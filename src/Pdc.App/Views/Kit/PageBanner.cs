using Microsoft.UI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Markup;
using Microsoft.UI.Xaml.Media;
using Microsoft.UI.Xaml.Media.Imaging;

namespace Pdc.App.Views.Kit;

/// <summary>
/// The title banner at the top of a page: an icon tile, the title and a line of explanation,
/// an illustration from Assets/Art/{Art}.svg, and the page's own buttons on the right.
/// Use it from XAML; anything placed inside goes into the buttons slot.
/// </summary>
[ContentProperty(Name = nameof(Actions))]
public sealed partial class PageBanner : Grid
{
    private readonly FontIcon _icon = new() { FontSize = 24 };
    private readonly TextBlock _title = new() { FontSize = 26, FontWeight = FontWeights.SemiBold, TextTrimming = TextTrimming.CharacterEllipsis };
    private readonly TextBlock _subtitle = new() { FontSize = 13, TextWrapping = TextWrapping.Wrap, MaxLines = 2 };
    private readonly Image _art = new() { Width = 234, Height = 78, Stretch = Stretch.Uniform, HorizontalAlignment = HorizontalAlignment.Right, VerticalAlignment = VerticalAlignment.Center };
    private readonly ContentPresenter _actions = new() { VerticalAlignment = VerticalAlignment.Center };
    private readonly ColumnDefinition _artColumn = new() { Width = GridLength.Auto };

    public PageBanner()
    {
        static Brush Res(string key) => (Brush)Application.Current.Resources[key];

        var card = new Border
        {
            CornerRadius = new CornerRadius(12),
            BorderBrush = Res("PdcBorderBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(22, 16, 22, 16),
            MinHeight = 112,
            // Grey into a warm orange tint on the right, behind the illustration.
            Background = new LinearGradientBrush
            {
                StartPoint = new Windows.Foundation.Point(0, 0),
                EndPoint = new Windows.Foundation.Point(1, 1),
                GradientStops =
                {
                    new GradientStop { Color = ColorHelper.FromArgb(255, 0x22, 0x22, 0x22), Offset = 0 },
                    new GradientStop { Color = ColorHelper.FromArgb(255, 0x26, 0x24, 0x22), Offset = 0.55 },
                    new GradientStop { Color = ColorHelper.FromArgb(255, 0x36, 0x27, 0x1A), Offset = 1 },
                },
            },
        };

        var grid = new Grid { ColumnSpacing = 18 };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 200 });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        grid.ColumnDefinitions.Add(_artColumn);
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });

        _icon.Foreground = Res("PdcAccentTextBrush");
        var tile = new Border
        {
            Width = 56, Height = 56, CornerRadius = new CornerRadius(14), VerticalAlignment = VerticalAlignment.Center,
            Background = Res("PdcAccentSubtleBrush"), BorderBrush = ColorBrush(0x66, 0xE2, 0x6D, 0x00), BorderThickness = new Thickness(1),
            Child = _icon,
        };
        grid.Children.Add(tile);

        _subtitle.Foreground = Res("PdcTextSecondaryBrush");
        var text = new StackPanel { Spacing = 4, VerticalAlignment = VerticalAlignment.Center };
        text.Children.Add(_title);
        text.Children.Add(_subtitle);
        SetColumn(text, 1);
        grid.Children.Add(text);

        _art.Margin = new Thickness(0, -6, 0, -6);
        SetColumn(_art, 2);
        grid.Children.Add(_art);

        SetColumn(_actions, 3);
        grid.Children.Add(_actions);

        card.Child = grid;
        Children.Add(card);

        // Show the illustration only when the title, the art and the buttons all fit side by side.
        SizeChanged += (_, _) => FitArt();
        _actions.SizeChanged += (_, _) => FitArt();
    }

    private void FitArt()
    {
        // When the buttons don't fit beside the title, they go below it.
        var below = _actions.ActualWidth > 0 && ActualWidth < 56 + 240 + _actions.ActualWidth + 3 * 18 + 46;
        if (below != (GetRow(_actions) == 1))
        {
            SetRow(_actions, below ? 1 : 0);
            SetColumn(_actions, below ? 0 : 3);
            SetColumnSpan(_actions, below ? 4 : 1);
            _actions.HorizontalAlignment = below ? HorizontalAlignment.Left : HorizontalAlignment.Stretch;
            _actions.Margin = new Thickness(0, below ? 14 : 0, 0, 0);
        }
        const double icon = 56, text = 300, art = 234, gaps = 3 * 18, padding = 46;
        var needed = icon + text + art + _actions.ActualWidth + gaps + padding;
        _art.Visibility = ActualWidth >= needed ? Visibility.Visible : Visibility.Collapsed;
    }

    private static SolidColorBrush ColorBrush(byte a, byte r, byte g, byte b) => new(ColorHelper.FromArgb(a, r, g, b));

    public string Title { get => _title.Text; set => _title.Text = value; }

    public string Subtitle
    {
        get => _subtitle.Text;
        set { _subtitle.Text = value; _subtitle.Visibility = string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible; }
    }

    /// <summary>A Segoe Fluent Icons glyph for the icon tile.</summary>
    public string Glyph { get => _icon.Glyph; set => _icon.Glyph = value; }

    private string _artName = "";
    /// <summary>The illustration's name in Assets/Art, without ".svg".</summary>
    public string Art
    {
        get => _artName;
        set
        {
            _artName = value;
            _art.Source = string.IsNullOrEmpty(value) ? null : new SvgImageSource(new Uri($"ms-appx:///Assets/Art/{value}.svg")) { RasterizePixelHeight = 156 };
        }
    }

    /// <summary>The page's buttons, shown on the right.</summary>
    public object? Actions { get => _actions.Content; set => _actions.Content = value; }
}
