using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Documents;
using Avalonia.Media;

namespace ITDesk.App.Controls;

/// <summary>
/// Zeichnet ein Symbol aus <see cref="Icons"/> als Fläche in <see cref="Brush"/>;
/// ohne Angabe gilt die Vordergrundfarbe (z. B. des Buttons oder Baums), passend zu hell/dunkel.
/// </summary>
public sealed class IconPath : Control
{
    public static readonly StyledProperty<Geometry?> DataProperty =
        AvaloniaProperty.Register<IconPath, Geometry?>(nameof(Data));

    public static readonly StyledProperty<IBrush?> BrushProperty =
        AvaloniaProperty.Register<IconPath, IBrush?>(nameof(Brush));

    static IconPath()
    {
        AffectsRender<IconPath>(DataProperty, BrushProperty, TextElement.ForegroundProperty);
        WidthProperty.OverrideDefaultValue<IconPath>(18);
        HeightProperty.OverrideDefaultValue<IconPath>(18);
    }

    public Geometry? Data { get => GetValue(DataProperty); set => SetValue(DataProperty, value); }
    public IBrush? Brush { get => GetValue(BrushProperty); set => SetValue(BrushProperty, value); }

    public override void Render(DrawingContext context)
    {
        if (Data is null || Bounds.Width <= 0) return;
        // Fluent-Symbole liegen im 20×20-Raster und sind Flächen (keine Linien).
        var scale = Math.Min(Bounds.Width, Bounds.Height) / 20.0;
        var dx = (Bounds.Width - 20 * scale) / 2;
        var dy = (Bounds.Height - 20 * scale) / 2;
        var brush = Brush ?? GetValue(TextElement.ForegroundProperty) ?? Brushes.Gray;
        using (context.PushTransform(Matrix.CreateScale(scale, scale) * Matrix.CreateTranslation(dx, dy)))
        {
            context.DrawGeometry(brush, null, Data);
        }
    }
}
