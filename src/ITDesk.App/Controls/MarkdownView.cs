using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Layout;
using Avalonia.Media;
using ITDesk.Core;

namespace ITDesk.App.Controls;

/// <summary>Zeigt Markdown (siehe <see cref="ITDesk.Core.Markdown"/>) als auswählbaren Text an. Links nur http/https/mailto.</summary>
public sealed class MarkdownView : StackPanel
{
    public static readonly StyledProperty<string?> TextProperty = AvaloniaProperty.Register<MarkdownView, string?>(nameof(Text));

    private static readonly FontFamily Mono = new("Cascadia Mono, Consolas, Menlo, monospace");

    public MarkdownView() => Spacing = 10;

    public string? Text
    {
        get => GetValue(TextProperty);
        set => SetValue(TextProperty, value);
    }

    protected override void OnPropertyChanged(AvaloniaPropertyChangedEventArgs change)
    {
        base.OnPropertyChanged(change);
        if (change.Property == TextProperty) Rebuild();
    }

    private void Rebuild()
    {
        Children.Clear();
        var blocks = ITDesk.Core.Markdown.Parse(Text);
        if (blocks.Count == 0)
        {
            Children.Add(new TextBlock { Text = "Noch kein Inhalt – über „Bearbeiten“ ergänzen.", Classes = { "muted" } });
            return;
        }
        foreach (var block in blocks) Children.Add(Render(block));
    }

    private static Control Render(MdBlock block) => block switch
    {
        MdHeading h => TextOf(h.Inlines, h.Level switch { 1 => 24, 2 => 19, 3 => 16, _ => 14 }, FontWeight.SemiBold, new Thickness(0, h.Level <= 2 ? 8 : 4, 0, 0)),
        MdParagraph p => TextOf(p.Inlines),
        MdListItem li => ListItem(li),
        MdQuote q => new Border
        {
            BorderThickness = new Thickness(3, 0, 0, 0),
            BorderBrush = Icons.SlateBrush,
            Padding = new Thickness(10, 2, 0, 2),
            Child = TextOf(q.Inlines, italic: true),
        },
        MdCode c => new Border
        {
            Background = new SolidColorBrush(Color.FromArgb(0x22, 0x80, 0x80, 0x80)),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(10, 8),
            Child = new SelectableTextBlock { Text = c.Text, FontFamily = Mono, FontSize = 12.5, TextWrapping = TextWrapping.NoWrap },
        },
        MdRule => new Border { Height = 1, Background = Icons.SlateBrush, Opacity = 0.5, Margin = new Thickness(0, 4) },
        MdTable t => Table(t),
        _ => new TextBlock(),
    };

    private static Control ListItem(MdListItem li)
    {
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*"), Margin = new Thickness(li.Level * 18 + 4, -4, 0, 0) };
        Control bullet = li.Checked is { } done
            ? new CheckBox { IsChecked = done, IsEnabled = false, MinHeight = 0, Padding = new Thickness(0), Margin = new Thickness(0, -6, 4, 0) }
            : new TextBlock { Text = li.Number is null ? "•" : li.Number + ".", Margin = new Thickness(0, 0, 8, 0), MinWidth = li.Number is null ? 0 : 18 };
        grid.Children.Add(bullet);
        var text = TextOf(li.Inlines);
        Grid.SetColumn(text, 1);
        grid.Children.Add(text);
        return grid;
    }

    private static Control Table(MdTable table)
    {
        var columns = table.Rows.Max(r => r.Count);
        var grid = new Grid { ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("Auto", columns))), HorizontalAlignment = HorizontalAlignment.Left };
        for (var r = 0; r < table.Rows.Count; r++)
        {
            grid.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
            for (var c = 0; c < table.Rows[r].Count; c++)
            {
                var cell = new Border
                {
                    BorderBrush = new SolidColorBrush(Color.FromArgb(0x40, 0x80, 0x80, 0x80)),
                    BorderThickness = new Thickness(0, 0, 0, 1),
                    Padding = new Thickness(0, 4, 18, 4),
                    Child = TextOf(table.Rows[r][c], weight: r == 0 ? FontWeight.SemiBold : FontWeight.Normal),
                };
                Grid.SetRow(cell, r);
                Grid.SetColumn(cell, c);
                grid.Children.Add(cell);
            }
        }
        return grid;
    }

    private static SelectableTextBlock TextOf(IReadOnlyList<MdInline> inlines, double size = 13.5, FontWeight? weight = null, Thickness? margin = null, bool italic = false)
    {
        var tb = new SelectableTextBlock { TextWrapping = TextWrapping.Wrap, FontSize = size, Margin = margin ?? default };
        if (weight is { } w) tb.FontWeight = w;
        if (italic) tb.FontStyle = FontStyle.Italic;
        tb.Inlines ??= [];
        foreach (var i in inlines) tb.Inlines.Add(Inline(i));
        return tb;
    }

    private static Inline Inline(MdInline i)
    {
        if (i.Style.HasFlag(MdStyle.Link) && ITDesk.Core.Markdown.IsSafeLink(i.Url))
        {
            var link = new HyperlinkButton { Content = i.Text, NavigateUri = new Uri(i.Url!), Padding = new Thickness(0), Margin = new Thickness(0, 0, 0, -3) };
            ToolTip.SetTip(link, i.Url);
            return new InlineUIContainer(link);
        }
        var run = new Run(i.Text);
        if (i.Style.HasFlag(MdStyle.Bold)) run.FontWeight = FontWeight.SemiBold;
        if (i.Style.HasFlag(MdStyle.Italic)) run.FontStyle = FontStyle.Italic;
        if (i.Style.HasFlag(MdStyle.Strike)) run.TextDecorations = TextDecorations.Strikethrough;
        if (i.Style.HasFlag(MdStyle.Code))
        {
            run.FontFamily = Mono;
            run.Background = new SolidColorBrush(Color.FromArgb(0x26, 0x80, 0x80, 0x80));
        }
        // Unsichere Links (z. B. file:, javascript:) nur als Text mit Ziel anzeigen.
        if (i.Style.HasFlag(MdStyle.Link)) run.Text = $"{i.Text} ({i.Url})";
        return run;
    }
}
