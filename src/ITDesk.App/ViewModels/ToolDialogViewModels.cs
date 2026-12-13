using System.Collections.ObjectModel;
using System.Text;
using Avalonia;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Controls;
using ITDesk.App.Services;
using ITDesk.Core;
using ITDesk.Protocols.Ssh;
using ITDesk.Terminal;

namespace ITDesk.App.ViewModels;

/// <summary>Terminal ohne Verbindung – zeigt Beispieltext für Vorschauen.</summary>
public sealed class PreviewTerminal : ITerminalConnection
{
    public const string Sample =
        "\e[1;32madmin@sw-core01\e[0m# show interfaces status\r\n" +
        "Port      Name        Status       Vlan   Duplex  Speed\r\n" +
        "Gi1/0/1   Uplink      connected    trunk  full    1000\r\n" +
        "Gi1/0/2   Büro 2.14   notconnect   10     auto    auto\r\n" +
        "Gi1/0/3   Drucker     err-disabled 20     auto    auto\r\n" +
        "Vlan10 is up, line protocol is up  10.0.10.1/24  00:1a:2b:3c:4d:5e\r\n" +
        "%LINK-3-UPDOWN: Interface Gi1/0/2, changed state to down\r\n" +
        "\e[33mwarning\e[0m: 12 CRC errors on Gi1/0/7\r\n";

    private string _text = Sample;

    public PreviewTerminal(int columns = 78, int rows = 9)
    {
        Terminal = new TerminalEmulator(columns, rows, 0);
        Show(Sample);
    }

    public TerminalEmulator Terminal { get; }
    public event Action? Updated;

    public void Show(string text)
    {
        _text = text;
        lock (Terminal.SyncRoot)
        {
            Terminal.Feed("\e[0m\e[2J\e[H");
            Terminal.Feed(text.Replace("\r\n", "\n").Replace("\n", "\r\n"));
        }
        Updated?.Invoke();
    }

    public void SendInput(string text) { }

    public void ResizeTerminal(int columns, int rows)
    {
        lock (Terminal.SyncRoot) Terminal.Resize(columns, rows);
        Show(_text);
    }
}

// ═════════════════════════════ Terminal-Einstellungen ═════════════════════════════

public sealed partial class TerminalSettingsDialogViewModel : DialogViewModel
{
    private static readonly IReadOnlyList<HighlightRule> SampleRules = TextHighlighter.Templates[0].Rules;
    private readonly IReadOnlyList<HighlightRule> _previewRules;

    public TerminalSettingsDialogViewModel(TerminalSettings current, IReadOnlyList<HighlightRule>? previewRules)
    {
        _previewRules = previewRules is { Count: > 0 } ? previewRules : SampleRules;
        Fonts = TerminalFonts.Installed();
        SelectedFont = Fonts.FirstOrDefault(f => f.Equals(current.FontFamily, StringComparison.OrdinalIgnoreCase)) ?? Fonts[0];
        FontSize = current.FontSize;
        SelectedTheme = TerminalThemes.Find(current.Theme);
        HighlightEnabled = current.HighlightEnabled;
        CopyOnSelect = current.CopyOnSelect;
        Scrollback = current.Scrollback;
        SelectedCursor = CursorChoices[Math.Max(0, Array.IndexOf(TerminalProfile.CursorStyles, current.CursorStyle))];
        CursorBlink = current.CursorBlink;
        SelectedBell = BellChoices[Math.Max(0, Array.IndexOf(TerminalProfile.BellModes, current.Bell))];
        UpdatePreview();
    }

    public override string Title => "Terminal-Einstellungen";
    /// <summary>Als Bereich im Einstellungsfenster: ohne eigene Schaltflächen, gespeichert wird dort.</summary>
    public bool IsEmbedded { get; init; }
    public IReadOnlyList<string> Fonts { get; }
    public IReadOnlyList<TerminalThemes.Theme> Themes { get; } = TerminalThemes.All;
    public PreviewTerminal Preview { get; } = new();

    [ObservableProperty] public partial string SelectedFont { get; set; }
    [ObservableProperty] public partial double FontSize { get; set; }
    [ObservableProperty] public partial TerminalThemes.Theme SelectedTheme { get; set; }
    [ObservableProperty] public partial bool HighlightEnabled { get; set; }
    [ObservableProperty] public partial bool CopyOnSelect { get; set; }
    [ObservableProperty] public partial double Scrollback { get; set; }

