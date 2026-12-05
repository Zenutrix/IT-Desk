using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;

namespace ITDesk.App.ViewModels;

/// <summary>Wake-on-LAN und Netzwerkprüfung für Einträge (Kontextmenü, vor dem Verbinden).</summary>
public partial class MainViewModel
{
    public bool SelectedHasWol => WakeOnLan.ParseMac(SingleEntry?.Entry.Get(EntryOptions.WolMac)) is not null;

    [RelayCommand]
    private async Task WakeSelected()
    {
        if (SingleEntry?.Entry is { } entry) await WakeAsync(entry);
    }

    /// <summary>Magic Packet senden; false bei Fehler (Meldung in der Statuszeile).</summary>
    private async Task<bool> WakeAsync(Entry entry)
    {
        if (WakeOnLan.ParseMac(entry.Get(EntryOptions.WolMac)) is not { } mac) return true;
        var target = WakeOnLan.ParseBroadcast(entry.Get(EntryOptions.WolBroadcast));
        if (target is null) { StatusText = "Ungültige Broadcast-Adresse für Wake-on-LAN."; return false; }
        try
        {
            await WakeOnLan.SendAsync(mac, target);
            StatusText = $"„{entry.Name}“ wird aufgeweckt ({WakeOnLan.FormatMac(mac)}). Der Start kann etwas dauern.";
            return true;
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or InvalidOperationException)
        {
            StatusText = $"Wake-on-LAN fehlgeschlagen: {ex.Message}";
            return false;
        }
    }

    [RelayCommand]
    private async Task CheckNetwork()
    {
        if (SingleEntry?.Entry is not { Host.Length: > 0 } entry) return;
        var port = entry.Port ?? ConnectionTypeInfo.DefaultPort(entry.Type);
        var dlg = new NetworkCheckDialogViewModel(entry.Name, entry.Host!, port is > 0 ? port : null);
        try { await ShowDialogAsync(dlg); }
        finally { dlg.Stop(); }
    }
}
