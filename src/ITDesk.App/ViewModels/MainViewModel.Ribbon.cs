using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;

namespace ITDesk.App.ViewModels;

// Reiterleiste oben: jeder Reiter zeigt eine eigene Befehlsleiste.
public partial class MainViewModel
{
    public const string TabStart = "start";
    public const string TabSource = "source";
    public const string TabSession = "session";
    public const string TabTeam = "team";
    public const string TabTools = "tools";
    public const string TabHelp = "help";

    private const string DocsUrl = "https://it-desk.at/wiki/index.html";
    private const string IssuesUrl = "https://github.com/Zenutrix/IT-Desk/issues/new?template=fehler.yml";
    private const string WishUrl = "https://github.com/Zenutrix/IT-Desk/issues/new?template=funktionswunsch.yml";
    private const string WebsiteUrl = "https://it-desk.at/";
    private const string AuthorUrl = "https://schoepf-tirol.at";

    private string _ribbonTab = TabStart;

    // Gewählter Reiter, auf das Machbare korrigiert: ohne offene Datenquelle gibt es kein Start/Sitzung,
    // ohne Team-Server keinen Team-Reiter.
    public string RibbonTab => _ribbonTab switch
    {
        TabStart or TabSession when !IsOpen => TabSource,
        TabTeam when !IsServerSource => IsOpen ? TabStart : TabSource,
        var t => t,
    };

    public bool IsRibbonStart => RibbonTab == TabStart;
    public bool IsRibbonSource => RibbonTab == TabSource;
    public bool IsRibbonSession => RibbonTab == TabSession;
    public bool IsRibbonTeam => RibbonTab == TabTeam;
    public bool IsRibbonTools => RibbonTab == TabTools;
    public bool IsRibbonHelp => RibbonTab == TabHelp;

    [RelayCommand]
    private void SelectRibbonTab(string? tab)
    {
        if (tab is not (TabStart or TabSource or TabSession or TabTeam or TabTools or TabHelp)) return;
        _ribbonTab = tab;
        NotifyRibbon();
    }

    /// <summary>Alt+Buchstabe wählt einen Reiter. Gibt false zurück, wenn der Buchstabe keinen Reiter meint.</summary>
    public bool SelectRibbonTabByKey(char key)
    {
        string? tab = char.ToUpperInvariant(key) switch
        {
            'S' when IsOpen => TabStart,
            'D' => TabSource,
            'I' when IsOpen => TabSession,
            'T' when IsServerSource => TabTeam,
            'W' => TabTools,
            'H' => TabHelp,
            _ => null,
        };
        if (tab is null) return false;
        SelectRibbonTab(tab);
        return true;
    }

    partial void OnIsOpenChanged(bool value)
    {
        NotifyRibbon();
        NotifyBackup();
    }

    private void NotifyRibbon()
    {
        OnPropertyChanged(nameof(RibbonTab));
        OnPropertyChanged(nameof(IsRibbonStart));
        OnPropertyChanged(nameof(IsRibbonSource));
        OnPropertyChanged(nameof(IsRibbonSession));
        OnPropertyChanged(nameof(IsRibbonTeam));
        OnPropertyChanged(nameof(IsRibbonTools));
        OnPropertyChanged(nameof(IsRibbonHelp));
    }

    [RelayCommand]
    private void OpenHelpPage(string? which)
    {
        // Nur feste Adressen, nie etwas aus dem Parameter selbst öffnen
        var url = which switch { "docs" => DocsUrl, "issues" => IssuesUrl, "wish" => WishUrl, "website" => WebsiteUrl, "author" => AuthorUrl, _ => null };
        if (url is null) return;
        try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); }
        catch (Exception ex) { StatusText = $"Browser ließ sich nicht öffnen: {ex.Message}"; }
    }
}
