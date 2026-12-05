using Avalonia;
using Avalonia.Media;
using ITDesk.Data.Server;

namespace ITDesk.App.Controls;

/// <summary>Original-Logos der Datenbankserver (aus <c>VendorLogos.axaml</c>).</summary>
public static class VendorLogo
{
    public static IImage? For(ServerKind? kind)
    {
        if (kind is null || Application.Current is not { } app) return null;
        var key = kind == ServerKind.SqlServer ? "SqlServerLogo" : "PostgreSqlLogo";
        return app.TryGetResource(key, null, out var value) ? value as IImage : null;
    }

    /// <summary>Logo zu einer gespeicherten Adresse (z. B. <c>postgresql://…</c>); null bei lokalen Dateien.</summary>
    public static IImage? ForLocation(string? location) =>
        ServerProfile.TryParse(location, out var p) ? For(p.Kind) : null;
}
