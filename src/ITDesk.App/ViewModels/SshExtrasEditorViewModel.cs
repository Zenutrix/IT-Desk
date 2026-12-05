using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Controls;
using ITDesk.Core;
using ITDesk.Terminal;

namespace ITDesk.App.ViewModels;

/// <summary>
/// Zusatzteil des Sitzungseditors für SSH: Schlüsseldatei, Jump-Host-Kette und abweichende Terminal-Darstellung.
/// Liest aus der Sitzung und schreibt mit <see cref="ApplyTo"/> zurück.
/// </summary>
public sealed partial class SshExtrasEditorViewModel : ViewModelBase
{
    private readonly Func<string, Task<string?>>? _pickFile;

    public SshExtrasEditorViewModel(Entry entry, IReadOnlyList<Entry> sshEntries, Func<string, Task<string?>>? pickFile)
    {
        _pickFile = pickFile;
        SessionChoices = [new ChoiceOption(null, "Direkt eingeben …"), .. sshEntries.Where(e => e.Id != entry.Id)
            .OrderBy(e => e.Name, StringComparer.CurrentCultureIgnoreCase)
            .Select(e => new ChoiceOption(e.Id, $"{e.Name}  ·  {e.Host}"))];

        KeyFilePath = entry.SshExtras?.KeyFilePath ?? "";
        AllowLegacyAlgorithms = entry.SshExtras?.AllowLegacyAlgorithms ?? false;
        foreach (var hop in JumpChain.HopsOf(entry)) Hops.Add(JumpHopRow.From(hop, SessionChoices));

        Terminal = new TerminalOverrideEditorViewModel(entry.TerminalOverride);
    }

    public IReadOnlyList<ChoiceOption> SessionChoices { get; }
    public bool CanBrowse => _pickFile is not null;

    // ---- Schlüsseldatei ----

    [ObservableProperty] public partial string KeyFilePath { get; set; }

    /// <summary>Ältere SSH-Verfahren für alte Geräte.</summary>
    [ObservableProperty] public partial bool AllowLegacyAlgorithms { get; set; }

    [RelayCommand]
    private async Task BrowseKeyFile()
    {
        if (_pickFile is null) return;
        if (await _pickFile("Privaten SSH-Schlüssel auswählen") is { } path) KeyFilePath = path;
    }

    // ---- Jump-Hosts ----

    public ObservableCollection<JumpHopRow> Hops { get; } = [];

    /// <summary>Kette im OpenSSH-Stil für die Vorschau („a,b@c:2222“).</summary>
    public string JumpPreview => string.Join(",", Hops
        .Select(h => h.IsDirect ? h.Target.Trim() : h.Selected?.Display.Split("  ·  ")[0] ?? "")
        .Where(t => t.Length > 0));

    [RelayCommand]
    private void AddHop() => Hops.Add(new JumpHopRow(SessionChoices) { Selected = SessionChoices.Count > 1 ? SessionChoices[1] : SessionChoices[0] });

    [RelayCommand]
    private void RemoveHop(JumpHopRow? row)
    {
        if (row is not null) Hops.Remove(row);
    }

    [RelayCommand]
    private void MoveHopUp(JumpHopRow? row)
    {
        if (row is null) return;
        var i = Hops.IndexOf(row);
        if (i > 0) Hops.Move(i, i - 1);
    }

    // ---- Terminal ----

    public TerminalOverrideEditorViewModel Terminal { get; }

    /// <summary>Eingaben prüfen; null = in Ordnung, sonst Fehlertext.</summary>
    public string? Validate()
    {
        foreach (var hop in Hops)
        {
            if (hop.IsDirect && !SshTarget.TryParse(hop.Target, out _, out _, out _))
                return $"Jump-Host „{hop.Target}“ ist ungültig (erwartet: benutzer@host:port).";
        }
        if (Hops.Count > JumpChain.MaxHops) return $"Höchstens {JumpChain.MaxHops} Jump-Hosts.";
        return null;
    }

    /// <summary>Werte in die Sitzung übernehmen (nur für SSH; sonst wird alles entfernt).</summary>
    public void ApplyTo(Entry entry, bool isSsh)
    {
        entry.TerminalOverride = isSsh ? Terminal.ToProfile() : null;
        if (!isSsh)
        {
            entry.SshExtras = null;
            entry.JumpHostId = null;
            return;
        }

        var hops = Hops.Select(h => h.ToModel()).Where(h => h is not null).Select(h => h!).ToList();
        // Genau ein Verweis auf eine Sitzung: wie bisher speichern (auch ältere Versionen verstehen ihn).
        if (hops is [{ EntryId: { } single }])
        {
            entry.JumpHostId = single;
            hops = [];
        }
        else entry.JumpHostId = null;

        var extras = new SshExtras
        {
            KeyFilePath = string.IsNullOrWhiteSpace(KeyFilePath) ? null : KeyFilePath.Trim(),
            JumpHops = hops,
            AllowLegacyAlgorithms = AllowLegacyAlgorithms,
        };
        entry.SshExtras = extras.IsEmpty ? null : extras;
    }
}