    /// <summary>Gleiche Reihenfolge wie <see cref="TerminalProfile.CursorStyles"/> bzw. <see cref="TerminalProfile.BellModes"/>.</summary>
    public IReadOnlyList<string> CursorChoices { get; } = ["Block", "Unterstrich", "Balken"];
    public IReadOnlyList<string> BellChoices { get; } = ["Aus", "Aufblinken", "Ton", "Aufblinken und Ton"];
    [ObservableProperty] public partial string SelectedCursor { get; set; } = "Block";
    [ObservableProperty] public partial bool CursorBlink { get; set; }
    [ObservableProperty] public partial string SelectedBell { get; set; } = "Aufblinken";
    [ObservableProperty] public partial ITDesk.Terminal.CursorShape PreviewCursor { get; set; }

    partial void OnSelectedCursorChanged(string value) => UpdatePreview();

    [ObservableProperty] public partial TerminalPalette PreviewPalette { get; set; } = TerminalPalette.Default;
    [ObservableProperty] public partial string PreviewFont { get; set; } = TerminalFonts.Default;
    [ObservableProperty] public partial TextHighlighter? PreviewHighlighter { get; set; }

    partial void OnSelectedFontChanged(string value) => UpdatePreview();
    partial void OnSelectedThemeChanged(TerminalThemes.Theme value) => UpdatePreview();
    partial void OnHighlightEnabledChanged(bool value) => UpdatePreview();

    private void UpdatePreview()
    {
        PreviewPalette = (SelectedTheme ?? TerminalThemes.All[0]).Palette;
        PreviewFont = TerminalFonts.WithFallback(SelectedFont);
        PreviewHighlighter = HighlightEnabled ? new TextHighlighter(_previewRules) : null;
        PreviewCursor = (ITDesk.Terminal.CursorShape)Math.Max(0, IndexOf(CursorChoices, SelectedCursor));
    }

    private static int IndexOf(IReadOnlyList<string> list, string? value)
    {
        for (var i = 0; i < list.Count; i++) if (list[i] == value) return i;
        return -1;
    }

    public TerminalSettings ToSettings() => new()
    {
        FontFamily = SelectedFont,
        FontSize = Math.Clamp(Math.Round(FontSize), 8, 32),
        Theme = SelectedTheme.Key,
        HighlightEnabled = HighlightEnabled,
        CopyOnSelect = CopyOnSelect,
        Scrollback = (int)Math.Clamp(Scrollback, TerminalProfile.MinScrollback, TerminalProfile.MaxScrollback),
        CursorStyle = TerminalProfile.CursorStyles[Math.Max(0, IndexOf(CursorChoices, SelectedCursor))],
        CursorBlink = CursorBlink,
        Bell = TerminalProfile.BellModes[Math.Max(0, IndexOf(BellChoices, SelectedBell))],
    };
}

// ═════════════════════════════ SSH-Schlüssel ═════════════════════════════

public sealed record SshKeyRow(SshKey Key)
{
    public string Name => Key.Name;
    public string Details => $"{Key.KeyType}  ·  {Key.Fingerprint}";
    public string Meta => $"{(Key.HasPassphrase ? "mit Passphrase · " : "")}angelegt von {Key.CreatedBy ?? "?"}";
}

/// <summary>Gemeinsame Schlüsselbibliothek: Schlüssel liegen verschlüsselt in der Datenquelle und stehen allen Benutzern zur Verfügung.</summary>
public sealed partial class SshKeysDialogViewModel : DialogViewModel
{
    private readonly MainViewModel _main;

    public SshKeysDialogViewModel(MainViewModel main)
    {
        _main = main;
        ShowFolderBinding = main.SupportsKeyFolders;
        _folderOptions = ShowFolderBinding ? main.KeyFolderOptions() : [];
        FolderOptions = _folderOptions;
        Reload();
        AgentText = SshAgent.Describe() is { } a
            ? $"SSH-Agent erreichbar ({a}): {SshAgent.ListIdentities().Count} Schlüssel geladen."
            : "Kein SSH-Agent erreichbar (Pageant bzw. OpenSSH-Agent).";
    }

    public override string Title => "SSH-Schlüssel";
    public override string ConfirmText => "Schließen";
    public override Thickness ContentPadding => new(0);

