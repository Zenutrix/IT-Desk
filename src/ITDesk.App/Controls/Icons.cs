using Avalonia.Media;
using ITDesk.Core;

namespace ITDesk.App.Controls;

/// <summary>
/// Eigene Linien-Icons im 24×24-Raster, passend zum kantigen IT-Desk-Signet.
/// Werden mit <see cref="IconPath"/> gezeichnet (Strichstärke unabhängig von der Größe).
/// </summary>
public static class Icons
{
    public static readonly Geometry Folder = P("M3,6.5 H9.5 L11.5,9 H21 V19 H3 Z");
    public static readonly Geometry FolderPlus = P("M3,6.5 H9.5 L11.5,9 H21 V19 H3 Z M12,11.5 V16.5 M9.5,14 H14.5");
    public static readonly Geometry Rdp = P("M3,4.5 H21 V16 H3 Z M8.5,20 H15.5 M12,16 V20");
    public static readonly Geometry Ssh = P("M3,4.5 H21 V19.5 H3 Z M7,9.5 L10,12 L7,14.5 M12,15 H16.5");
    public static readonly Geometry Web = P("M12,3 A9,9 0 1 1 11.99,3 Z M3,12 H21 M12,3 C8.5,6.5 8.5,17.5 12,21 M12,3 C15.5,6.5 15.5,17.5 12,21");
    public static readonly Geometry Play = P("M8,5 L19,12 L8,19 Z");
    public static readonly Geometry Plus = P("M12,5 V19 M5,12 H19");
    public static readonly Geometry Edit = P("M4,20 V16 L15,5 L19,9 L8,20 Z M12.5,7.5 L16.5,11.5");
    public static readonly Geometry Delete = P("M4,7 H20 M9,7 V4 H15 V7 M6,7 L7,20 H17 L18,7 M10,11 V16 M14,11 V16");
    public static readonly Geometry Copy = P("M8.5,8.5 H19.5 V19.5 H8.5 Z M5,15.5 V4.5 H15.5");
    public static readonly Geometry Eye = P("M2,12 C5,6 19,6 22,12 C19,18 5,18 2,12 Z M12,9.5 A2.5,2.5 0 1 1 11.99,9.5 Z");
    public static readonly Geometry EyeOff = P("M2,12 C5,6 19,6 22,12 C19,18 5,18 2,12 Z M12,9.5 A2.5,2.5 0 1 1 11.99,9.5 Z M4,4 L20,20");
    public static readonly Geometry Lock = P("M5,11 H19 V20.5 H5 Z M8,11 V8 A4,4 0 0 1 16,8 V11 M12,14.5 V17");
    public static readonly Geometry Search = P("M10.5,4 A6.5,6.5 0 1 1 10.49,4 Z M15.3,15.3 L20,20");
    public static readonly Geometry Star = P("M12,3 L14.6,8.9 L21,9.4 L16.1,13.6 L17.6,20 L12,16.6 L6.4,20 L7.9,13.6 L3,9.4 L9.4,8.9 Z");
    public static readonly Geometry User = P("M12,4 A4,4 0 1 1 11.99,4 Z M4.5,20.5 C5,15.5 19,15.5 19.5,20.5");
    public static readonly Geometry Key = P("M8,10 A4,4 0 1 1 7.99,10 Z M11.5,12 H21 M18,12 V15.5 M15,12 V14.5");
    public static readonly Geometry Domain = P("M3,11 L12,4 L21,11 M5.5,9.5 V20 H18.5 V9.5 M10,20 V14.5 H14 V20");
    public static readonly Geometry Host = P("M4,4.5 H20 V10 H4 Z M4,14 H20 V19.5 H4 Z M7.5,7.25 H8.5 M7.5,16.75 H8.5");
    public static readonly Geometry Link = P("M10,14 L14,10 M8.5,11.5 L6.5,13.5 A3.5,3.5 0 0 0 11.5,18.5 L13.5,16.5 M15.5,12.5 L17.5,10.5 A3.5,3.5 0 0 0 12.5,5.5 L10.5,7.5");
    public static readonly Geometry File = P("M6,3 H14 L19,8 V21 H6 Z M14,3 V8 H19");
    public static readonly Geometry FileNew = P("M6,3 H14 L19,8 V21 H6 Z M14,3 V8 H19 M12.5,11.5 V17.5 M9.5,14.5 H15.5");
    public static readonly Geometry Open = P("M3,6.5 H9.5 L11.5,9 H19 V11 M3,19 V6.5 M3,19 L6,11 H21.5 L18.5,19 Z");
    public static readonly Geometry Notes = P("M5,3.5 H19 V20.5 H5 Z M8.5,8 H15.5 M8.5,12 H15.5 M8.5,16 H12.5");
    public static readonly Geometry Info = P("M12,3 A9,9 0 1 1 11.99,3 Z M12,11 V16.5 M12,7.75 V8.25");
    public static readonly Geometry Close = P("M6,6 L18,18 M18,6 L6,18");
    public static readonly Geometry ChevronRight = P("M9,5 L16,12 L9,19");
    public static readonly Geometry Clipboard = P("M8,4.5 H5 V21 H19 V4.5 H16 M8.5,3 H15.5 V6.5 H8.5 Z");
    public static readonly Geometry Port = P("M5,5 H19 V15 H5 Z M8,15 V19 H16 V15 M9,8.5 V11.5 M12,8.5 V11.5 M15,8.5 V11.5");

    public static Geometry ForType(ConnectionType t) => t switch
    {
        ConnectionType.Rdp => Rdp,
        ConnectionType.Ssh => Ssh,
        ConnectionType.Web => Web,
        _ => File,
    };

    // Typ-Farben (auf hellem und dunklem Hintergrund lesbar)
    public static readonly IBrush FolderBrush = new SolidColorBrush(Color.Parse("#E0A43A"));
    public static readonly IBrush RdpBrush = new SolidColorBrush(Color.Parse("#3B93E6"));
    public static readonly IBrush SshBrush = new SolidColorBrush(Color.Parse("#2FB37A"));
    public static readonly IBrush WebBrush = new SolidColorBrush(Color.Parse("#9B7BF0"));
    public static readonly IBrush FavoriteBrush = new SolidColorBrush(Color.Parse("#F2B81D"));

    public static IBrush BrushForType(ConnectionType t) => t switch
    {
        ConnectionType.Rdp => RdpBrush,
        ConnectionType.Ssh => SshBrush,
        ConnectionType.Web => WebBrush,
        _ => FolderBrush,
    };

    private static Geometry P(string data) => StreamGeometry.Parse(data);
}
