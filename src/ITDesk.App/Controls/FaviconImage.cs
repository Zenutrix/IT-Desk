using System.Runtime.CompilerServices;
using Avalonia;
using Avalonia.Media.Imaging;

namespace ITDesk.App.Controls;

/// <summary>
/// Favicons als kleine Bilder: beim Abrufen einmal dekodiert, auf höchstens 64 px verkleinert und als PNG neu kodiert
/// (gespeichert wird also nie die Originaldatei vom Server). Für die Anzeige zwischengespeichert.
/// </summary>
public static class FaviconImage
{
    public const int MaxSize = 64;

    private static readonly ConditionalWeakTable<byte[], Bitmap> Cache = [];

    /// <summary>Bild zum Anzeigen; null, wenn keine oder ungültige Daten.</summary>
    public static Bitmap? Get(byte[]? data)
    {
        if (data is null || data.Length == 0) return null;
        if (Cache.TryGetValue(data, out var cached)) return cached;
        try
        {
            using var ms = new MemoryStream(data, writable: false);
            var bmp = new Bitmap(ms);
            Cache.AddOrUpdate(data, bmp);
            return bmp;
        }
        catch (Exception) { return null; }
    }

    /// <summary>Dekodiert beliebige Bilddaten und liefert ein PNG mit höchstens <see cref="MaxSize"/> px Kantenlänge.</summary>
    /// <exception cref="InvalidDataException">Format nicht lesbar (z. B. SVG).</exception>
    public static byte[] Normalize(byte[] raw)
    {
        Bitmap src;
        try
        {
            using var ms = new MemoryStream(raw, writable: false);
            src = new Bitmap(ms);
        }
        catch (Exception)
        {
            throw new InvalidDataException("Das Bildformat wird nicht unterstützt.");
        }

        using (src)
        {
            var (w, h) = (src.PixelSize.Width, src.PixelSize.Height);
            if (w <= 0 || h <= 0) throw new InvalidDataException("Leeres Bild.");
            var scale = Math.Min(1.0, (double)MaxSize / Math.Max(w, h));
            using var output = new MemoryStream();
            if (scale < 1.0)
            {
                using var scaled = src.CreateScaledBitmap(
                    new PixelSize(Math.Max(1, (int)Math.Round(w * scale)), Math.Max(1, (int)Math.Round(h * scale))),
                    BitmapInterpolationMode.HighQuality);
                scaled.Save(output, new PngBitmapEncoderOptions());
            }
            else
            {
                src.Save(output, new PngBitmapEncoderOptions());
            }
            return output.ToArray();
        }
    }
}