    public ObservableCollection<SshKeyRow> Keys { get; } = [];
    public string AgentText { get; }
    public bool HasNoKeys => Keys.Count == 0;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSelection), nameof(SelectedPublicKey))]
    [NotifyCanExecuteChangedFor(nameof(CopyPublicKeyCommand), nameof(DeleteCommand))]
    public partial SshKeyRow? Selected { get; set; }

    public bool HasSelection => Selected is not null;
    public string SelectedPublicKey => Selected?.Key.PublicKey ?? "";

    [ObservableProperty] public partial string? Status { get; set; }

    /// <summary>Zweiter Klick auf „Löschen“ bestätigt.</summary>
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteText))]
    public partial bool ConfirmDelete { get; set; }

    public string DeleteText => ConfirmDelete ? "Wirklich löschen?" : "Löschen";

    partial void OnSelectedChanged(SshKeyRow? value)
    {
        ConfirmDelete = false;
        _loadingFolder = true;
        var folderId = value?.Key.FolderId;
        // An einen Ordner gebunden, den es hier nicht (mehr) gibt: ehrlich anzeigen statt „Alle Benutzer“ vorzutäuschen.
        // Der Server schränkt den Schlüssel weiter auf die Berechtigungen dieses Ordners ein.
        var unknown = folderId is { } id && _folderOptions.All(o => o.Id != id)
            ? new FolderOption(id, "Ordner gelöscht oder für dich nicht sichtbar", 0)
            : null;
        FolderOptions = unknown is null ? _folderOptions : [.. _folderOptions, unknown];
        SelectedFolder = value is null ? null : unknown ?? FolderOptions.FirstOrDefault(o => o.Id == folderId) ?? FolderOptions.FirstOrDefault();
        _loadingFolder = false;
    }

    // ---- Ordnerbindung (nur Server-Datenquellen) ----

    private bool _loadingFolder;

    public bool ShowFolderBinding { get; }

    private readonly IReadOnlyList<FolderOption> _folderOptions;

    /// <summary>„Alle Benutzer“ und alle Ordner: Ein gebundener Schlüssel gilt mit den Berechtigungen des Ordners.
    /// Dazu ggf. der unbekannte Ordner des gewählten Schlüssels.</summary>
    [ObservableProperty] public partial IReadOnlyList<FolderOption> FolderOptions { get; set; }

    [ObservableProperty] public partial FolderOption? SelectedFolder { get; set; }

    partial void OnSelectedFolderChanged(FolderOption? value)
    {
        if (!_loadingFolder && value is not null && Selected is { } row && row.Key.FolderId != value.Id)
            _ = SaveFolderAsync(row.Key, value);
    }

    private async Task SaveFolderAsync(SshKey key, FolderOption folder)
    {
        if (_main.Source is not { } source) return;
        var previous = key.FolderId;
        key.FolderId = folder.Id;
        try
        {
            await source.SaveSshKeyAsync(key, null);
            Status = folder.Id is null
                ? $"„{key.Name}“ steht wieder allen Benutzern der Datenquelle zur Verfügung."
                : $"„{key.Name}“ sehen jetzt nur noch Benutzer, die den Ordner „{folder.Path}“ sehen dürfen.";
        }
        catch (Exception ex)
        {
            key.FolderId = previous;
            Status = $"Zuordnung fehlgeschlagen: {ex.Message}";
        }
        await _main.ReloadLibraryAsync();
        Reload(key.Id);
    }

    // ---- Neuer Schlüssel (Bearbeitungsbereich) ----

    [ObservableProperty] public partial bool IsEditing { get; set; }
    [ObservableProperty] public partial string NewName { get; set; } = "";
    [ObservableProperty] public partial string NewPrivateKey { get; set; } = "";
    [ObservableProperty] public partial string NewPassphrase { get; set; } = "";
    [ObservableProperty] public partial string NewComment { get; set; } = "";
    [ObservableProperty] public partial string? EditError { get; set; }

    private void Reload(Guid? select = null)
    {
        Keys.Clear();
        foreach (var k in _main.SshKeys.OrderBy(k => k.Name, StringComparer.CurrentCultureIgnoreCase)) Keys.Add(new SshKeyRow(k));
        Selected = Keys.FirstOrDefault(k => k.Key.Id == select) ?? Keys.FirstOrDefault();
        OnPropertyChanged(nameof(HasNoKeys));
    }

    [RelayCommand]
    private void StartPaste()
    {
        NewName = "";
        NewPrivateKey = "";
        NewPassphrase = "";
        NewComment = "";
        EditError = null;
        IsEditing = true;
    }

    [RelayCommand]
    private async Task ImportFile()
    {
        if (_main.Host is null) return;
        var path = await _main.Host.PickAnyFileAsync("Privaten SSH-Schlüssel auswählen");
        if (path is null) return;
        try
        {
            if (new FileInfo(path).Length > 64 * 1024) { Status = "Die Datei ist zu groß für einen SSH-Schlüssel."; return; }
            StartPaste();
            NewPrivateKey = await File.ReadAllTextAsync(path);
            NewName = Path.GetFileNameWithoutExtension(path);
            NewComment = $"{Environment.UserName}@{Environment.MachineName}";
        }
        catch (Exception ex) { Status = $"Datei kann nicht gelesen werden: {ex.Message}"; }
    }

    [RelayCommand]
    private void Generate()
    {
        StartPaste();
        NewName = "Neuer Ed25519-Schlüssel";
        NewComment = $"it-desk-{DateTime.Now:yyyy-MM-dd}";
        NewPrivateKey = SshKeyTools.GenerateEd25519(NewComment);
        EditError = null;
        Status = "Neuer Schlüssel erzeugt – Namen vergeben und speichern. Danach den öffentlichen Schlüssel auf dem Server eintragen.";
    }

    [RelayCommand]
    private void CancelEdit()
    {
        IsEditing = false;
        NewPrivateKey = "";
        NewPassphrase = "";
    }

    [RelayCommand]
    private async Task SaveNew()
    {
        if (_main.Source is not { } source) return;
        if (string.IsNullOrWhiteSpace(NewName)) { EditError = "Bitte einen Namen vergeben."; return; }
        SshKeyDetails details;
        try { details = SshKeyTools.Inspect(NewPrivateKey, NewPassphrase.Length > 0 ? NewPassphrase : null, NewComment); }
        catch (SshKeyException ex) { EditError = ex.Message; return; }

        if (_main.SshKeys.FirstOrDefault(k => k.Fingerprint == details.Fingerprint) is { } existing)
        {
            EditError = $"Dieser Schlüssel ist bereits als „{existing.Name}“ hinterlegt.";
            return;
        }

        var key = new SshKey
        {
            Name = NewName.Trim(), KeyType = details.KeyType, Fingerprint = details.Fingerprint,
            PublicKey = details.PublicKeyLine, Comment = string.IsNullOrWhiteSpace(NewComment) ? null : NewComment.Trim(),
        };
        try
        {
            await source.SaveSshKeyAsync(key, new SshKeySecret(NewPrivateKey.Replace("\r\n", "\n").Trim() + "\n", NewPassphrase.Length > 0 ? NewPassphrase : null));
        }
        catch (Exception ex) { EditError = $"Speichern fehlgeschlagen: {ex.Message}"; return; }

        CancelEdit();
        await _main.ReloadLibraryAsync();
        Reload(key.Id);
        Status = ShowFolderBinding
            ? $"Schlüssel „{key.Name}“ gespeichert – steht allen Benutzern dieser Datenquelle zur Verfügung. Unter „Sichtbar für“ kannst du ihn auf einen Ordner beschränken."
            : $"Schlüssel „{key.Name}“ gespeichert.";
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task CopyPublicKey()
    {
        if (Selected is null || _main.Host is null) return;
        await _main.Host.SetClipboardTextAsync(Selected.Key.PublicKey);
        Status = "Öffentlicher Schlüssel kopiert (für ~/.ssh/authorized_keys bzw. das Gerät).";
    }

    [RelayCommand(CanExecute = nameof(HasSelection))]
    private async Task Delete()
    {
        if (Selected is null || _main.Source is not { } source) return;
        var used = _main.CountEntriesUsingKey(Selected.Key.Id);
        if (!ConfirmDelete)
        {
            ConfirmDelete = true;
            Status = used > 0
                ? $"Achtung: {used} Sitzung(en) verwenden diesen Schlüssel. Zum Löschen erneut klicken."
                : "Zum Löschen erneut klicken.";
            return;
        }
        var name = Selected.Name;
        await source.DeleteSshKeyAsync(Selected.Key.Id);
        ConfirmDelete = false;
        await _main.ReloadLibraryAsync();
        Reload();
        Status = $"Schlüssel „{name}“ gelöscht.";
    }
}

