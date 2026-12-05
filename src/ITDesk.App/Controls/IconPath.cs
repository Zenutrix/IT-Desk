using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace ITDesk.App.Controls;

/// <summary>
/// Zeichnet ein Icon aus <see cref="Icons"/>. Die Strichfarbe folgt standardmäßig der
/// Vordergrundfarbe (z. B. des Buttons), die Strichstärke bleibt bei jeder Größe gleich.
/// </summary>
public sealed class IconPath : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<IconPath, Geometry?>(nameof(Data));

    public static readonly StyledProperty<IBrush?> StrokeProperty =
        AvaloniaProperty.Register<IconPath, IBrush?>(nameof(Stroke));

    public static readonly StyledProperty<IBrush?> FillProperty =
        AvaloniaProperty.Register<IconPath, IBrush?>(nameof(Fill));

    public static readonly StyledProperty<double> StrokeThicknessProperty =
        AvaloniaProperty.Register<IconPath, double>(nameof(StrokeThickness), 1.7);

    static IconPath()
    {
        AffectsRender<IconPath>(DataProperty, StrokeProperty, FillProperty, StrokeThicknessProperty, TextElement.ForegroundProperty);
        WidthProperty.OverrideDefaultValue<IconPath>(18);
        HeightProperty.OverrideDefaultValue<IconPath>(18);
    }

    public Geometry? Data { get => GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public IBrush? Stroke { get => GetValue(StrokeProperty); set => SetValue(StrokeProperty, value); }
    public IBrush? Fill { get => GetValue(FillProperty); set => SetValue(FillProperty, value); }
    public double StrokeThickness { get => GetValue(StrokeThicknessProperty); set => SetValue(StrokeThicknessProperty, value); }

    public override void Render(DrawingContext context)
    {
        if (Data is null || Bounds.Width <= 0) return;
        var scale = Math.Min(Bounds.Width, Bounds.Height) / 24.0;
        var brush = Stroke ?? GetValue(TextElement.ForegroundProperty) ?? Brushes.Gray;
        var pen = new Pen(brush, StrokeThickness / scale, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        var dx = (Bounds.Width - 24 * scale) / 2;
        var dy = (Bounds.Height - 24 * scale) / 2;
        if (Icons.BadgeLabel(Data) is { } label)
        {
            RenderBadge(context, label, brush, scale, dx, dy);
            return;
        }
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(dx, dy)))
        {
            context.DrawGeometry(Fill, pen, Data);
        }
    }

    /// <summary>
    /// Text-Abzeichen (z. B. „RDP“, „SSH“): gefülltes, abgerundetes Feld in der Typfarbe mit fetter heller Schrift.
    /// Die Schrift wird so verkleinert, dass sie in jeder Symbolgröße ins Feld passt.
    /// </summary>
    private static void RenderBadge(DrawingContext context, string label, IBrush brush, double scale, double dx, double dy)
    {
        var rect = new Rect(dx + 1 * scale, dy + 4.5 * scale, 22 * scale, 15 * scale);
        context.DrawRectangle(brush, null, rect, 3 * scale, 3 * scale);
        var typeface = new Typeface(FontFamily.Default, FontStyle.Normal, FontWeight.Bold);
        var size = rect.Height * 0.66;
        FormattedText text;
        do
        {
            text = new FormattedText(label, System.Globalization.CultureInfo.InvariantCulture, FlowDirection.LeftToRight, typeface, size, Brushes.White);
            size *= 0.92;
        } while (text.Width > rect.Width - 2.5 * scale && size > 3);
        // Vertikal an der Großbuchstabenhöhe ausrichten, nicht an der Zeilenhöhe.
        var top = rect.Y + (rect.Height - text.Height) / 2 + text.Height * 0.04;
        context.DrawText(text, new Point(rect.X + (rect.Width - text.Width) / 2, top));
    }
}
