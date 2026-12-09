using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using ITDesk.Core;
using ITDesk.Protocols.Remote.Plugins;

namespace ITDesk.App.ViewModels;

/// <summary>Ein Text- oder URL-Feld eines Plugins im Sitzungseditor.</summary>
public sealed partial class PluginFieldInput(PluginField field) : ObservableObject
{
    public PluginField Field { get; } = field;
    public string Label => Field.Label + (Field.Required ? " *" : "");
    public string Placeholder => Field.Hint ?? Field.Default ?? (Field.Kind == PluginFieldKind.Url ? "https://…" : "");

    [ObservableProperty]
    public partial string Value { get; set; } = "";
}

/// <summary>
/// Sitzungseditor für Plugin-Sitzungen: Host, Port, Benutzer, Domäne und Passwort nur, wenn das Manifest sie vorsieht,
/// weitere Felder als Texteingaben (gespeichert als Optionen „plugin.f.&lt;schlüssel&gt;“).
/// </summary>
public sealed partial class EntryDialogViewModel
{
    private PluginManifest? _plugin;

    /// <summary>Manifest der Plugin-Sitzung setzen (vor dem Anzeigen).</summary>
    public void AttachPlugin(PluginManifest manifest)
    {
        _plugin = manifest;
        PluginInputs.Clear();
        foreach (var f in manifest.Fields.Where(f => f.Kind is PluginFieldKind.Text or PluginFieldKind.Url))
            PluginInputs.Add(new PluginFieldInput(f) { Value = Entry.Get(PluginDefinition.FieldOption(f.Key)) ?? (IsNew ? f.Default ?? "" : "") });
        OnPropertyChanged(string.Empty);
    }

    public ObservableCollection<PluginFieldInput> PluginInputs { get; } = [];
    public bool HasPluginInputs => PluginInputs.Count > 0;
    public string PluginName => _plugin?.Name ?? "Plugin";
    public bool IsPlugin => Type == ConnectionType.Plugin;
    public string PluginInfo => _plugin is { } m ? $"Plugin „{m.Name}“ {m.Version} von {m.Author}" : "Das Plugin dieser Sitzung ist nicht installiert oder nicht aktiviert.";

    private PluginField? PluginField(PluginFieldKind kind) => IsPlugin ? _plugin?.Fields.FirstOrDefault(f => f.Kind == kind) : null;

    /// <summary>Bei Plugin-Sitzungen: hat das Manifest dieses Feld? Sonst null (= Verhalten des Typs).</summary>
    private bool? PluginHas(PluginFieldKind kind) => IsPlugin && _plugin is not null ? PluginField(kind) is not null : null;

    private string? PluginPortDefault => PluginField(PluginFieldKind.Port)?.Default;

    private bool RequiresHostHere => IsPlugin ? PluginField(PluginFieldKind.Host)?.Required == true : ConnectionTypeInfo.RequiresHost(Type);

    /// <summary>Passwortzeile: bei Plugins nur, wenn das Manifest ein Passwort vorsieht.</summary>
    public bool ShowPasswordRow => PluginHas(PluginFieldKind.Password) ?? true;

    private string? ValidatePlugin(bool hasPassword)
    {
        if (!IsPlugin || _plugin is null) return null;
        foreach (var input in PluginInputs)
        {
            var v = input.Value.Trim();
            if (v.Length == 0 && input.Field.Required) return $"Bitte „{input.Field.Label}“ ausfüllen.";
            if (v.Length > 1000 || v.Any(char.IsControl)) return $"„{input.Field.Label}“ ist zu lang oder enthält Steuerzeichen.";
            if (v.Length > 0 && input.Field.Kind == PluginFieldKind.Url && !(Uri.TryCreate(v, UriKind.Absolute, out var u) && u.Scheme is "http" or "https"))
                return $"„{input.Field.Label}“ muss eine http- oder https-Adresse sein.";
        }
        if (PluginField(PluginFieldKind.Username) is { Required: true } uf && string.IsNullOrWhiteSpace(Username)) return $"Bitte „{uf.Label}“ ausfüllen.";
        if (PluginField(PluginFieldKind.Password) is { Required: true } pf && !hasPassword) return $"Bitte „{pf.Label}“ eingeben.";
        return null;
    }

    private void ApplyPlugin()
    {
        if (!IsPlugin || _plugin is null) return;
        Entry.Set(PluginDefinition.IdOption, _plugin.Id);
        foreach (var input in PluginInputs)
            Entry.Set(PluginDefinition.FieldOption(input.Field.Key), input.Value.Trim() is { Length: > 0 } v ? v : null);
    }
}