// ═════════════════════════════ Hervorhebungsregeln ═════════════════════════════

public sealed record ColorPreset(string Name, string? Hex)
{
    public IBrush Brush { get; } = Hex is null ? Brushes.Transparent : new SolidColorBrush(Color.Parse(Hex));
    public override string ToString() => Name;

    public static readonly IReadOnlyList<ColorPreset> Foregrounds =
    [
        new("Unverändert", null), new("Rot", "#FF7B72"), new("Grün", "#7EE2A8"), new("Gelb", "#F5CD6B"),
        new("Orange", "#FFA657"), new("Blau", "#79BBFF"), new("Türkis", "#6FE0E8"), new("Violett", "#CDA7FF"),
        new("Grau", "#8BA3BF"), new("Weiß", "#FFFFFF"),
    ];

    public static readonly IReadOnlyList<ColorPreset> Backgrounds =
    [
        new("Kein", null), new("Rot (dunkel)", "#5A1E1E"), new("Grün (dunkel)", "#1E4A2E"), new("Gelb (dunkel)", "#4A3E10"),
        new("Blau (dunkel)", "#1E3A5F"), new("Violett (dunkel)", "#3D2A5C"),
    ];

    public static ColorPreset Find(IReadOnlyList<ColorPreset> list, string? hex) =>
        list.FirstOrDefault(p => string.Equals(p.Hex, hex, StringComparison.OrdinalIgnoreCase))
        ?? (hex is null ? list[0] : new ColorPreset(hex, hex));
}

