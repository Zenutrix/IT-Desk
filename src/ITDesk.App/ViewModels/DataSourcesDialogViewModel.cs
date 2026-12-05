using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Services;
using ITDesk.Data.Server;

namespace ITDesk.App.ViewModels;

/// <summary>Was nach dem Schließen von „Datenquellen verwalten“ passieren soll.</summary>
public enum DataSourcesAction { None, Open, Edit, AddFile, NewFile, AddServer, SetupServer }

/// <summary>Zeile in „Datenquellen verwalten“.</summary>
public sealed partial class DataSourceRow : ObservableObject
{
    private readonly ServerProfile? _server;

    public DataSourceRow(string path, bool isCurrent)
    {
        Path = path;
        IsCurrent = isCurrent;
        _server = ServerProfile.TryParse(path, out var p) ? p : null;
        HasPassword = CredentialStore.Has(path);
    }

    public string Path { get; }
    public bool IsCurrent { get; }
    public bool IsServer => _server is not null;
    public bool IsFile => _server is null;
    public string Name => _server?.DisplayName ?? System.IO.Path.GetFileNameWithoutExtension(Path);
    public string Kind => _server is { } s ? $"{s.Product} · {s.Username}@{s.Host}:{s.Port}" : "Lokale Datei";
    public string Location => _server is null ? Path : $"Datenbank {_server.Database} · TLS: {TlsText(_server.Tls)}";
    public Avalonia.Media.Geometry Icon => IsServer ? Controls.Icons.Database : Controls.Icons.File;
    public Avalonia.Media.IImage? Logo => Controls.VendorLogo.ForLocation(Path);
    public bool HasLogo => Logo is not null;
    public bool HasNoLogo => !HasLogo;
    public bool IsMissing => _server is null && !File.Exists(Path);
    public bool CanRemove => !IsCurrent;
    /// <summary>Server: Verbindung ändern. Datei: neuen Speicherort wählen (nicht bei der gerade geöffneten).</summary>
    public bool CanEdit => IsServer || !IsCurrent;
    public string EditToolTip => IsServer ? "Bearbeiten (Server, Port, Datenbank, Benutzer, TLS)" : "Speicherort ändern (Datei verschoben oder umbenannt)";
    public bool CanOpen => !IsCurrent && !IsMissing;

    public string Status => IsCurrent ? "Geöffnet" : IsMissing ? "Datei nicht gefunden" : "";
    public bool HasStatus => Status.Length > 0;

    [ObservableProperty]
    public partial bool HasPassword { get; set; }

    private static string TlsText(TlsMode mode) => mode switch
    {
        TlsMode.VerifyFull => "Zertifikat prüfen",
        TlsMode.Require => "verschlüsselt",
        _ => "aus",
    };
}

/// <summary>
/// Datenquellen verwalten: Liste ordnen, öffnen, entfernen, gemerkte Passwörter löschen, neue hinzufügen.
/// Änderungen an der Liste gelten sofort; Öffnen und Hinzufügen schließen den Dialog und laufen danach im Hauptfenster.
/// </summary>
public sealed partial class DataSourcesDialogViewModel : DialogViewModel
{
    private readonly AppSettings _settings;
    private readonly string? _current;

    public DataSourcesDialogViewModel(AppSettings settings, string? current)
    {
        _settings = settings;
        _current = current;
        Reload();
    }

    public override string Title => "Datenquellen verwalten";
    public override Avalonia.Thickness ContentPadding => new(0);
    public bool CanRemember => CredentialStore.IsSupported;

    public ObservableCollection<DataSourceRow> Rows { get; } = [];
    public bool IsEmpty => Rows.Count == 0;

    public DataSourcesAction Action { get; private set; }
    public string? ActionPath { get; private set; }

    /// <summary>Hinweis unter der Liste (z. B. nach dem Entfernen).</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNotice))]
    public partial string? Notice { get; set; }

    public bool HasNotice => Notice is not null;

    private void Reload()
    {
        Rows.Clear();
        foreach (var p in _settings.DataSources)
            Rows.Add(new DataSourceRow(p, string.Equals(p, _current, StringComparison.OrdinalIgnoreCase)));
        OnPropertyChanged(nameof(IsEmpty));
    }

    private void Finish(DataSourcesAction action, string? path = null)
    {
        Action = action;
        ActionPath = path;
        ConfirmCommand.Execute(null);
    }

    [RelayCommand]
    private void Open(DataSourceRow row)
    {
        if (row.CanOpen) Finish(DataSourcesAction.Open, row.Path);
    }

    [RelayCommand]
    private void Edit(DataSourceRow row)
    {
        if (row.CanEdit) Finish(DataSourcesAction.Edit, row.Path);
    }

    [RelayCommand] private void AddFile() => Finish(DataSourcesAction.AddFile);
    [RelayCommand] private void NewFile() => Finish(DataSourcesAction.NewFile);
    [RelayCommand] private void AddServer() => Finish(DataSourcesAction.AddServer);
    [RelayCommand] private void SetupServer() => Finish(DataSourcesAction.SetupServer);

    [RelayCommand]
    private void Remove(DataSourceRow row)
    {
        if (!row.CanRemove) return;
        _settings.RemoveSource(row.Path);
        CredentialStore.Forget(row.Path);
        Reload();
        Notice = row.IsServer
            ? $"„{row.Name}“ entfernt. Die Datenbank auf dem Server bleibt unverändert."
            : $"„{row.Name}“ entfernt. Die Datei selbst wurde nicht gelöscht.";
    }

    [RelayCommand]
    private void ForgetPassword(DataSourceRow row)
    {
        CredentialStore.Forget(row.Path);
        row.HasPassword = false;
        Notice = $"Gemerktes Passwort für „{row.Name}“ gelöscht – beim nächsten Öffnen wird wieder gefragt.";
    }

    [RelayCommand]
    private void MoveUp(DataSourceRow row) => Move(row, -1);

    [RelayCommand]
    private void MoveDown(DataSourceRow row) => Move(row, +1);

    private void Move(DataSourceRow row, int delta)
    {
        var i = _settings.DataSources.FindIndex(p => string.Equals(p, row.Path, StringComparison.OrdinalIgnoreCase));
        var j = i + delta;
        if (i < 0 || j < 0 || j >= _settings.DataSources.Count) return;
        (_settings.DataSources[i], _settings.DataSources[j]) = (_settings.DataSources[j], _settings.DataSources[i]);
        _settings.Save();
        Rows.Move(i, j);
        Notice = null;
    }

    /// <summary>Datei im Explorer/Finder bzw. Dateimanager zeigen.</summary>
    [RelayCommand]
    private void ShowInFolder(DataSourceRow row)
    {
        if (!row.IsFile) return;
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo("explorer.exe") { ArgumentList = { "/select," + row.Path } });
            else if (OperatingSystem.IsMacOS())
                Process.Start(new ProcessStartInfo("open") { ArgumentList = { "-R", row.Path } });
            else
                Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { System.IO.Path.GetDirectoryName(row.Path) ?? "." } });
        }
        catch (Exception ex)
        {
            Notice = $"Ordner konnte nicht geöffnet werden: {ex.Message}";
        }
    }
}
