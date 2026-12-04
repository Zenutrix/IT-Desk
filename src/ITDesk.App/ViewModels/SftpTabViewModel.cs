using System.Collections.ObjectModel;
using Avalonia.Media;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Controls;
using ITDesk.Core;
using ITDesk.Protocols.Ssh;

namespace ITDesk.App.ViewModels;

/// <summary>Zeile im SFTP-Browser.</summary>
public sealed record SftpRow(RemoteFile File)
{
    public string Name => File.Name;
    public Geometry Icon => File.IsDirectory ? Icons.Folder : Icons.File;
    public IBrush IconBrush => File.IsDirectory ? Icons.FolderBrush : Brushes.Gray;
    public string SizeText => File.IsDirectory ? "" : SftpTabViewModel.FormatSize(File.Size);
    public string ModifiedText => File.Modified.ToLocalTime().ToString("dd.MM.yyyy HH:mm");
    public string Permissions => File.Permissions;
}

/// <summary>
/// Dateibrowser über SFTP: Verzeichnisse durchsuchen, Dateien hoch- und herunterladen, Ordner anlegen,
/// umbenennen und löschen. Nutzt dieselbe Anmeldung wie das SSH-Terminal (Schlüssel, Agent, Jump-Host, OTP).
/// </summary>
public sealed partial class SftpTabViewModel : TabViewModel
{
    private static readonly IBrush ConnectingBrush = Controls.Palette.Pending;
    private static readonly IBrush ConnectedBrush = Controls.Palette.Success;
    private static readonly IBrush FailedBrush = Controls.Palette.Error;

    private readonly Guid? _entryId;
    private readonly SshConnectOptions _template;
    private string? _username;
    private string? _password;
    private IRemoteFileSystem? _session;
    private CancellationTokenSource? _transferCts;
    private bool _disposed;

    public SftpTabViewModel(MainViewModel main, Guid? entryId, string name, SshConnectOptions options) : base(main)
    {
        _entryId = entryId;
        _template = options;
        _username = options.Username.Length > 0 ? options.Username : null;
        _password = options.Password;
        Title = $"{name} (Dateien)";
        ToolTip = $"SFTP: {Target}";
    }

    /// <summary>Protokoll der aktuellen Sitzung (SFTP, SCP-Rückfall, FTP, FTPS).</summary>
    public string Protocol => _session?.Protocol ?? ProtocolName;

    /// <summary>
    /// Eigener Verbindungsaufbau (z. B. FTP/FTPS) statt SFTP: bekommt Benutzername und Passwort, liefert die
    /// verbundene Sitzung. Anmeldefehler meldet <see cref="IsAuthenticationError"/>.
    /// </summary>
    public Func<string, string?, Task<IRemoteFileSystem>>? Connector { get; init; }

    /// <summary>Erkennt beim eigenen Verbindungsaufbau falsche Zugangsdaten (dann erneut fragen).</summary>
    public Func<Exception, bool>? IsAuthenticationError { get; init; }

    /// <summary>Protokoll für Titel/Tooltip, solange keine Sitzung besteht.</summary>
    public string ProtocolName { get; init; } = "SFTP";

    /// <summary>Standard-Port des Protokolls (wird in der Zieladresse weggelassen).</summary>
    public int DefaultPort { get; init; } = 22;

    /// <summary>Liefert den aktuellen Einmalcode der Sitzung (TOTP).</summary>
    public Func<Task<string?>>? OtpCode { get; init; }

    public override Geometry Icon => Icons.Folder;
    public override IBrush IconBrush => Icons.SshBrush;
    public override bool HasState => true;
    public override IBrush? StateBrush => State switch
    {
        SessionState.Connecting => ConnectingBrush,
        SessionState.Connected => ConnectedBrush,
        SessionState.Failed => FailedBrush,
        _ => Controls.Palette.Neutral,
    };

    public string Target => $"{(_username is { Length: > 0 } u ? u + "@" : "")}{_template.Host}{(_template.Port != DefaultPort ? $":{_template.Port}" : "")}";