public sealed partial class RuleRow : ObservableObject
{
    private readonly Action _changed;

    public RuleRow(HighlightRule r, Action changed)
    {
        _changed = changed;
        Enabled = r.Enabled;
        Pattern = r.Pattern;
        IsRegex = r.IsRegex;
        IgnoreCase = r.IgnoreCase;
        Foreground = ColorPreset.Find(ColorPreset.Foregrounds, r.Foreground);
        Background = ColorPreset.Find(ColorPreset.Backgrounds, r.Background);
        Bold = r.Bold;
        Underline = r.Underline;
        Validate();
    }

    public IReadOnlyList<ColorPreset> Foregrounds => ColorPreset.Foregrounds;
    public IReadOnlyList<ColorPreset> Backgrounds => ColorPreset.Backgrounds;

    [ObservableProperty] public partial bool Enabled { get; set; }
    [ObservableProperty] public partial string Pattern { get; set; }
    [ObservableProperty] public partial bool IsRegex { get; set; }
    [ObservableProperty] public partial bool IgnoreCase { get; set; }
    [ObservableProperty] public partial ColorPreset Foreground { get; set; }
    [ObservableProperty] public partial ColorPreset Background { get; set; }
    [ObservableProperty] public partial bool Bold { get; set; }
    [ObservableProperty] public partial bool Underline { get; set; }
    [ObservableProperty] public partial string? Error { get; set; }

    public bool HasError => Error is not null;

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(Error) or nameof(HasError)) return;
        if (e.PropertyName is nameof(Pattern) or nameof(IsRegex) or nameof(IgnoreCase)) Validate();
        _changed();
    }

    private void Validate()
    {
        Error = string.IsNullOrWhiteSpace(Pattern) ? null
            : TextHighlighter.TryCompile(ToModel(), out _, out var err) ? null : err;
        OnPropertyChanged(nameof(HasError));
    }

    public HighlightRule ToModel() => new()
    {
        Enabled = Enabled, Pattern = Pattern ?? "", IsRegex = IsRegex, IgnoreCase = IgnoreCase,
        Foreground = Foreground?.Hex, Background = Background?.Hex, Bold = Bold, Underline = Underline,
    };
}

public sealed record HighlightSetRow(HighlightSet Set)
{
    public string Name => Set.Name;
    public string Scope => Set.IsPersonal ? "Persönlich" : "Für alle";
    public bool IsDefault => Set.IsDefault;
    public string Info => $"{Scope}{(Set.IsDefault ? " · Standard" : "")} · {Set.Rules.Count} Regeln";
}

