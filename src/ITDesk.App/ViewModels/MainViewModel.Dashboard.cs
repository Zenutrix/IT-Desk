using System.Globalization;
using Avalonia.Media;
using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;

namespace ITDesk.App.ViewModels;

/// <summary>Übersichtsseite (Dashboard): Kennzahlen der Datenquelle bzw. des gewählten Ordners.</summary>
public partial class MainViewModel
{
    private DashboardStats _stats = new(0, 0, 0, [], []);

    /// <summary>Dashboard statt Detailansicht: nichts oder ein Ordner gewählt.</summary>
    public bool ShowDashboard => SelectedEntry is null || IsMultiSelection;

    public bool DashboardIsFolder => SelectedFolder is not null && !IsMultiSelection;
    public string DashboardTitle => DashboardIsFolder ? SelectedFolder!.Name : DataSourceName;
    public string DashboardSubtitle => DashboardIsFolder ? "Ordner mit allen Unterordnern" : SourceKindText;

    public string StatEntries => _stats.Entries.ToString(CultureInfo.CurrentCulture);
    public string StatFolders => _stats.Folders.ToString(CultureInfo.CurrentCulture);
    public string StatFavorites => _stats.Favorites.ToString(CultureInfo.CurrentCulture);
    public string StatOpenSessions => Tabs.Count(t => t.CanClose).ToString(CultureInfo.CurrentCulture);
    public string StatEntriesLabel => _stats.Entries == 1 ? "Eintrag" : "Einträge";
    public string StatFoldersLabel => DashboardIsFolder ? "Unterordner" : "Ordner";
    public string StatOpenSessionsLabel => "Offene Sitzungen";
    public string NewFolderButtonText => DashboardIsFolder ? "Unterordner" : "Ordner";

    public IReadOnlyList<DashboardTypeRow> DashboardTypes { get; private set; } = [];
    public IReadOnlyList<DashboardRecentRow> DashboardRecent { get; private set; } = [];
    public bool HasDashboardTypes => DashboardTypes.Count > 0;
    public bool HasDashboardRecent => DashboardRecent.Count > 0;

    private static readonly string[] DashboardProperties =
    [
        nameof(ShowDashboard), nameof(DashboardIsFolder), nameof(DashboardTitle), nameof(DashboardSubtitle),
        nameof(StatEntries), nameof(StatFolders), nameof(StatFavorites), nameof(StatOpenSessions),
        nameof(StatEntriesLabel), nameof(StatFoldersLabel), nameof(NewFolderButtonText), nameof(DashboardTypes), nameof(DashboardRecent),
        nameof(HasDashboardTypes), nameof(HasDashboardRecent),
    ];

    /// <summary>Kennzahlen neu berechnen (nach Änderungen am Baum, Auswahlwechsel, Tabs).</summary>
    private void RefreshDashboard()
    {
        var folderId = DashboardIsFolder ? SelectedFolder!.Id : (Guid?)null;
        _stats = DashboardStats.Compute(_entries.Values, _folders.Values, folderId);
        var max = _stats.ByType.Count == 0 ? 1 : _stats.ByType[0].Count;
        DashboardTypes = _stats.ByType.Take(8)
            .Select(t => new DashboardTypeRow(Controls.Icons.ForType(t.Type), Controls.Icons.BrushForType(t.Type),
                ConnectionTypeInfo.DisplayName(t.Type), t.Count, Math.Max(4, 160.0 * t.Count / max), Controls.VendorLogo.ForType(t.Type)))
            .ToList();
        DashboardRecent = _stats.Recent
            .Select(e => new DashboardRecentRow(e.Id, e.Name, Controls.Icons.ForType(e.Type), Controls.Icons.BrushForType(e.Type),
                FolderPathOf(e.FolderId), RelativeTime(e.UpdatedAt),
                string.IsNullOrEmpty(e.Icon) ? Controls.VendorLogo.ForEntry(e) : null))
            .ToList();
        foreach (var name in DashboardProperties) OnPropertyChanged(name);
    }

    private string FolderPathOf(Guid? folderId)
    {
        var parts = new List<string>();
        var seen = new HashSet<Guid>();
        for (var id = folderId; id is { } f && _folders.TryGetValue(f, out var folder) && seen.Add(f); id = folder.ParentId)
            parts.Insert(0, folder.Name);
        return parts.Count == 0 ? "Oberste Ebene" : string.Join(" › ", parts);
    }

    private static string RelativeTime(DateTimeOffset when)
    {
        var days = (DateTime.Today - when.LocalDateTime.Date).Days;
        return days switch
        {
            <= 0 => "heute",
            1 => "gestern",
            < 7 => $"vor {days} Tagen",
            _ => when.LocalDateTime.ToString("d. MMM yyyy", CultureInfo.GetCultureInfo("de-DE")),
        };
    }

    /// <summary>Klick auf „Zuletzt geändert“: Eintrag im Baum auswählen.</summary>
    [RelayCommand]
    private void OpenRecent(Guid id)
    {
        if (!_entries.TryGetValue(id, out var entry)) return;
        if (FilterText.Length > 0) FilterText = "";
        ExpandPathTo(entry.FolderId);
        RebuildTree();
        SelectById(id);
    }
}

public sealed record DashboardTypeRow(Geometry Icon, IBrush Brush, string Name, int Count, double BarWidth, IImage? Logo = null)
{
    public bool HasLogo => Logo is not null;
}

public sealed record DashboardRecentRow(Guid Id, string Name, Geometry Icon, IBrush Brush, string Path, string When, IImage? Logo = null)
{
    public bool HasLogo => Logo is not null;
}
