using Avalonia.Data.Converters;
using Avalonia.Media;
using ITDesk.Core;

namespace ITDesk.App.Controls;

public static class Converters
{
    public static readonly IValueConverter TypeName =
        new FuncValueConverter<ConnectionType, string>(t => ConnectionTypeInfo.DisplayName(t));

    public static readonly IValueConverter TypeIcon =
        new FuncValueConverter<ConnectionType, Geometry>(Icons.ForType);

    public static readonly IValueConverter TypeBrush =
        new FuncValueConverter<ConnectionType, IBrush>(Icons.BrushForType);

    /// <summary>Herstellerlogo eines Typs (null = eigenes Symbol).</summary>
    public static readonly IValueConverter TypeLogo =
        new FuncValueConverter<ConnectionType, IImage?>(VendorLogo.ForType);

    public static readonly IValueConverter TypeHasLogo =
        new FuncValueConverter<ConnectionType, bool>(t => VendorLogo.ForType(t) is not null);

    public static readonly IValueConverter TypeHasNoLogo =
        new FuncValueConverter<ConnectionType, bool>(t => VendorLogo.ForType(t) is null);

    /// <summary>Favoriten-Stern: gefüllt, wenn true.</summary>
    public static readonly IValueConverter FavoriteFill =
        new FuncValueConverter<bool, IBrush?>(b => b ? Icons.FavoriteBrush : null);

    public static readonly IValueConverter FavoriteStroke =
        new FuncValueConverter<bool, IBrush?>(b => b ? Icons.FavoriteBrush : null);

    /// <summary>Ordner im Baum halbfett.</summary>
    public static readonly IValueConverter FolderWeight =
        new FuncValueConverter<bool, FontWeight>(isFolder => isFolder ? FontWeight.SemiBold : FontWeight.Normal);

    public static readonly IValueConverter RevealIcon =
        new FuncValueConverter<bool, Geometry>(revealed => revealed ? Icons.EyeOff : Icons.Eye);
}