/// <summary>
/// Regelsets zur Syntax-Hervorhebung: „Für alle“ liegt in der Datenquelle (alle Benutzer sehen es),
/// „Persönlich“ nur lokal in den Einstellungen dieses Benutzers.
/// </summary>
public sealed partial class HighlightDialogViewModel : DialogViewModel
{
    private readonly MainViewModel _main;
    private bool _loading;

    public HighlightDialogViewModel(MainViewModel main)
    {
        _main = main;
        Reload();
    }

    public override string Title => "Syntax-Hervorhebung";
    public override string ConfirmText => "Schließen";
    public override Thickness ContentPadding => new(0);

    public ObservableCollection<HighlightSetRow> Sets { get; } = [];
    public ObservableCollection<RuleRow> Rules { get; } = [];
    public IReadOnlyList<string> TemplateNames { get; } = [.. TextHighlighter.Templates.Select(t => t.Name)];
    public PreviewTerminal Preview { get; } = new(84, 9);
    public bool CanShare => _main.Source is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasSet))]
    public partial HighlightSetRow? SelectedSet { get; set; }

    public bool HasSet => SelectedSet is not null;

    [ObservableProperty] public partial string SetName { get; set; } = "";
    [ObservableProperty] public partial bool SetIsDefault { get; set; }
    [ObservableProperty] public partial bool SetIsPersonal { get; set; }
    [ObservableProperty] public partial bool IsDirty { get; set; }
    [ObservableProperty] public partial string? Status { get; set; }
    [ObservableProperty] public partial TextHighlighter? PreviewHighlighter { get; set; }
    [ObservableProperty] public partial string SampleText { get; set; } = PreviewTerminal.Sample.Replace("\e[1;32m", "").Replace("\e[33m", "").Replace("\e[0m", "");
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(DeleteSetText))]
    public partial bool ConfirmDeleteSet { get; set; }

    public string DeleteSetText => ConfirmDeleteSet ? "Wirklich löschen?" : "Regelset löschen";
    public string ScopeText => SetIsPersonal ? "Für alle freigeben" : "Nur für mich";

    partial void OnSetIsPersonalChanged(bool value) => OnPropertyChanged(nameof(ScopeText));

    partial void OnSampleTextChanged(string value) => Preview.Show(value);
    partial void OnSetNameChanged(string value) => MarkDirty();
    partial void OnSetIsDefaultChanged(bool value) => MarkDirty();

    partial void OnSelectedSetChanged(HighlightSetRow? value)
    {
        _loading = true;
        try
        {
            Rules.Clear();
            ConfirmDeleteSet = false;
            if (value is null) { SetName = ""; return; }
            SetName = value.Set.Name;
            SetIsDefault = value.Set.IsDefault;
            SetIsPersonal = value.Set.IsPersonal;
            foreach (var r in value.Set.Rules) Rules.Add(new RuleRow(r, RulesChanged));
        }
        finally { _loading = false; }
        IsDirty = false;
        UpdatePreview();
    }

    private void MarkDirty()
    {
        if (!_loading) IsDirty = true;
    }

    private void RulesChanged()
    {
        MarkDirty();
        UpdatePreview();
    }

    private void UpdatePreview()
    {
        PreviewHighlighter = new TextHighlighter(Rules.Select(r => r.ToModel()));
        Preview.Show(SampleText);
    }

    private void Reload(Guid? select = null)
    {
        var keep = select ?? SelectedSet?.Set.Id;
        Sets.Clear();
        foreach (var s in _main.HighlightSets.OrderBy(s => s.IsPersonal).ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
            Sets.Add(new HighlightSetRow(s));
        SelectedSet = Sets.FirstOrDefault(s => s.Set.Id == keep) ?? Sets.FirstOrDefault();
    }

    [RelayCommand]
    private async Task NewSet(string? template)
    {
        var tpl = TextHighlighter.Templates.FirstOrDefault(t => t.Name == template);
        var set = new HighlightSet
        {
            Name = tpl.Name ?? "Neues Regelset",
            IsPersonal = !CanShare,
            Rules = tpl.Rules?.ConvertAll(r => r.Clone()) ?? [new HighlightRule { Pattern = "error", Foreground = "#FF7B72", Bold = true }],
        };
        await PersistAsync(set);
        Status = CanShare ? "Regelset angelegt (für alle Benutzer der Datenquelle). Über „Nur für mich“ lässt es sich persönlich machen." : "Persönliches Regelset angelegt.";
    }

    // ---- Eigenes Wort schnell hinzufügen ----
    public IReadOnlyList<ColorPreset> WordColors { get; } = [.. ColorPreset.Foregrounds.Skip(1)];
    [ObservableProperty] public partial string QuickWord { get; set; } = "";
    [ObservableProperty] public partial ColorPreset QuickColor { get; set; } = ColorPreset.Foregrounds[3];
    [ObservableProperty] public partial bool QuickWholeWord { get; set; } = true;

    [RelayCommand]
    private void AddWord()
    {
        var word = QuickWord.Trim();
        if (word.Length == 0 || SelectedSet is null) return;
        Rules.Add(new RuleRow(QuickHighlightDialogViewModel.WordRule(word, QuickWholeWord, QuickColor.Hex, null, bold: true), RulesChanged));
        QuickWord = "";
        RulesChanged();
        Status = $"„{word}“ hinzugefügt – „Regelset speichern“ nicht vergessen.";
    }

    [RelayCommand]
    private void AddRule()
    {
        Rules.Add(new RuleRow(new HighlightRule { Pattern = "", Foreground = "#F5CD6B" }, RulesChanged));
        MarkDirty();
    }

    [RelayCommand]
    private void RemoveRule(RuleRow? row)
    {
        if (row is null) return;
        Rules.Remove(row);
        RulesChanged();
    }

    [RelayCommand]
    private void MoveUp(RuleRow? row)
    {
        var i = row is null ? -1 : Rules.IndexOf(row);
        if (i <= 0) return;
        Rules.Move(i, i - 1);
        RulesChanged();
    }

    [RelayCommand]
    private void MoveDown(RuleRow? row)
    {
        var i = row is null ? -1 : Rules.IndexOf(row);
        if (i < 0 || i >= Rules.Count - 1) return;
        Rules.Move(i, i + 1);
        RulesChanged();
    }

    [RelayCommand]
    private async Task SaveSet()
    {
        if (SelectedSet is not { } row) return;
        if (string.IsNullOrWhiteSpace(SetName)) { Status = "Bitte einen Namen vergeben."; return; }
        if (Rules.FirstOrDefault(r => r.HasError) is { } bad) { Status = $"Regel „{bad.Pattern}“: {bad.Error}"; return; }

        var set = row.Set.Clone();
        set.Name = SetName.Trim();
        set.IsDefault = SetIsDefault;
        set.Rules = [.. Rules.Where(r => !string.IsNullOrWhiteSpace(r.Pattern)).Select(r => r.ToModel())];
        await PersistAsync(set);
        Status = $"„{set.Name}“ gespeichert – offene SSH-Tabs wurden aktualisiert.";
    }

    /// <summary>Zwischen „Für alle“ (Datenquelle) und „Nur für mich“ (lokal) wechseln.</summary>
    [RelayCommand]
    private async Task ToggleScope()
    {
        if (SelectedSet is not { } row) return;
        if (!row.Set.IsPersonal && !CanShare) return;
        var copy = row.Set.Clone();
        await DeleteCoreAsync(row.Set);
        copy.Id = Guid.CreateVersion7();
        copy.Version = 0;
        copy.IsPersonal = !row.Set.IsPersonal;
        if (!copy.IsPersonal && !CanShare) copy.IsPersonal = true;
        await PersistAsync(copy);
        Status = copy.IsPersonal ? "Regelset ist jetzt persönlich (nur auf diesem Rechner für dich)." : "Regelset steht jetzt allen Benutzern der Datenquelle zur Verfügung.";
    }

    [RelayCommand]
    private async Task DeleteSet()
    {
        if (SelectedSet is not { } row) return;
        if (!ConfirmDeleteSet)
        {
            ConfirmDeleteSet = true;
            Status = "Zum Löschen des Regelsets erneut klicken.";
            return;
        }
        await DeleteCoreAsync(row.Set);
        await _main.ReloadLibraryAsync();
        _main.ApplyTerminalSettingsToTabs();
        Reload();
        Status = $"„{row.Name}“ gelöscht.";
    }

    private async Task DeleteCoreAsync(HighlightSet set)
    {
        if (set.IsPersonal)
        {
            _main.Settings.PersonalHighlightSets.RemoveAll(s => s.Id == set.Id);
            _main.Settings.Save();
        }
        else if (_main.Source is { } source)
        {
            await source.DeleteHighlightSetAsync(set.Id);
        }
    }

    private async Task PersistAsync(HighlightSet set)
    {
        try
        {
            await _main.PersistHighlightSetAsync(set);
        }
        catch (Exception ex)
        {
            Status = $"Speichern fehlgeschlagen: {ex.Message}";
            return;
        }
        Reload(set.Id);
        IsDirty = false;
    }
}

