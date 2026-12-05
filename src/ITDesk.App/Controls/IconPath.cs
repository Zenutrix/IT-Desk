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
        if (Icons.BadgeGlyph(Data) is { } glyph)
        {
            RenderBadge(context, glyph, brush, scale, dx, dy);
            return;
        }
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(dx, dy)))
        {
            context.DrawGeometry(Fill, pen, Data);
        }
    }

    /// <summary>
    /// Kachel (z. B. RDP, SSH): abgerundetes Feld in der Typfarbe mit weißem Bildsymbol – wie die Herstellerlogos.
    /// Die Strichstärke wächst etwas mit, damit das Symbol auch bei 15 px klar bleibt.
    /// </summary>
    private static void RenderBadge(DrawingContext context, Geometry glyph, IBrush brush, double scale, double dx, double dy)
    {
        var size = 24 * scale;
        context.DrawRectangle(brush, null, new Rect(dx, dy, size, size), 5 * scale, 5 * scale);
        var thickness = Math.Max(1.5, size / 9.0);
        var pen = new Pen(Brushes.White, thickness / scale, lineCap: PenLineCap.Round, lineJoin: PenLineJoin.Round);
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(dx, dy)))
        {
            context.DrawGeometry(null, pen, glyph);
        }
    }
}