/// <summary>Ein Jump-Host im Editor: Sitzung auswählen oder „benutzer@host:port“ eingeben.</summary>
public sealed partial class JumpHopRow(IReadOnlyList<ChoiceOption> choices) : ViewModelBase
{
    public IReadOnlyList<ChoiceOption> Choices { get; } = choices;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsDirect))]
    public partial ChoiceOption? Selected { get; set; }

    [ObservableProperty] public partial string Target { get; set; } = "";

    public bool IsDirect => Selected?.Id is null;

    public static JumpHopRow From(JumpHop hop, IReadOnlyList<ChoiceOption> choices)
    {
        var row = new JumpHopRow(choices);
        if (hop.EntryId is { } id)
        {
            // Verweis auf eine gelöschte Sitzung bleibt sichtbar, damit er nicht stillschweigend verschwindet.
            row.Selected = choices.FirstOrDefault(c => c.Id == id) ?? new ChoiceOption(id, "(gelöschte Sitzung)");
        }
        else
        {
            row.Selected = choices[0];
            row.Target = hop.Target ?? "";
        }
        return row;
    }

    public JumpHop? ToModel() =>
        Selected?.Id is { } id ? new JumpHop { EntryId = id }
        : string.IsNullOrWhiteSpace(Target) ? null
        : new JumpHop { Target = Target.Trim() };
}

/// <summary>Abweichende Terminal-Darstellung einer Sitzung; jede Auswahl „wie global“ bleibt null.</summary>
public sealed partial class TerminalOverrideEditorViewModel : ViewModelBase
{
    public const string Global = "Wie global";

    public TerminalOverrideEditorViewModel(TerminalProfile? current)
    {
        Fonts = [Global, .. TerminalFonts.Installed()];
        Themes = [new ThemeChoice(null, Global), .. TerminalThemes.All.Select(t => new ThemeChoice(t.Key, t.IsLight ? $"{t.Name} (hell)" : t.Name))];
        CursorChoices = [Global, "Block", "Unterstrich", "Balken"];
        BlinkChoices = [Global, "Blinkt", "Blinkt nicht"];
        BellChoices = [Global, "Aus", "Aufblinken", "Ton", "Aufblinken und Ton"];

        IsEnabled = current is { IsEmpty: false };
        SelectedFont = Fonts.FirstOrDefault(f => f.Equals(current?.FontFamily, StringComparison.OrdinalIgnoreCase)) ?? Global;
        FontSizeText = current?.FontSize is { } size ? size.ToString("0", System.Globalization.CultureInfo.InvariantCulture) : "";
        SelectedTheme = Themes.FirstOrDefault(t => t.Key == current?.Theme) ?? Themes[0];
        SelectedCursor = CursorChoices[Math.Max(0, Array.IndexOf(TerminalProfile.CursorStyles, current?.CursorStyle) + 1)];
        SelectedBlink = current?.CursorBlink switch { true => BlinkChoices[1], false => BlinkChoices[2], _ => Global };
        ScrollbackText = current?.Scrollback?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "";
        SelectedBell = BellChoices[Math.Max(0, Array.IndexOf(TerminalProfile.BellModes, current?.Bell) + 1)];
    }

    public IReadOnlyList<string> Fonts { get; }
    public IReadOnlyList<ThemeChoice> Themes { get; }
    public IReadOnlyList<string> CursorChoices { get; }
    public IReadOnlyList<string> BlinkChoices { get; }
    public IReadOnlyList<string> BellChoices { get; }

    /// <summary>Eigene Darstellung für diese Sitzung verwenden.</summary>
    [ObservableProperty] public partial bool IsEnabled { get; set; }
    [ObservableProperty] public partial string SelectedFont { get; set; }
    [ObservableProperty] public partial string FontSizeText { get; set; }
    [ObservableProperty] public partial ThemeChoice SelectedTheme { get; set; }
    [ObservableProperty] public partial string SelectedCursor { get; set; }
    [ObservableProperty] public partial string SelectedBlink { get; set; }
    [ObservableProperty] public partial string ScrollbackText { get; set; }
    [ObservableProperty] public partial string SelectedBell { get; set; }

    /// <summary>Null, wenn nichts abweicht.</summary>
    public TerminalProfile? ToProfile()
    {
        if (!IsEnabled) return null;
        var inv = System.Globalization.CultureInfo.InvariantCulture;
        var p = new TerminalProfile
        {
            FontFamily = SelectedFont is { } f && f != Global ? f : null,
            FontSize = double.TryParse(FontSizeText, System.Globalization.NumberStyles.Float, inv, out var size) ? Math.Clamp(Math.Round(size), 8, 32) : null,
            Theme = SelectedTheme?.Key,
            CursorStyle = IndexOf(CursorChoices, SelectedCursor) is > 0 and var c ? TerminalProfile.CursorStyles[c - 1] : null,
            CursorBlink = IndexOf(BlinkChoices, SelectedBlink) switch { 1 => true, 2 => false, _ => null },
            Scrollback = int.TryParse(ScrollbackText, System.Globalization.NumberStyles.None, inv, out var sb)
                ? Math.Clamp(sb, TerminalProfile.MinScrollback, TerminalProfile.MaxScrollback) : null,
            Bell = IndexOf(BellChoices, SelectedBell) is > 0 and var b ? TerminalProfile.BellModes[b - 1] : null,
        };
        return p.IsEmpty ? null : p;
    }

    private static int IndexOf(IReadOnlyList<string> list, string? value)
    {
        for (var i = 0; i < list.Count; i++) if (list[i] == value) return i;
        return -1;
    }
}

public sealed record ThemeChoice(string? Key, string Display)
{
    public override string ToString() => Display;
}