// ═════════════════════════════ Markierten Text hervorheben ═════════════════════════════

public sealed record HighlightTarget(Guid? SetId, string Name)
{
    public override string ToString() => Name;
}

/// <summary>Aus dem Terminal: markierten Text als Regel in ein Regelset übernehmen.</summary>
public sealed partial class QuickHighlightDialogViewModel : DialogViewModel
{
    public const string NewSetName = "Eigene Wörter";

    public QuickHighlightDialogViewModel(string text, IReadOnlyList<HighlightSet> sets, Guid? preferredSet)
    {
        Text = text;
        Targets = [.. sets.OrderBy(s => s.IsPersonal).ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase)
                         .Select(s => new HighlightTarget(s.Id, $"{s.Name} ({(s.IsPersonal ? "persönlich" : "für alle")}{(s.IsDefault ? ", Standard" : "")})")),
                   new HighlightTarget(null, $"Neues persönliches Set „{NewSetName}“")];
        Target = Targets.FirstOrDefault(t => t.SetId == preferredSet && preferredSet is not null) ?? Targets[0];
        UpdatePreview();
    }

    public override string Title => "Text hervorheben";
    public override string ConfirmText => "Hinzufügen";

    public string Text { get; }
    public IReadOnlyList<HighlightTarget> Targets { get; }
    public IReadOnlyList<ColorPreset> Foregrounds { get; } = [.. ColorPreset.Foregrounds.Skip(1)];
    public IReadOnlyList<ColorPreset> Backgrounds => ColorPreset.Backgrounds;
    public PreviewTerminal Preview { get; } = new(60, 1);

    [ObservableProperty] public partial HighlightTarget Target { get; set; }
    [ObservableProperty] public partial ColorPreset Foreground { get; set; } = ColorPreset.Foregrounds[3];
    [ObservableProperty] public partial ColorPreset Background { get; set; } = ColorPreset.Backgrounds[0];
    [ObservableProperty] public partial bool Bold { get; set; } = true;
    [ObservableProperty] public partial bool Underline { get; set; }
    [ObservableProperty] public partial bool WholeWord { get; set; } = true;
    [ObservableProperty] public partial bool IgnoreCase { get; set; } = true;
    [ObservableProperty] public partial TextHighlighter? PreviewHighlighter { get; set; }

    protected override void OnPropertyChanged(System.ComponentModel.PropertyChangedEventArgs e)
    {
        base.OnPropertyChanged(e);
        if (e.PropertyName is nameof(Foreground) or nameof(Background) or nameof(Bold) or nameof(Underline) or nameof(WholeWord) or nameof(IgnoreCase))
            UpdatePreview();
    }

    private void UpdatePreview()
    {
        PreviewHighlighter = new TextHighlighter([ToRule()]);
        Preview.Show($"... {Text} ...");
    }

    public HighlightRule ToRule()
    {
        var r = WordRule(Text, WholeWord, Foreground?.Hex, Background?.Hex, Bold);
        r.Underline = Underline;
        r.IgnoreCase = IgnoreCase;
        return r;
    }

    /// <summary>Regel für einen festen Text; „ganzes Wort“ wird als Regex mit Wortgrenzen umgesetzt.</summary>
    public static HighlightRule WordRule(string text, bool wholeWord, string? fg, string? bg, bool bold) => wholeWord
        ? new HighlightRule { Pattern = @"(?<![\w-])" + System.Text.RegularExpressions.Regex.Escape(text) + @"(?![\w-])", IsRegex = true, Foreground = fg, Background = bg, Bold = bold }
        : new HighlightRule { Pattern = text, Foreground = fg, Background = bg, Bold = bold };
}