    public ObservableCollection<SftpRow> Items { get; } = [];

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StateBrush), nameof(IsConnected), nameof(IsOffline))]
    [NotifyCanExecuteChangedFor(nameof(ReconnectCommand), nameof(UpCommand), nameof(HomeCommand), nameof(RefreshCommand),
        nameof(UploadCommand), nameof(NewFolderCommand))]
    public partial SessionState State { get; set; } = SessionState.Disconnected;

    public bool IsConnected => State == SessionState.Connected;
    public bool IsOffline => State is SessionState.Disconnected or SessionState.Failed;

    [ObservableProperty] public partial string CurrentPath { get; set; } = "";
    [ObservableProperty] public partial string PathInput { get; set; } = "";
    [ObservableProperty] public partial string StatusText { get; set; } = "";

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(DownloadCommand), nameof(DeleteCommand), nameof(RenameCommand), nameof(ChangePermissionsCommand))]
    [NotifyPropertyChangedFor(nameof(HasSelection))]
    public partial SftpRow? Selected { get; set; }

    public bool HasSelection => Selected is not null;

    // ---- Übertragung ----
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsIdle))]
    [NotifyCanExecuteChangedFor(nameof(UploadCommand), nameof(DownloadCommand), nameof(DeleteCommand))]
    public partial bool IsTransferring { get; set; }

    public bool IsIdle => !IsTransferring;

    [ObservableProperty] public partial double TransferProgress { get; set; }
    [ObservableProperty] public partial string TransferText { get; set; } = "";

    // ---- Inline-Eingabe (neuer Ordner / umbenennen) ----
    [ObservableProperty] public partial bool IsNaming { get; set; }
    [ObservableProperty] public partial string NameInput { get; set; } = "";
    [ObservableProperty] public partial string NamingLabel { get; set; } = "";
    private RemoteFile? _renaming;
    private bool _editingMode;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteText))]
    public partial bool ConfirmDelete { get; set; }

    public string DeleteText => ConfirmDelete ? "Wirklich löschen?" : "Löschen";

    partial void OnSelectedChanged(SftpRow? value) => ConfirmDelete = false;

    public static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => $"{bytes} B",
        < 1024 * 1024 => $"{bytes / 1024.0:0.#} KB",
        < 1024L * 1024 * 1024 => $"{bytes / 1024.0 / 1024:0.#} MB",
        _ => $"{bytes / 1024.0 / 1024 / 1024:0.##} GB",
    };

    // ───────────────────────────── Verbinden ─────────────────────────────

    public async Task StartAsync()
    {
        if (_disposed || State == SessionState.Connecting) return;

        if (string.IsNullOrEmpty(_username))
        {
            var dlg = new CredentialsDialogViewModel(Target, null, null, canSave: false);
            if (!await Main.ShowDialogAsync(dlg)) { Fail("Anmeldung abgebrochen."); return; }
            _username = dlg.Username;
            _password = dlg.Password.Length > 0 ? dlg.Password : null;
            OnPropertyChanged(nameof(Target));
        }

        State = SessionState.Connecting;
        StatusText = $"Verbinde mit {Target} …";
        ToolTip = $"{ProtocolName}: {Target}";

        for (var attempt = 0; ; attempt++)
        {
            try
            {
                var session = await ConnectSessionAsync();
                if (_disposed) { session.Dispose(); return; }
                _session = session;
                ToolTip = $"{session.Protocol}: {Target}";
                OnPropertyChanged(nameof(Protocol));
                State = SessionState.Connected;
                await NavigateAsync(string.IsNullOrEmpty(CurrentPath) ? session.HomeDirectory : CurrentPath);
                if (session.Protocol == "SCP") StatusText += " · Server ohne SFTP – Übertragung über die SSH-Shell (SCP-Rückfall)";
                return;
            }
            catch (Exception ex) when (IsAuthFailure(ex) && attempt < 3 && !_disposed)
            {
                var message = _password is null ? "Bitte Passwort eingeben." : "Anmeldung fehlgeschlagen – bitte erneut versuchen.";
                var dlg = new CredentialsDialogViewModel(Target, _username, message, canSave: _entryId is not null);
                if (!await Main.ShowDialogAsync(dlg)) { Fail("Anmeldung abgebrochen."); return; }
                _username = dlg.Username;
                _password = dlg.Password.Length > 0 ? dlg.Password : null;
                if (dlg.SavePassword && _password is not null && _entryId is { } id) await Main.SaveSessionPasswordAsync(id, _password);
            }
            catch (Exception ex)
            {
                if (!_disposed) Fail(ex is SshConnectException or IOException ? ex.Message : $"Verbindung fehlgeschlagen: {ex.Message}");
                return;
            }
        }
    }

    private bool IsAuthFailure(Exception ex) =>
        ex is SshConnectException { Kind: SshErrorKind.Authentication, JumpHost: null } || IsAuthenticationError?.Invoke(ex) == true;

    /// <summary>SFTP; meldet der Server kein SFTP-Subsystem, über die SSH-Shell (SCP-Rückfall). Oder der eigene Connector.</summary>
    private async Task<IRemoteFileSystem> ConnectSessionAsync()
    {
        if (Connector is { } connect) return await connect(_username!, _password);
        var options = _template with { Username = _username!, Password = _password };
        var sftp = new SftpSession { VerifyHostKey = VerifyHostKeyAsync, Prompt = PromptAsync };
        sftp.Info += (text, warn) => Dispatcher.UIThread.Post(() => StatusText = text);
        try
        {
            await sftp.ConnectAsync(options);
            return sftp;
        }
        catch (Exception ex) when (ShellFileSession.IsMissingSftp(ex))
        {
            sftp.Dispose();
            StatusText = "Kein SFTP auf dem Server – versuche die Übertragung über die SSH-Shell …";
        }
        catch
        {
            sftp.Dispose();
            throw;
        }
        var shell = new ShellFileSession { VerifyHostKey = VerifyHostKeyAsync, Prompt = PromptAsync };
        shell.Info += (text, warn) => Dispatcher.UIThread.Post(() => StatusText = text);
        try
        {
            await shell.ConnectAsync(options);
            return shell;
        }
        catch
        {
            shell.Dispose();
            throw;
        }
    }

    private void Fail(string message)
    {
        State = SessionState.Failed;
        StatusText = message;
    }

    [RelayCommand(CanExecute = nameof(IsOffline))]
    private Task Reconnect() => StartAsync();

    private Task<bool> VerifyHostKeyAsync(HostKeyInfo key) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            var store = Main.KnownHosts;
            var status = store.Check(key);
            if (status == HostKeyStatus.Trusted) return true;
            var dlg = new HostKeyDialogViewModel(key, status == HostKeyStatus.Changed, store.KnownFingerprint(key));
            if (!await Main.ShowDialogAsync(dlg)) return false;
            store.Trust(key);
            return true;
        });

    private Task<string?> PromptAsync(SshPrompt prompt) =>
        Dispatcher.UIThread.InvokeAsync(async () =>
        {
            if (!prompt.Echo && OtpCode is not null && Totp.LooksLikeOtpPrompt(prompt.Prompt) &&
                prompt.Host == _template.Host.Trim().Trim('[', ']') && await OtpCode() is { } code)
                return code;

            // Rückfrage eines Jump-Hosts: nicht mit den Anmeldedaten des Ziels verwechseln.
            if (prompt.Host != _template.Host.Trim().Trim('[', ']'))
            {
                var hopDlg = new PromptDialogViewModel($"Jump-Host {prompt.Host}", prompt.Instruction, prompt.Prompt, prompt.Echo);
                return await Main.ShowDialogAsync(hopDlg) ? hopDlg.Answer : null;
            }

            if (!prompt.Echo && _password is null && prompt.Prompt.Contains("pass", StringComparison.OrdinalIgnoreCase))
            {
                var cred = new CredentialsDialogViewModel(Target, _username, "Bitte Passwort eingeben.", canSave: _entryId is not null);
                if (!await Main.ShowDialogAsync(cred)) return null;
                _password = cred.Password;
                if (cred.SavePassword && _entryId is { } id) await Main.SaveSessionPasswordAsync(id, _password);
                return _password;
            }

            var dlg = new PromptDialogViewModel(Target, prompt.Instruction, prompt.Prompt, prompt.Echo);
            return await Main.ShowDialogAsync(dlg) ? dlg.Answer : null;
        });

    // ───────────────────────────── Navigation ─────────────────────────────

    public async Task NavigateAsync(string path)
    {
        if (_session is not { } s) return;
        try
        {
            var resolved = await s.ResolveAsync(path);
            var list = await s.ListAsync(resolved);
            Items.Clear();
            foreach (var f in list) Items.Add(new SftpRow(f));
            CurrentPath = resolved;
            PathInput = resolved;
            var dirs = list.Count(f => f.IsDirectory);
            StatusText = $"{dirs} Ordner, {list.Count - dirs} Dateien";
        }
        catch (Exception ex)
        {
            PathInput = CurrentPath;
            HandleError(ex, "Verzeichnis kann nicht geöffnet werden");
        }
    }

    private void HandleError(Exception ex, string what)
    {
        if (_session is { IsConnected: false })
        {
            _session.Dispose();
            _session = null;
            Fail($"Verbindung getrennt: {ex.Message}");
            return;
        }
        StatusText = $"{what}: {ex.Message}";
    }

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private Task Up() => NavigateAsync(RemotePath.Parent(CurrentPath));

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private Task Home() => NavigateAsync("~");

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private Task Refresh() => NavigateAsync(CurrentPath);

    [RelayCommand]
    private Task GoToPath() => NavigateAsync(PathInput);

    /// <summary>Doppelklick: Ordner öffnen, Datei herunterladen.</summary>
    public async Task OpenAsync(SftpRow row)
    {
        if (row.File.IsDirectory) await NavigateAsync(row.File.FullPath);
        else await DownloadAsync(row);
    }

    // ───────────────────────────── Übertragung ─────────────────────────────

    private bool CanTransfer() => IsConnected && !IsTransferring;
    private bool CanTransferSelected() => CanTransfer() && Selected is not null;

    [RelayCommand(CanExecute = nameof(CanTransferSelected))]
    private Task Download() => Selected is { } row ? DownloadAsync(row) : Task.CompletedTask;

    private async Task DownloadAsync(SftpRow row)
    {
        if (_session is not { } s || IsTransferring || Main.Host is null) return;
        if (row.File.IsDirectory)
        {
            if (row.File.IsSymlink) { StatusText = "Verlinkte Ordner werden nicht heruntergeladen."; return; }
            var folder = await Main.Host.PickFolderAsync($"Zielordner für „{row.Name}“ wählen");
            if (folder is null) return;
            var localDir = Path.Combine(folder, RemotePath.SafeLocalName(row.Name));
            if (Directory.Exists(localDir))
            {
                var confirm = new ConfirmDialogViewModel("Ordner zusammenführen?", $"„{localDir}“ existiert bereits. Vorhandene Dateien gleichen Namens werden ersetzt.", "Fortfahren", danger: true);
                if (!await Main.ShowDialogAsync(confirm)) return;
            }
            long total;
            try { total = await s.RemoteSizeAsync(row.File.FullPath); }
            catch (Exception ex) { HandleError(ex, "Ordner kann nicht gelesen werden"); return; }
            await RunTransferAsync($"Lade Ordner {row.Name} herunter", total,
                (p, ct) => s.DownloadDirectoryAsync(row.File.FullPath, localDir, p, ct),
                $"Ordner „{row.Name}“ gespeichert unter {localDir}");
            return;
        }

        var target = await Main.Host.PickDownloadTargetAsync(RemotePath.SafeLocalName(row.Name));
        if (target is null) return;
        await RunTransferAsync($"Lade {row.Name} herunter", row.File.Size,
            (p, ct) => s.DownloadAsync(row.File.FullPath, target, p, ct),
            $"„{row.Name}“ gespeichert unter {target}");
    }

    [RelayCommand(CanExecute = nameof(CanTransfer))]
    private async Task Upload()
    {
        if (Main.Host is null) return;
        var files = await Main.Host.PickFilesAsync("Dateien hochladen");
        if (files.Count > 0) await UploadFilesAsync(files);
    }

    /// <summary>Lokale Dateien in das aktuelle Verzeichnis hochladen (auch per Drag &amp; Drop).</summary>
    public async Task UploadFilesAsync(IReadOnlyList<string> paths)
    {
        if (_session is not { } s || !CanTransfer()) return;
        var done = 0;
        foreach (var path in paths)
        {
            var name = Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!RemotePath.IsValidName(name)) continue;
            var remote = RemotePath.Combine(CurrentPath, name);
            if (Directory.Exists(path))
            {
                if (Items.Any(i => i.Name == name))
                {
                    var merge = new ConfirmDialogViewModel("Ordner zusammenführen?", $"„{name}“ existiert bereits in {CurrentPath}. Inhalte hochladen und gleichnamige Dateien ersetzen?", "Hochladen", danger: true);
                    if (!await Main.ShowDialogAsync(merge)) continue;
                }
                var dirOk = await RunTransferAsync($"Lade Ordner {name} hoch", SftpSession.LocalSize(path),
                    (p, ct) => s.UploadDirectoryAsync(path, remote, p, ct), null);
                if (!dirOk) break;
                done++;
                continue;
            }
            if (!File.Exists(path)) continue;
            if (Items.Any(i => i.Name == name))
            {
                var confirm = new ConfirmDialogViewModel("Datei ersetzen?", $"„{name}“ existiert bereits in {CurrentPath}. Ersetzen?", "Ersetzen", danger: true);
                if (!await Main.ShowDialogAsync(confirm)) continue;
            }
            var ok = await RunTransferAsync($"Lade {name} hoch", new FileInfo(path).Length,
                (p, ct) => s.UploadAsync(path, remote, p, ct), null);
            if (!ok) break;
            done++;
        }
        await NavigateAsync(CurrentPath);
        if (done > 0) StatusText = done == 1 ? "1 Element hochgeladen." : $"{done} Elemente hochgeladen.";
    }

    private async Task<bool> RunTransferAsync(string text, long total, Func<IProgress<long>, CancellationToken, Task> work, string? doneText)
    {
        _transferCts?.Dispose();
        _transferCts = new CancellationTokenSource();
        IsTransferring = true;
        TransferProgress = 0;
        TransferText = text + " …";
        var started = DateTime.UtcNow;
        var progress = new Progress<long>(n =>
        {
            TransferProgress = total > 0 ? Math.Min(100, n * 100.0 / total) : 0;
            var secs = Math.Max(0.5, (DateTime.UtcNow - started).TotalSeconds);
            TransferText = $"{text} – {FormatSize(n)} von {FormatSize(total)} ({FormatSize((long)(n / secs))}/s)";
        });
        try
        {
            await work(progress, _transferCts.Token);
            if (doneText is not null) StatusText = doneText;
            return true;
        }
        catch (OperationCanceledException)
        {
            StatusText = "Übertragung abgebrochen.";
            return false;
        }
        catch (Exception ex)
        {
            HandleError(ex, "Übertragung fehlgeschlagen");
            return false;
        }
        finally
        {
            IsTransferring = false;
        }
    }

    [RelayCommand]
    private void CancelTransfer() => _transferCts?.Cancel();

    // ───────────────────────────── Dateiaktionen ─────────────────────────────

    [RelayCommand(CanExecute = nameof(IsConnected))]
    private void NewFolder()
    {
        _renaming = null;
        _editingMode = false;
        NamingLabel = "Neuer Ordner:";
        NameInput = "";
        IsNaming = true;
    }

    [RelayCommand(CanExecute = nameof(CanTransferSelected))]
    private void Rename()
    {
        if (Selected is null) return;
        _renaming = Selected.File;
        _editingMode = false;
        NamingLabel = "Umbenennen in:";
        NameInput = Selected.Name;
        IsNaming = true;
    }

    /// <summary>Rechte ändern (chmod): oktal oder im ls-Format.</summary>
    [RelayCommand(CanExecute = nameof(CanTransferSelected))]
    private void ChangePermissions()
    {
        if (Selected is null || Selected.File.IsSymlink) { StatusText = "Rechte von Links werden nicht geändert."; return; }
        _renaming = Selected.File;
        _editingMode = true;
        NamingLabel = $"Rechte für „{Selected.Name}“ (z. B. 644 oder rw-r--r--):";
        NameInput = RemotePath.ToOctal(Selected.File.Permissions);
        IsNaming = true;
    }

    [RelayCommand]
    private void CancelNaming() => IsNaming = false;

    [RelayCommand]
    private async Task ApplyNaming()
    {
        if (_session is not { } s) return;
        if (_editingMode && _renaming is { } target)
        {
            if (!RemotePath.TryParseMode(NameInput, out var mode)) { StatusText = "Ungültige Rechte – bitte z. B. 644, 0755 oder rwxr-xr-x eingeben."; return; }
            try
            {
                await s.ChangePermissionsAsync(target.FullPath, mode);
                StatusText = $"Rechte von „{target.Name}“ auf {Convert.ToString(mode, 8).PadLeft(3, '0')} gesetzt.";
                IsNaming = false;
                await NavigateAsync(CurrentPath);
                Selected = Items.FirstOrDefault(i => i.Name == target.Name);
            }
            catch (Exception ex) { HandleError(ex, "Rechte ändern fehlgeschlagen"); }
            return;
        }
        var name = NameInput.Trim();
        if (!RemotePath.IsValidName(name)) { StatusText = "Ungültiger Name (keine „/“, nicht „.“ oder „..“)."; return; }
        try
        {
            if (_renaming is { } file)
            {
                if (name != file.Name) await s.RenameAsync(file.FullPath, RemotePath.Combine(RemotePath.Parent(file.FullPath), name));
                StatusText = $"Umbenannt in „{name}“.";
            }
            else
            {
                await s.CreateDirectoryAsync(RemotePath.Combine(CurrentPath, name));
                StatusText = $"Ordner „{name}“ angelegt.";
            }
            IsNaming = false;
            await NavigateAsync(CurrentPath);
            Selected = Items.FirstOrDefault(i => i.Name == name);
        }
        catch (Exception ex) { HandleError(ex, "Aktion fehlgeschlagen"); }
    }

    [RelayCommand(CanExecute = nameof(CanTransferSelected))]
    private async Task Delete()
    {
        if (_session is not { } s || Selected is not { } row) return;
        if (!ConfirmDelete)
        {
            ConfirmDelete = true;
            StatusText = row.File.IsDirectory && !row.File.IsSymlink
                ? $"Ordner „{row.Name}“ wird samt Inhalt gelöscht. Zum Bestätigen erneut klicken."
                : $"„{row.Name}“ löschen? Zum Bestätigen erneut klicken.";
            return;
        }
        ConfirmDelete = false;
        try
        {
            IsTransferring = true;
            TransferText = $"Lösche {row.Name} …";
            await s.DeleteAsync(row.File);
            StatusText = $"„{row.Name}“ gelöscht.";
        }
        catch (Exception ex) { HandleError(ex, "Löschen fehlgeschlagen"); }
        finally { IsTransferring = false; }
        await NavigateAsync(CurrentPath);
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task CopyPath()
    {
        if (Selected is { } row && Main.Host is not null) await Main.Host.SetClipboardTextAsync(row.File.FullPath);
    }

    public override void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _transferCts?.Cancel();
        _session?.Dispose();
        _session = null;
        _password = null;
        base.Dispose();
    }
}
