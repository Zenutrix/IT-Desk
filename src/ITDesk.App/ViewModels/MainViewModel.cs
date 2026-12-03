using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Services;
using ITDesk.Core;
using ITDesk.Data.Sqlite;
using ITDesk.Protocols.Rdp;
using ITDesk.Protocols.Ssh;
using ITDesk.Protocols.Web;

namespace ITDesk.App.ViewModels;

public partial class MainViewModel : ViewModelBase
{
    private static readonly TimeSpan ClipboardLifetime = TimeSpan.FromSeconds(30);
    private static readonly StringComparer NameComparer = StringComparer.Create(System.Globalization.CultureInfo.GetCultureInfo("de-DE"), true);

    private readonly AppSettings _settings = AppSettings.Load();
    private readonly Dictionary<ConnectionType, IConnectionLauncher> _launchers = new IConnectionLauncher[]
        { new ExternalRdpLauncher(), new ExternalSshLauncher(), new BrowserLauncher() }.ToDictionary(l => l.Type);

    private IDataSource? _source;
    private readonly Dictionary<Guid, Folder> _folders = [];
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly HashSet<Guid> _expanded = [];
    private CancellationTokenSource? _clipboardClear;
    private readonly SemaphoreSlim _dialogGate = new(1, 1);

    public MainViewModel()
    {
        Overview = new OverviewTabViewModel(this);
        Tabs.Add(Overview);
        SelectedTab = Overview;
        RefreshRecent();
        ApplyTheme(_settings.Theme);
    }

    /// <summary>Bekannte SSH-Host-Schlüssel (pro Benutzer und Rechner).</summary>
    public KnownHostsStore KnownHosts { get; } = new(KnownHostsStore.DefaultPath);

    public OverviewTabViewModel Overview { get; }
    public ObservableCollection<TabViewModel> Tabs { get; } = [];

    [ObservableProperty]
    public partial TabViewModel? SelectedTab { get; set; }

    private IEnumerable<SshTabViewModel> SessionTabs => Tabs.OfType<SshTabViewModel>();

    [RelayCommand]
    private void SetTheme(string theme)
    {
        _settings.Theme = theme;
        _settings.Save();
        ApplyTheme(theme);
    }

    private static void ApplyTheme(string theme)
    {
        if (Avalonia.Application.Current is { } app)
            app.RequestedThemeVariant = theme switch
            {
                "Light" => Avalonia.Styling.ThemeVariant.Light,
                "Dark" => Avalonia.Styling.ThemeVariant.Dark,
                _ => Avalonia.Styling.ThemeVariant.Default,
            };
    }

    public IUiHost? Host { get; set; }

