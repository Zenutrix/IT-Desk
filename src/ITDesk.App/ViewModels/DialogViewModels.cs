using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;
using ITDesk.Crypto;

namespace ITDesk.App.ViewModels;

/// <summary>Basis für Dialoge, die als Overlay im Hauptfenster erscheinen.</summary>
public abstract partial class DialogViewModel : ViewModelBase
{
    private readonly TaskCompletionSource<bool> _result = new();

    public Task<bool> Result => _result.Task;
    public abstract string Title { get; }
    public virtual string ConfirmText => "Speichern";
    public virtual bool IsDanger => false;

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ConfirmCommand))]
    public partial bool IsBusy { get; set; }

    private bool CanConfirm() => !IsBusy;

    [RelayCommand(CanExecute = nameof(CanConfirm))]
    private async Task Confirm()
    {
        Error = null;
        IsBusy = true;
        try
        {
            if (await ValidateAsync()) _result.TrySetResult(true);
        }
        catch (Exception ex)
        {
            Error = ex.Message;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    private void Cancel() => _result.TrySetResult(false);

    /// <summary>Prüft die Eingaben. Bei Fehler <see cref="Error"/> setzen und false liefern.</summary>
    protected virtual Task<bool> ValidateAsync() => Task.FromResult(true);
}

/// <summary>Neue Datei anlegen (Passwort + Bestätigung) oder Datei entsperren.</summary>
public sealed partial class PasswordDialogViewModel : DialogViewModel
{
    private readonly Func<string, Task<string?>>? _unlock;

    private PasswordDialogViewModel(string filePath, bool isCreate, Func<string, Task<string?>>? unlock)
    {
        FilePath = filePath;
        IsCreate = isCreate;
        _unlock = unlock;
    }

    /// <summary>Dialog zum Anlegen einer neuen Datei.</summary>
    public static PasswordDialogViewModel ForCreate(string path) => new(path, true, null);

    /// <summary>Dialog zum Entsperren; <paramref name="unlock"/> liefert eine Fehlermeldung oder null bei Erfolg.</summary>
    public static PasswordDialogViewModel ForUnlock(string path, Func<string, Task<string?>> unlock) => new(path, false, unlock);

    public string FilePath { get; }
    public string FileName => Path.GetFileName(FilePath);
    public bool IsCreate { get; }
    public override string Title => IsCreate ? "Neue IT-Desk-Datei" : "Datei entsperren";
    public override string ConfirmText => IsCreate ? "Anlegen" : "Entsperren";
    public string Hint => IsCreate
        ? "Das Master-Passwort verschlüsselt alle Inhalte der Datei. Es kann nicht wiederhergestellt werden – gut aufbewahren!"
        : "Gib das Master-Passwort für diese Datei ein.";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StrengthText))]
    public partial string Password { get; set; } = "";

    [ObservableProperty]
    public partial string PasswordRepeat { get; set; } = "";

    public string StrengthText
    {
        get
        {
            if (!IsCreate || Password.Length == 0) return "";
            var classes = new[] { Password.Any(char.IsLower), Password.Any(char.IsUpper), Password.Any(char.IsDigit), Password.Any(c => !char.IsLetterOrDigit(c)) }.Count(b => b);
            return Password.Length < Vault.MinPasswordLength ? $"Zu kurz (mindestens {Vault.MinPasswordLength} Zeichen)"
                : Password.Length >= 16 && classes >= 3 ? "Stark"
                : Password.Length >= 12 && classes >= 2 ? "Gut"
                : "Schwach – länger oder gemischter wählen";
        }
    }

    protected override async Task<bool> ValidateAsync()
    {
        if (IsCreate)
        {
            if (Password.Length < Vault.MinPasswordLength) { Error = $"Das Master-Passwort braucht mindestens {Vault.MinPasswordLength} Zeichen."; return false; }
            if (Password != PasswordRepeat) { Error = "Die Passwörter stimmen nicht überein."; return false; }
            return true;
        }

        if (Password.Length == 0) { Error = "Bitte Master-Passwort eingeben."; return false; }
        var error = await _unlock!(Password);
        if (error is null) return true;
        Error = error;
        Password = "";
        return false;
    }
}

public sealed partial class FolderDialogViewModel : DialogViewModel
{
    public FolderDialogViewModel(bool isNew, string name, IReadOnlyList<FolderOption> parents, FolderOption selected)
    {
        IsNew = isNew;
        Name = name;
        Parents = parents;
        SelectedParent = selected;
    }

    public bool IsNew { get; }
    public override string Title => IsNew ? "Neuer Ordner" : "Ordner bearbeiten";
    public IReadOnlyList<FolderOption> Parents { get; }

    [ObservableProperty]
    public partial string Name { get; set; }

    [ObservableProperty]
    public partial FolderOption SelectedParent { get; set; }

    protected override Task<bool> ValidateAsync()
    {
        if (string.IsNullOrWhiteSpace(Name)) { Error = "Bitte einen Namen eingeben."; return Task.FromResult(false); }
        return Task.FromResult(true);
    }
}

