using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using ITDesk.App.Services;
using ITDesk.Protocols.Remote.Plugins;

namespace ITDesk.App.ViewModels;

/// <summary>Ein installiertes Plugin in der Verwaltung: alles, was es tut, steht offen da, bevor es aktiviert wird.</summary>
public sealed partial class PluginRow : ObservableObject
{
    private static readonly IBrush OnBrush = new SolidColorBrush(Color.Parse("#2E9D5B"));
    private static readonly IBrush WarnBrush = new SolidColorBrush(Color.Parse("#E0A030"));
    private static readonly IBrush ErrorBrush = new SolidColorBrush(Color.Parse("#D9534F"));
    private static readonly IBrush OffBrush = new SolidColorBrush(Color.Parse("#8A8F98"));

    private readonly PluginRegistry _registry;

    public PluginRow(PluginDefinition definition, PluginRegistry registry)
    {
        Definition = definition;
        _registry = registry;
        var m = definition.Manifest;
        Name = m?.Name ?? $"Ordner „{definition.Source}“";
        Meta = m is null ? "Ungültiges Manifest" : $"{m.Version}  ·  von {m.Author}  ·  ID {m.Id}";
        Description = m?.Description ?? "";
        Errors = definition.Errors;
        Launches = m is null ? [] : m.Launch.Select(l => $"{PlatformName(l.Key)}: {l.Value.Program} {string.Join(' ', l.Value.Arguments.Select(a => a.Contains(' ') ? $"\"{a}\"" : a))}".TrimEnd()).ToList();
        PasswordText = m?.PasswordMode switch
        {
            PluginPasswordMode.Environment => $"Passwort: als Umgebungsvariable {m.PasswordVariable} (nie in der Befehlszeile)",
            PluginPasswordMode.Clipboard => "Passwort: wird in die Zwischenablage gelegt",
            _ => "Passwort: wird nicht übergeben",
        };
        FieldsText = m is null || m.Fields.Count == 0 ? "" : "Felder: " + string.Join(", ", m.Fields.Select(f => f.Label));
        Fingerprint = $"SHA-256 {definition.Sha256Hex[..16]}…";
    }

    public PluginDefinition Definition { get; }
    public string Name { get; }
    public string Meta { get; }
    public string Description { get; }
    public IReadOnlyList<string> Errors { get; }
    public bool HasErrors => Errors.Count > 0;
    public IReadOnlyList<string> Launches { get; }
    public string PasswordText { get; }
    public string FieldsText { get; }
    public string Fingerprint { get; }
    public string? Homepage => Definition.Manifest?.Homepage;
    public bool SupportsThisSystem => Definition.Supports(PluginDefinition.CurrentPlatform);

    public bool IsEnabled => _registry.IsEnabled(Definition);
    public bool CanToggle => Definition.IsValid;
    public string ToggleText => IsEnabled ? "Deaktivieren" : _registry.IsChanged(Definition) ? "Geprüft – erneut aktivieren" : "Aktivieren";

    public string StatusText =>
        !Definition.IsValid ? "Fehlerhaft" : IsEnabled ? "Aktiv" : _registry.IsChanged(Definition) ? "Geändert – deaktiviert" : "Aus";
    public IBrush StatusBrush =>
        !Definition.IsValid ? ErrorBrush : IsEnabled ? OnBrush : _registry.IsChanged(Definition) ? WarnBrush : OffBrush;

    [RelayCommand]
    private void Toggle()
    {
        _registry.SetEnabled(Definition, !IsEnabled);
        OnPropertyChanged(string.Empty);
    }

    private static string PlatformName(PluginPlatform p) => p switch { PluginPlatform.Windows => "Windows", PluginPlatform.MacOS => "macOS", _ => "Linux" };
}

/// <summary>Werkzeuge → Plugins: installierte Manifest-Plugins prüfen, aktivieren und deaktivieren.</summary>
public sealed partial class PluginsDialogViewModel : DialogViewModel
{
    private readonly PluginRegistry _registry;

    public PluginsDialogViewModel(PluginRegistry registry)
    {
        _registry = registry;
        Fill();
    }

    public override string Title => "Plugins";
    public override string ConfirmText => "Schließen";
    public override Avalonia.Thickness ContentPadding => new(0);

    public string FolderPath => PluginRegistry.Directory;
    public ObservableCollection<PluginRow> Rows { get; } = [];
    public bool IsEmpty => Rows.Count == 0;

    private void Fill()
    {
        Rows.Clear();
        foreach (var p in _registry.All) Rows.Add(new PluginRow(p, _registry));
        OnPropertyChanged(nameof(IsEmpty));
    }

    [RelayCommand]
    private void Reload()
    {
        _registry.Reload();
        Fill();
    }

    [RelayCommand]
    private void OpenFolder()
    {
        try
        {
            Directory.CreateDirectory(PluginRegistry.Directory);
            Process.Start(new ProcessStartInfo(PluginRegistry.Directory) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Error = $"Ordner lässt sich nicht öffnen: {ex.Message}";
        }
    }
}