    public ObservableCollection<NodeViewModel> Nodes { get; } = [];
    public ObservableCollection<RecentFileViewModel> RecentFiles { get; } = [];
    public IReadOnlyList<ConnectionType> ConnectionTypes { get; } = Enum.GetValues<ConnectionType>();
    public string AppVersion => "IT-Desk 0.1.0";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsClosed), nameof(WindowTitle))]
    [NotifyCanExecuteChangedFor(nameof(LockCommand), nameof(NewFolderCommand), nameof(NewEntryCommand))]
    public partial bool IsOpen { get; set; }

    public bool IsClosed => !IsOpen;
    public bool HasRecentFiles => RecentFiles.Count > 0;
    public bool IsTreeEmpty => _folders.Count == 0 && _entries.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(WindowTitle))]
    public partial string DataSourceName { get; set; } = "";

    [ObservableProperty]
    public partial string DataSourceLocation { get; set; } = "";

    public string WindowTitle => IsOpen ? $"{DataSourceName} – IT-Desk" : "IT-Desk";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(SelectedEntry), nameof(SelectedFolder), nameof(HasSelection), nameof(NothingSelected))]
    [NotifyCanExecuteChangedFor(nameof(EditCommand), nameof(DeleteCommand), nameof(ConnectCommand), nameof(CopyHostCommand),
        nameof(CopyUsernameCommand), nameof(CopyPasswordCommand), nameof(CopyDomainCommand), nameof(TogglePasswordCommand), nameof(ToggleFavoriteCommand),
        nameof(ConnectExternalCommand))]
    public partial NodeViewModel? SelectedNode { get; set; }

    public EntryNodeViewModel? SelectedEntry => SelectedNode as EntryNodeViewModel;
    public FolderNodeViewModel? SelectedFolder => SelectedNode as FolderNodeViewModel;
    public bool HasSelection => SelectedNode is not null;
    public bool NothingSelected => SelectedNode is null;

    partial void OnSelectedNodeChanged(NodeViewModel? value) => RevealedPassword = null;

    [ObservableProperty]
    public partial string FilterText { get; set; } = "";

    partial void OnFilterTextChanged(string value) => RebuildTree();

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordDisplay), nameof(IsPasswordRevealed))]
    public partial string? RevealedPassword { get; set; }

    public bool IsPasswordRevealed => RevealedPassword is not null;
    public string PasswordDisplay => RevealedPassword ?? "••••••••••";

    [ObservableProperty]
    public partial string StatusText { get; set; } = "Bereit";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EntryCountText))]
    public partial int EntryCount { get; set; }

    public string EntryCountText => EntryCount == 1 ? "1 Eintrag" : $"{EntryCount} Einträge";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDialog))]
    public partial DialogViewModel? Dialog { get; set; }

    public bool HasDialog => Dialog is not null;

    [ObservableProperty]
    public partial ConnectionType QuickConnectType { get; set; } = ConnectionType.Rdp;

    [ObservableProperty]
    public partial string QuickConnectTarget { get; set; } = "";

    // ---- Start / Datei -------------------------------------------------------------------

    /// <summary>Beim Start: Datei aus der Befehlszeile öffnen (z. B. Doppelklick auf .itdesk).</summary>
    public async Task InitializeAsync(string[] args)
    {
        var file = args.FirstOrDefault(a => a.EndsWith(ItDeskFile.Extension, StringComparison.OrdinalIgnoreCase) && File.Exists(a));
        if (file is not null) await OpenPathAsync(Path.GetFullPath(file));
    }

    [RelayCommand]
    private async Task NewFile()
    {
        if (Host is null) return;
        var path = await Host.PickSaveFileAsync("Verbindungen" + ItDeskFile.Extension);
        if (path is null) return;
        if (!path.EndsWith(ItDeskFile.Extension, StringComparison.OrdinalIgnoreCase)) path += ItDeskFile.Extension;
        if (File.Exists(path))
        {
            StatusText = "Die Datei existiert bereits – bitte über „Öffnen“ laden.";
            return;
        }

        var dlg = PasswordDialogViewModel.ForCreate(path);
        if (!await ShowDialogAsync(dlg)) return;

        try
        {
            StatusText = "Datei wird angelegt …";
            var file = await ItDeskFile.CreateAsync(path, dlg.Password);
            await AttachAsync(file);
            StatusText = $"Neue Datei {file.DisplayName} angelegt.";
        }
        catch (Exception ex)
        {
            StatusText = $"Anlegen fehlgeschlagen: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task OpenFile()
    {
        if (Host is null) return;
        var path = await Host.PickOpenFileAsync();
        if (path is not null) await OpenPathAsync(path);
    }

    [RelayCommand]
    private Task OpenRecent(string path) => OpenPathAsync(path);

    private async Task OpenPathAsync(string path)
    {
        if (!File.Exists(path))
        {
            StatusText = $"Datei nicht gefunden: {path}";
            _settings.RecentFiles.Remove(path);
            _settings.Save();
            RefreshRecent();
            return;
        }

        ItDeskFile? opened = null;
        var dlg = PasswordDialogViewModel.ForUnlock(path, async pw =>
        {
            try
            {
                opened = await ItDeskFile.OpenAsync(path, pw);
                return null;
            }
            catch (WrongPasswordException) { return "Falsches Master-Passwort."; }
            catch (Exception ex) { return ex.Message; }
        });

        if (!await ShowDialogAsync(dlg) || opened is null) return;
        await AttachAsync(opened);
        StatusText = $"{opened.DisplayName} geöffnet.";
    }

    private async Task AttachAsync(IDataSource source)
    {
        await CloseSourceAsync();
        _source = source;
        _folders.Clear();
        _entries.Clear();
        foreach (var f in await source.GetFoldersAsync()) _folders[f.Id] = f;
        foreach (var e in await source.GetEntriesAsync()) _entries[e.Id] = e;

        DataSourceName = source.DisplayName;
        DataSourceLocation = source.Location;
        FilterText = "";
        IsOpen = true;
        RebuildTree();

        _settings.AddRecent(source.Location);
        RefreshRecent();
    }

    private bool CanUseSource() => IsOpen;

    [RelayCommand(CanExecute = nameof(CanUseSource))]
    private async Task Lock()
    {
        if (!await ConfirmCloseSessionsAsync("Sperren")) return;
        var path = _source?.Location;
        await CloseSourceAsync();
        StatusText = "Gesperrt.";
        if (path is not null) await OpenPathAsync(path);
    }

    [RelayCommand]
    private async Task CloseFile()
    {
        if (!await ConfirmCloseSessionsAsync("Schließen")) return;
        await CloseSourceAsync();
        StatusText = "Datei geschlossen.";
    }

    private async Task CloseSourceAsync()
    {
        CloseAllSessions();
        if (_source is not null) await _source.DisposeAsync();
        _source = null;
        _folders.Clear();
        _entries.Clear();
        _expanded.Clear();
        Nodes.Clear();
        SelectedNode = null;
        RevealedPassword = null;
        IsOpen = false;
        EntryCount = 0;
        DataSourceName = "";
        DataSourceLocation = "";
    }

    private void RefreshRecent()
    {
        RecentFiles.Clear();
        foreach (var p in _settings.RecentFiles.Where(File.Exists)) RecentFiles.Add(new RecentFileViewModel(p));
        OnPropertyChanged(nameof(HasRecentFiles));
    }

    // ---- Baum -------------------------------------------------------------------------

    private void RebuildTree()
    {
        var selectedId = SelectedNode?.Id;
        var filter = FilterText.Trim();
        var filtering = filter.Length > 0;

        var foldersByParent = _folders.Values.ToLookup(f => f.ParentId is { } p && _folders.ContainsKey(p) ? p : (Guid?)null);
        var entriesByFolder = _entries.Values.ToLookup(e => e.FolderId is { } f && _folders.ContainsKey(f) ? f : (Guid?)null);

        NodeViewModel? toSelect = null;

        void AddChildren(Guid? parentId, FolderNodeViewModel? parentNode, ICollection<NodeViewModel> target, bool parentMatched)
        {
            foreach (var folder in foldersByParent[parentId].OrderBy(f => f.Name, NameComparer))
            {
                var node = new FolderNodeViewModel(folder, parentNode) { ExpandedChanged = OnExpandedChanged };
                var matched = parentMatched || (filtering && EntryNodeViewModel.Contains(folder.Name, filter));
                AddChildren(folder.Id, node, node.Children, matched);
                CountTotals(node);
                if (filtering && !matched && node.Children.Count == 0) continue;
                node.IsExpanded = filtering ? node.Children.Count > 0 : _expanded.Contains(folder.Id);
                target.Add(node);
                if (node.Id == selectedId) toSelect = node;
            }

            foreach (var entry in entriesByFolder[parentId].OrderBy(e => e.Name, NameComparer))
            {
                var node = new EntryNodeViewModel(entry, parentNode);
                if (filtering && !parentMatched && !node.Matches(filter)) continue;
                target.Add(node);
                if (node.Id == selectedId) toSelect = node;
            }
        }

        Nodes.Clear();
        AddChildren(null, null, Nodes, false);
        EntryCount = _entries.Count;
        OnPropertyChanged(nameof(IsTreeEmpty));
        SelectedNode = toSelect;
    }

    private static void CountTotals(FolderNodeViewModel node)
    {
        node.TotalEntries = node.Children.OfType<EntryNodeViewModel>().Count() + node.Children.OfType<FolderNodeViewModel>().Sum(f => f.TotalEntries);
        node.TotalFolders = node.Children.OfType<FolderNodeViewModel>().Sum(f => 1 + f.TotalFolders);
    }

    private void OnExpandedChanged(Guid id, bool expanded)
    {
        if (FilterText.Length > 0) return; // Suchergebnisse verändern den gespeicherten Zustand nicht
        if (expanded) _expanded.Add(id); else _expanded.Remove(id);
    }

    private void ExpandPathTo(Guid? folderId)
    {
        while (folderId is { } id && _folders.TryGetValue(id, out var f))
        {
            _expanded.Add(id);
            folderId = f.ParentId;
        }
    }

    private void SelectById(Guid id)
    {
        static NodeViewModel? Find(IEnumerable<NodeViewModel> nodes, Guid id)
        {
            foreach (var n in nodes)
            {
                if (n.Id == id) return n;
                if (Find(n.Children, id) is { } hit) return hit;
            }
            return null;
        }
        SelectedNode = Find(Nodes, id);
    }

    /// <summary>Ordnerliste für Auswahlfelder; <paramref name="exclude"/> samt Unterordnern wird ausgelassen.</summary>
    private List<FolderOption> BuildFolderOptions(Guid? exclude = null)
    {
        var result = new List<FolderOption> { FolderOption.Root };
        var byParent = _folders.Values.ToLookup(f => f.ParentId is { } p && _folders.ContainsKey(p) ? p : (Guid?)null);

        void Walk(Guid? parent, string prefix, int depth)
        {
            foreach (var f in byParent[parent].OrderBy(f => f.Name, NameComparer))
            {
                if (f.Id == exclude) continue;
                var path = prefix.Length == 0 ? f.Name : $"{prefix}\\{f.Name}";
                result.Add(new FolderOption(f.Id, path, depth + 1));
                Walk(f.Id, path, depth + 1);
            }
        }
        Walk(null, "", 0);
        return result;
    }

    /// <summary>Ordner, in den neue Elemente kommen: ausgewählter Ordner oder Ordner der ausgewählten Sitzung.</summary>
    private Guid? CurrentFolderId => SelectedNode switch
    {
        FolderNodeViewModel f => f.Id,
        EntryNodeViewModel e => e.Entry.FolderId,
        _ => null,
    };

    // ---- Bearbeiten ---------------------------------------------------------------------

    [RelayCommand(CanExecute = nameof(CanUseSource))]
    private async Task NewFolder()
    {
        if (_source is null) return;
        var options = BuildFolderOptions();
        var dlg = new FolderDialogViewModel(true, "", options, options.First(o => o.Id == CurrentFolderId));
        if (!await ShowDialogAsync(dlg)) return;

        var folder = new Folder { Name = dlg.Name.Trim(), ParentId = dlg.SelectedParent.Id };
        await SaveAndRefresh(async () => await _source.SaveFolderAsync(folder), () => _folders[folder.Id] = folder, folder.ParentId, folder.Id);
        StatusText = $"Ordner „{folder.Name}“ angelegt.";
    }

    [RelayCommand(CanExecute = nameof(CanUseSource))]
    private async Task NewEntry(ConnectionType type)
    {
        if (_source is null) return;
        var entry = new Entry { Type = type, FolderId = CurrentFolderId };
        var options = BuildFolderOptions();
        var dlg = new EntryDialogViewModel(entry, true, options, options.First(o => o.Id == entry.FolderId));
        if (!await ShowDialogAsync(dlg)) return;

        await SaveAndRefresh(async () => await _source.SaveEntryAsync(entry, dlg.PasswordChange), () => _entries[entry.Id] = entry, entry.FolderId, entry.Id);
        StatusText = $"Sitzung „{entry.Name}“ angelegt.";
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task Edit()
    {
        if (_source is null) return;
        switch (SelectedNode)
        {
            case EntryNodeViewModel e:
            {
                var copy = e.Entry.Clone();
                var options = BuildFolderOptions();
                var dlg = new EntryDialogViewModel(copy, false, options, options.FirstOrDefault(o => o.Id == copy.FolderId) ?? FolderOption.Root);
                if (!await ShowDialogAsync(dlg)) return;
                await SaveAndRefresh(async () => await _source.SaveEntryAsync(copy, dlg.PasswordChange), () => _entries[copy.Id] = copy, copy.FolderId, copy.Id);
                StatusText = $"Sitzung „{copy.Name}“ gespeichert.";
                break;
            }
            case FolderNodeViewModel f:
            {
                var copy = f.Folder.Clone();
                var options = BuildFolderOptions(exclude: copy.Id);
                var dlg = new FolderDialogViewModel(false, copy.Name, options, options.FirstOrDefault(o => o.Id == copy.ParentId) ?? FolderOption.Root);
                if (!await ShowDialogAsync(dlg)) return;
                copy.Name = dlg.Name.Trim();
                copy.ParentId = dlg.SelectedParent.Id;
                await SaveAndRefresh(async () => await _source.SaveFolderAsync(copy), () => _folders[copy.Id] = copy, copy.ParentId, copy.Id);
                StatusText = $"Ordner „{copy.Name}“ gespeichert.";
                break;
            }
        }
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task Delete()
    {
        if (_source is null || SelectedNode is null) return;
        var node = SelectedNode;
        var message = node is FolderNodeViewModel f && (f.TotalEntries + f.TotalFolders) > 0
            ? $"Den Ordner „{f.Name}“ mit {f.Summary} wirklich löschen?"
            : $"„{node.Name}“ wirklich löschen?";
        if (!await ShowDialogAsync(new ConfirmDialogViewModel("Löschen", message, "Löschen", danger: true))) return;

        try
        {
            if (node is FolderNodeViewModel folder)
            {
                await _source.DeleteFolderAsync(folder.Id);
                // Unterbaum lokal entfernen
                var ids = new HashSet<Guid> { folder.Id };
                bool added;
                do
                {
                    added = false;
                    foreach (var sub in _folders.Values.Where(x => x.ParentId is { } p && ids.Contains(p) && !ids.Contains(x.Id)).ToList())
                        added |= ids.Add(sub.Id);
                } while (added);
                foreach (var id in ids) _folders.Remove(id);
                foreach (var e in _entries.Values.Where(e => e.FolderId is { } fid && ids.Contains(fid)).ToList()) _entries.Remove(e.Id);
            }
            else
            {
                await _source.DeleteEntryAsync(node.Id);
                _entries.Remove(node.Id);
            }
            SelectedNode = null;
            RebuildTree();
            StatusText = $"„{node.Name}“ gelöscht.";
        }
        catch (Exception ex)
        {
            StatusText = $"Löschen fehlgeschlagen: {ex.Message}";
        }
    }

    private bool HasEntry() => SelectedNode is EntryNodeViewModel;

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private async Task ToggleFavorite()
    {
        if (_source is null || SelectedEntry is not { } node) return;
        var copy = node.Entry.Clone();
        copy.IsFavorite = !copy.IsFavorite;
        await SaveAndRefresh(async () => await _source.SaveEntryAsync(copy, PasswordChange.Keep), () => _entries[copy.Id] = copy, copy.FolderId, copy.Id);
    }

    private async Task SaveAndRefresh(Func<Task> save, Action apply, Guid? parentToExpand, Guid select)
    {
        try
        {
            await save();
            apply();
            ExpandPathTo(parentToExpand);
            RebuildTree();
            SelectById(select);
        }
        catch (Exception ex)
        {
            StatusText = $"Speichern fehlgeschlagen: {ex.Message}";
        }
    }

    // ---- Verbinden & Zwischenablage ------------------------------------------------------

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private async Task Connect()
    {
        if (SelectedEntry is { } node) await LaunchAsync(node.Entry);
    }

    private bool IsSshEntry() => SelectedNode is EntryNodeViewModel { Entry.Type: ConnectionType.Ssh };

    /// <summary>SSH im System-Terminal statt im eingebetteten Tab öffnen.</summary>
    [RelayCommand(CanExecute = nameof(IsSshEntry))]
    private async Task ConnectExternal()
    {
        if (SelectedEntry is { } node) await LaunchAsync(node.Entry, external: true);
    }

    [RelayCommand]
    private async Task QuickConnect()
    {
        var target = QuickConnectTarget.Trim();
        if (target.Length == 0) { StatusText = "Bitte Host oder URL eingeben."; return; }
        var entry = new Entry { Name = target, Type = QuickConnectType };
        if (QuickConnectType == ConnectionType.Web) entry.Url = target;
        else if (QuickConnectType == ConnectionType.Ssh)
        {
            if (!SshTarget.TryParse(target, out var user, out var host, out var port))
            {
                StatusText = "Ungültiges Ziel – Format: [benutzer@]host[:port]";
                return;
            }
            (entry.Username, entry.Host, entry.Port) = (user, host, port);
        }
        else entry.Host = target;
        await LaunchAsync(entry);
    }

    private async Task LaunchAsync(Entry entry, bool external = false)
    {
        try
        {
            var password = entry.HasPassword && _source is not null ? await _source.GetPasswordAsync(entry.Id) : null;
            if (entry.Type == ConnectionType.Ssh && !external)
            {
                OpenSshTab(entry, password);
                return;
            }
            var result = await _launchers[entry.Type].LaunchAsync(entry, password);
            if (result.CopyPasswordToClipboard && password is not null) await CopySensitiveAsync(password);
            StatusText = result.Message;
        }
        catch (Exception ex)
        {
            StatusText = $"Verbindung fehlgeschlagen: {ex.Message}";
        }
    }

    private void OpenSshTab(Entry entry, string? password)
    {
        if (!LaunchGuard.IsSafeHost(entry.Host)) { StatusText = "Ungültiger oder fehlender Host."; return; }
        var entryId = _entries.ContainsKey(entry.Id) ? entry.Id : (Guid?)null;
        var tab = new SshTabViewModel(this, entryId, entry.Name, entry.Host!, entry.Port, entry.Username, password);
        Tabs.Add(tab);
        SelectedTab = tab;
        StatusText = $"SSH-Sitzung „{entry.Name}“ geöffnet.";
        _ = tab.StartAsync();
    }

    public void CloseTab(TabViewModel tab)
    {
        if (!tab.CanClose) return;
        var index = Tabs.IndexOf(tab);
        if (index < 0) return;
        tab.Dispose();
        Tabs.RemoveAt(index);
        if (SelectedTab is null || SelectedTab == tab) SelectedTab = Tabs[Math.Min(index, Tabs.Count - 1)];
    }

    [RelayCommand]
    private void NextTab() => SwitchTab(+1);

    [RelayCommand]
    private void PreviousTab() => SwitchTab(-1);

    private void SwitchTab(int delta)
    {
        if (Tabs.Count < 2) return;
        var index = SelectedTab is null ? 0 : Tabs.IndexOf(SelectedTab);
        SelectedTab = Tabs[(index + delta + Tabs.Count) % Tabs.Count];
    }

    /// <summary>Alle eingebetteten Sitzungen trennen und schließen.</summary>
    public void CloseAllSessions()
    {
        foreach (var tab in Tabs.Where(t => t.CanClose).ToList())
        {
            tab.Dispose();
            Tabs.Remove(tab);
        }
        SelectedTab = Overview;
    }

    private async Task<bool> ConfirmCloseSessionsAsync(string action)
    {
        var active = SessionTabs.Count(t => t.State is SessionState.Connected or SessionState.Connecting);
        if (active == 0) return true;
        var text = active == 1 ? "Eine Sitzung ist noch verbunden und wird getrennt." : $"{active} Sitzungen sind noch verbunden und werden getrennt.";
        return await ShowDialogAsync(new ConfirmDialogViewModel(action, text, $"{action} und trennen", danger: true, Controls.Icons.Ssh));
    }

    /// <summary>Im Anmeldedialog eingegebenes Passwort in der Sitzung speichern.</summary>
    public async Task SaveSessionPasswordAsync(Guid entryId, string password)
    {
        if (_source is null || !_entries.TryGetValue(entryId, out var entry)) return;
        var copy = entry.Clone();
        await SaveAndRefresh(async () => await _source.SaveEntryAsync(copy, PasswordChange.Set(password)), () => _entries[copy.Id] = copy, copy.FolderId, SelectedNode?.Id ?? copy.Id);
        StatusText = $"Passwort für „{copy.Name}“ gespeichert.";
    }

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private Task CopyHost() => CopyPlain(SelectedEntry?.Entry.Target, "Host");

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private Task CopyUsername() => CopyPlain(SelectedEntry?.Entry.Username, "Benutzername");

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private Task CopyDomain() => CopyPlain(SelectedEntry?.Entry.Domain, "Domäne");

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private async Task CopyPassword()
    {
        if (_source is null || SelectedEntry is not { HasPassword: true } node) { StatusText = "Kein Passwort hinterlegt."; return; }
        var pw = await _source.GetPasswordAsync(node.Id);
        if (pw is null) return;
        await CopySensitiveAsync(pw);
        StatusText = $"Passwort kopiert – wird in {ClipboardLifetime.TotalSeconds:0} s aus der Zwischenablage gelöscht.";
    }

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private async Task TogglePassword()
    {
        if (RevealedPassword is not null) { RevealedPassword = null; return; }
        if (_source is null || SelectedEntry is not { HasPassword: true } node) return;
        RevealedPassword = await _source.GetPasswordAsync(node.Id);
    }

    [RelayCommand]
    private void OpenUrl()
    {
        if (BrowserLauncher.Normalize(SelectedEntry?.Url) is { } uri)
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
    }

    [RelayCommand]
    private void FocusSearch() => Host?.FocusSearch();

    [RelayCommand]
    private void ClearFilter() => FilterText = "";

    private async Task CopyPlain(string? value, string what)
    {
        if (Host is null || string.IsNullOrEmpty(value)) { StatusText = $"{what}: nichts zu kopieren."; return; }
        await Host.SetClipboardTextAsync(value);
        StatusText = $"{what} kopiert.";
    }

    /// <summary>Kopiert ein Geheimnis und löscht es nach 30 s wieder, falls es noch in der Zwischenablage liegt.</summary>
    private async Task CopySensitiveAsync(string secret)
    {
        if (Host is null) return;
        await Host.SetClipboardTextAsync(secret);
        _clipboardClear?.Cancel();
        _clipboardClear = new CancellationTokenSource();
        _ = ClearClipboardLaterAsync(Host, secret, _clipboardClear.Token);
    }

    private static async Task ClearClipboardLaterAsync(IUiHost host, string secret, CancellationToken ct)
    {
        try
        {
            await Task.Delay(ClipboardLifetime, ct);
            if (await host.GetClipboardTextAsync() == secret) await host.SetClipboardTextAsync(null);
        }
        catch (OperationCanceledException) { /* neuer Kopiervorgang */ }
        catch (Exception) { /* Zwischenablage nicht verfügbar */ }
    }

    // ---- Dialoge --------------------------------------------------------------------------

    /// <summary>Zeigt einen Dialog; gleichzeitige Anfragen (z. B. mehrerer Sitzungen) werden nacheinander angezeigt.</summary>
    public async Task<bool> ShowDialogAsync(DialogViewModel dialog)
    {
        await _dialogGate.WaitAsync();
        Dialog = dialog;
        try { return await dialog.Result; }
        finally
        {
            Dialog = null;
            _dialogGate.Release();
        }
    }

    public void CancelDialog() => Dialog?.CancelCommand.Execute(null);
}