public sealed partial class EntryDialogViewModel : DialogViewModel
{
    public EntryDialogViewModel(Entry entry, bool isNew, IReadOnlyList<FolderOption> folders, FolderOption selectedFolder)
    {
        Entry = entry;
        IsNew = isNew;
        Folders = folders;
        SelectedFolder = selectedFolder;
        Type = entry.Type;
        Name = entry.Name;
        Host = entry.Host ?? "";
        PortText = entry.Port?.ToString(CultureInfo.InvariantCulture) ?? "";
        Username = entry.Username ?? "";
        Domain = entry.Domain ?? "";
        Url = entry.Url ?? "";
        Description = entry.Description ?? "";
        Notes = entry.Notes ?? "";
        HadPassword = entry.HasPassword;
    }

    public Entry Entry { get; }
    public bool IsNew { get; }
    public override string Title => IsNew ? $"Neue {ConnectionTypeInfo.DisplayName(Type)}-Sitzung" : $"{ConnectionTypeInfo.DisplayName(Type)}-Sitzung bearbeiten";
    public IReadOnlyList<FolderOption> Folders { get; }
    public IReadOnlyList<ConnectionType> Types { get; } = Enum.GetValues<ConnectionType>();
    public bool HadPassword { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Title), nameof(IsWeb), nameof(IsNotWeb), nameof(IsRdp), nameof(PortPlaceholder))]
    public partial ConnectionType Type { get; set; }

    public bool IsWeb => Type == ConnectionType.Web;
    public bool IsNotWeb => !IsWeb;
    public bool IsRdp => Type == ConnectionType.Rdp;
    public string PortPlaceholder => ConnectionTypeInfo.DefaultPort(Type) is { } p ? $"Standard ({p})" : "";

    [ObservableProperty] public partial FolderOption SelectedFolder { get; set; }
    [ObservableProperty] public partial string Name { get; set; }
    [ObservableProperty] public partial string Host { get; set; }
    [ObservableProperty] public partial string PortText { get; set; }
    [ObservableProperty] public partial string Username { get; set; }
    [ObservableProperty] public partial string Domain { get; set; }
    [ObservableProperty] public partial string Url { get; set; }
    [ObservableProperty] public partial string Description { get; set; }
    [ObservableProperty] public partial string Notes { get; set; }

    [ObservableProperty]
    public partial string NewPassword { get; set; } = "";

    [ObservableProperty]
    public partial bool ShowPassword { get; set; }

    [ObservableProperty]
    public partial bool RemovePassword { get; set; }

    public string PasswordPlaceholder => HadPassword ? "Unverändert lassen" : "Kein Passwort";

    public PasswordChange PasswordChange =>
        RemovePassword ? PasswordChange.Clear
        : NewPassword.Length > 0 ? PasswordChange.Set(NewPassword)
        : PasswordChange.Keep;

    protected override Task<bool> ValidateAsync()
    {
        string? err = null;
        int? port = null;
        if (string.IsNullOrWhiteSpace(Name)) err = "Bitte einen Namen eingeben.";
        else if (IsWeb && string.IsNullOrWhiteSpace(Url)) err = "Bitte eine URL eingeben.";
        else if (!IsWeb && string.IsNullOrWhiteSpace(Host)) err = "Bitte Host oder IP-Adresse eingeben.";
        else if (!IsWeb && !LaunchGuard.IsSafeHost(Host.Trim())) err = "Der Host enthält ungültige Zeichen.";
        else if (!LaunchGuard.IsSafeUser(NullIfEmpty(Username))) err = "Der Benutzername enthält ungültige Zeichen.";
        else if (IsRdp && !LaunchGuard.IsSafeUser(NullIfEmpty(Domain))) err = "Die Domäne enthält ungültige Zeichen.";
        else if (PortText.Trim().Length > 0)
        {
            if (int.TryParse(PortText.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var p) && p is > 0 and <= 65535) port = p;
            else err = "Der Port muss eine Zahl zwischen 1 und 65535 sein.";
        }

        if (err is not null) { Error = err; return Task.FromResult(false); }

        Entry.Type = Type;
        Entry.Name = Name.Trim();
        Entry.FolderId = SelectedFolder.Id;
        Entry.Host = IsWeb ? null : Host.Trim();
        Entry.Port = IsWeb ? null : port;
        Entry.Url = IsWeb ? Url.Trim() : null;
        Entry.Username = NullIfEmpty(Username);
        Entry.Domain = IsRdp ? NullIfEmpty(Domain) : null;
        Entry.Description = NullIfEmpty(Description);
        Entry.Notes = string.IsNullOrWhiteSpace(Notes) ? null : Notes;
        return Task.FromResult(true);
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}

public sealed class ConfirmDialogViewModel(string title, string message, string confirmText, bool danger) : DialogViewModel
{
    public override string Title { get; } = title;
    public string Message { get; } = message;
    public override string ConfirmText { get; } = confirmText;
    public override bool IsDanger { get; } = danger;
}
