using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;

namespace ITDesk.App.ViewModels;

/// <summary>Aktionen aus dem Kontextmenü des Baums (Ordner öffnen, Duplizieren, Umbenennen, Verschieben, alle auf-/zuklappen).</summary>
public partial class MainViewModel
{
    /// <summary>Ab so vielen Sitzungen fragt „Ordner öffnen“ vorher nach.</summary>
    private const int OpenFolderConfirmThreshold = 10;

    public FolderNodeViewModel? SelectedFolderNode => SelectedNode as FolderNodeViewModel;

    // ---- Mehrfachauswahl ----

    private List<NodeViewModel> _treeSelection = [];

    /// <summary>Alle markierten Knoten (Strg-/Umschalt-Klick). Bei Einzelauswahl genau <see cref="SelectedNode"/>.</summary>
    public IReadOnlyList<NodeViewModel> TreeSelection => _treeSelection.Count > 0 ? _treeSelection : SelectedNode is { } n ? [n] : [];

    public bool IsMultiSelection => _treeSelection.Count > 1;
    public bool IsSingleSelection => !IsMultiSelection;
    public string OpenSelectionHeader => $"Öffnen ({TreeSelectionEntries().Count})";
    public string DeleteHeader => IsMultiSelection ? $"Löschen ({_treeSelection.Count})" : "Löschen";

    /// <summary>Vom Baum gemeldete Markierung übernehmen.</summary>
    public void SetTreeSelection(IEnumerable<NodeViewModel> nodes)
    {
        _treeSelection = nodes.Distinct().ToList();
        NotifyTreeActionProperties();
    }

    /// <summary>Ids der obersten markierten Knoten: Inhalt markierter Ordner zählt nicht doppelt.</summary>
    private IReadOnlyList<Guid> TopLevelSelectionIds() => TreeMoves.TopLevelSelection(
        TreeSelection.Select(n => n switch
        {
            FolderNodeViewModel f => new TreeItemRef(f.Id, true, f.Folder.ParentId),
            EntryNodeViewModel e => new TreeItemRef(e.Id, false, e.Entry.FolderId),
            _ => new TreeItemRef(n.Id, false, null),
        }), _folders.Values);

    /// <summary>Öffenbare Einträge der Markierung, markierte Ordner samt Inhalt.</summary>
    private IReadOnlyList<Entry> TreeSelectionEntries()
    {
        var result = new List<Entry>();
        var seen = new HashSet<Guid>();
        foreach (var node in TreeSelection)
        {
            IEnumerable<Entry> found = node switch
            {
                EntryNodeViewModel e when EntryActions.IsOpenable(e.Entry.Type) => [e.Entry],
                FolderNodeViewModel f => EntryActions.CollectOpenable(_entries.Values, _folders.Values, f.Id),
                _ => [],
            };
            foreach (var entry in found)
                if (seen.Add(entry.Id)) result.Add(entry);
        }
        return result;
    }

    // Sichtbarkeit der Menüeinträge: Unpassendes wird ausgeblendet, nicht ausgegraut.
    // Bei Mehrfachauswahl gelten nur die gemeinsamen Aktionen (Öffnen, Verschieben, Löschen).
    private NodeViewModel? SingleNode => IsMultiSelection ? null : SelectedNode;
    private EntryNodeViewModel? SingleEntry => SingleNode as EntryNodeViewModel;

    public bool IsEntrySelected => SingleNode is EntryNodeViewModel;
    public bool IsFolderSelected => SingleNode is FolderNodeViewModel;
    public bool IsAnySelected => SelectedNode is not null;
    public bool IsSingleAnySelected => SingleNode is not null;
    public bool CanOpenSelectedFolder => OpenableInSelectedFolder().Count > 0;
    public bool CanOpenSelection => IsMultiSelection && TreeSelectionEntries().Count > 0;
    public bool SelectedHasUsername => SingleEntry?.Entry is { Username.Length: > 0 };
    public bool SelectedHasPassword => SingleEntry?.Entry.HasPassword == true;
    public bool SelectedHasUsernameAndPassword => SelectedHasUsername && SelectedHasPassword;
    public bool SelectedHasHost => SingleEntry?.Entry is { Host.Length: > 0 };
    public bool SelectedHasUrl => SingleEntry?.Entry is { Url.Length: > 0 };
    public bool SelectedHasDomain => SingleEntry?.Entry is { Domain.Length: > 0 };
    public bool SelectedHasOtp => SingleEntry?.Entry.HasOtp == true;
    public bool SelectedIsEmbeddable => !IsMultiSelection && IsEmbeddableEntry();
    public bool SelectedIsSsh => SingleEntry?.Entry.Type == ConnectionType.Ssh;
    public bool SelectedIsIpmi => SingleEntry?.Entry.Type == ConnectionType.Ipmi;
    public bool SelectedCanOpenWith => SelectedIsEmbeddable || SelectedIsSsh || SelectedIsIpmi || SelectedSupportsOtherCredentials;
    public bool SelectedSupportsOtherCredentials => SingleEntry?.Entry.Type is { } t && EntryActions.IsOpenable(t)
        && ConnectionTypeInfo.HasUsername(t) && t is not ConnectionType.Document;
    public bool ShowFolderPermissions => !IsMultiSelection && CanEditFolderPermissions;

    public string OpenFolderHeader
    {
        get
        {
            var n = OpenableInSelectedFolder().Count;
            return n == 1 ? "Ordner öffnen (1 Sitzung)" : $"Ordner öffnen ({n} Sitzungen)";
        }
    }

    /// <summary>Nach jedem Auswahlwechsel die Menü-Sichtbarkeiten neu melden.</summary>
    private void NotifyTreeActionProperties()
    {
        foreach (var name in (string[])[nameof(SelectedFolderNode), nameof(IsEntrySelected), nameof(IsFolderSelected), nameof(IsAnySelected),
                     nameof(IsSingleAnySelected), nameof(IsMultiSelection), nameof(IsSingleSelection), nameof(CanOpenSelection),
                     nameof(OpenSelectionHeader), nameof(DeleteHeader), nameof(ShowFolderPermissions), nameof(TreeSelection),
                     nameof(CanOpenSelectedFolder), nameof(OpenFolderHeader), nameof(SelectedHasUsername), nameof(SelectedHasPassword),
                     nameof(SelectedHasUsernameAndPassword), nameof(SelectedHasHost), nameof(SelectedHasUrl), nameof(SelectedHasDomain),
                     nameof(SelectedHasOtp), nameof(SelectedIsSsh), nameof(SelectedIsEmbeddable), nameof(SelectedIsIpmi), nameof(SelectedCanOpenWith),
                     nameof(SelectedSupportsOtherCredentials)])
            OnPropertyChanged(name);
        OpenFolderCommand.NotifyCanExecuteChanged();
        ConnectWithCredentialsCommand.NotifyCanExecuteChanged();
        DuplicateCommand.NotifyCanExecuteChanged();
        RenameCommand.NotifyCanExecuteChanged();
        MoveToCommand.NotifyCanExecuteChanged();
        OpenSelectionCommand.NotifyCanExecuteChanged();
    }

    private IReadOnlyList<Entry> OpenableInSelectedFolder() => SingleNode is FolderNodeViewModel f
        ? EntryActions.CollectOpenable(_entries.Values, _folders.Values, f.Id)
        : [];

    // ---- Ordner öffnen ----

    [RelayCommand(CanExecute = nameof(CanOpenSelectedFolder))]
    private async Task OpenFolder()
    {
        if (SelectedNode is not FolderNodeViewModel folder) return;
        var entries = OpenableInSelectedFolder();
        if (entries.Count == 0) return;
        if (entries.Count >= OpenFolderConfirmThreshold
            && !await ShowDialogAsync(new ConfirmDialogViewModel("Ordner öffnen",
                $"Im Ordner „{folder.Name}“ (mit Unterordnern) liegen {entries.Count} Sitzungen. Alle öffnen?",
                "Alle öffnen", danger: false, Controls.Icons.Play)))
            return;
        foreach (var entry in entries) await LaunchAsync(entry);
        StatusText = $"{entries.Count} Sitzung(en) aus „{folder.Name}“ geöffnet.";
    }

    [RelayCommand(CanExecute = nameof(CanOpenSelection))]
    private async Task OpenSelection()
    {
        var entries = TreeSelectionEntries();
        if (entries.Count == 0) return;
        if (entries.Count >= OpenFolderConfirmThreshold
            && !await ShowDialogAsync(new ConfirmDialogViewModel("Sitzungen öffnen",
                $"Die Markierung enthält {entries.Count} Sitzungen. Alle öffnen?", "Alle öffnen", danger: false, Controls.Icons.Play)))
            return;
        foreach (var entry in entries) await LaunchAsync(entry);
        StatusText = $"{entries.Count} Sitzung(en) geöffnet.";
    }

    // ---- Mit anderen Zugangsdaten ----

    [RelayCommand(CanExecute = nameof(SelectedSupportsOtherCredentials))]
    private async Task ConnectWithCredentials()
    {
        if (SelectedEntry is not { } node) return;
        var entry = node.Entry;
        var dlg = new CredentialsDialogViewModel(entry.Target ?? entry.Name, null,
            "Die Sitzung wird einmalig mit diesen Zugangsdaten geöffnet. Gespeichert wird nichts.", canSave: false)
        {
            ForSsh = entry.Type == ConnectionType.Ssh,
        };
        if (!await ShowDialogAsync(dlg)) return;
        var once = entry.Clone();
        once.Username = dlg.Username;
        once.HasPassword = dlg.Password.Length > 0;
        await LaunchAsync(once, passwordOverride: dlg.Password.Length > 0 ? dlg.Password : null, hasOverride: true);
    }

    // ---- Duplizieren, Umbenennen, Verschieben ----

    [RelayCommand(CanExecute = nameof(IsEntrySelected))]
    private async Task Duplicate()
    {
        if (_source is null || SelectedEntry is not { } node) return;
        var source = node.Entry;
        var copy = EntryActions.Duplicate(source);
        try
        {
            // Passwort und OTP liegen getrennt verschlüsselt: ausdrücklich mitkopieren.
            var password = source.HasPassword ? await _source.GetPasswordAsync(source.Id) : null;
            var otp = source.HasOtp ? await _source.GetOtpAsync(source.Id) : null;
            await SaveAndRefresh(async () => await _source.SaveEntryAsync(copy,
                    password is null ? PasswordChange.Clear : PasswordChange.Set(password),
                    otp is null ? PasswordChange.Clear : PasswordChange.Set(otp)),
                () => _entries[copy.Id] = copy, copy.FolderId, copy.Id);
        }
        catch (Exception ex)
        {
            StatusText = $"Duplizieren fehlgeschlagen: {ex.Message}";
            return;
        }
        StatusText = $"„{copy.Name}“ angelegt.";
        if (_entries.ContainsKey(copy.Id)) await Edit();
    }

    [RelayCommand(CanExecute = nameof(IsAnySelected))]
    private async Task Rename()
    {
        if (_source is null || SelectedNode is not { } node) return;
        var dlg = new PromptDialogViewModel(node.Name, "", "Neuer Name", echo: true, title: "Umbenennen", confirmText: "Umbenennen")
        {
            Answer = node.Name,
        };
        if (!await ShowDialogAsync(dlg)) return;
        var name = dlg.Answer.Trim();
        if (name.Length == 0 || name == node.Name) return;
        switch (node)
        {
            case EntryNodeViewModel e:
            {
                var copy = e.Entry.Clone();
                copy.Name = name;
                await SaveAndRefresh(async () => await _source.SaveEntryAsync(copy, PasswordChange.Keep), () => _entries[copy.Id] = copy, copy.FolderId, copy.Id);
                break;
            }
            case FolderNodeViewModel f:
            {
                var copy = f.Folder.Clone();
                copy.Name = name;
                await SaveAndRefresh(async () => await _source.SaveFolderAsync(copy), () => _folders[copy.Id] = copy, copy.ParentId, copy.Id);
                break;
            }
        }
        StatusText = $"In „{name}“ umbenannt.";
    }

    [RelayCommand(CanExecute = nameof(IsAnySelected))]
    private async Task MoveTo()
    {
        if (_source is null || SelectedNode is not { } node) return;
        var ids = TopLevelSelectionIds();
        if (ids.Count == 0) return;
        // Einzelner Ordner: sich selbst und seine Unterordner gar nicht erst anbieten. Bei Mehrfachauswahl prüft MoveNodesAsync.
        var single = ids.Count == 1;
        var options = BuildFolderOptions(exclude: single && node is FolderNodeViewModel ? node.Id : null);
        var currentParent = single ? ParentOf(ids[0]) : null;
        var dlg = new FolderPickerDialogViewModel(single ? node.Name : $"{ids.Count} Elemente", options,
            options.FirstOrDefault(o => o.Id == currentParent) ?? FolderOption.Root);
        if (!await ShowDialogAsync(dlg) || dlg.SelectedFolder is not { } target) return;
        await MoveNodesAsync(ids, target.Id);
    }

    /// <summary>Elternordner eines Eintrags oder Ordners (null = oberste Ebene oder unbekannt).</summary>
    private Guid? ParentOf(Guid id) => _entries.TryGetValue(id, out var e) ? e.FolderId
        : _folders.TryGetValue(id, out var f) ? f.ParentId : null;

    /// <summary>Lässt sich die Gruppe nach <paramref name="target"/> verschieben? Mindestens ein Knoten muss sich bewegen, kein Ordner in sich selbst.</summary>
    public bool CanMoveNodes(IReadOnlyList<Guid> ids, Guid? target)
    {
        if (_source is null || ids.Count == 0 || (target is { } t && !_folders.ContainsKey(t))) return false;
        var anyChange = false;
        foreach (var id in ids)
        {
            if (_folders.ContainsKey(id) && !TreeMoves.CanMoveFolder(_folders.Values, id, target)) return false;
            if (!_entries.ContainsKey(id) && !_folders.ContainsKey(id)) continue;
            if (ParentOf(id) != target) anyChange = true;
        }
        return anyChange;
    }

    /// <summary>Ids der markierten Knoten für Drag &amp; Drop: die ganze Markierung, wenn der gezogene Knoten dazugehört.</summary>
    public IReadOnlyList<Guid> DragIdsFor(NodeViewModel dragged) => TreeSelection.Contains(dragged) ? TopLevelSelectionIds() : [dragged.Id];

    /// <summary>Verschiebt Einträge und Ordner (Drag &amp; Drop, „Verschieben nach …“). Ungültige Ordner-Ziele werden übersprungen.</summary>
    public async Task MoveNodesAsync(IReadOnlyList<Guid> ids, Guid? target)
    {
        if (_source is null) return;
        var moved = 0;
        var skipped = 0;
        Guid? last = null;
        try
        {
            foreach (var id in ids)
            {
                if (_entries.TryGetValue(id, out var entry))
                {
                    if (entry.FolderId == target) continue;
                    var copy = entry.Clone();
                    copy.FolderId = target;
                    await _source.SaveEntryAsync(copy, PasswordChange.Keep);
                    _entries[copy.Id] = copy;
                }
                else if (_folders.TryGetValue(id, out var folder))
                {
                    if (folder.ParentId == target) continue;
                    if (!TreeMoves.CanMoveFolder(_folders.Values, id, target)) { skipped++; continue; }
                    var copy = folder.Clone();
                    copy.ParentId = target;
                    await _source.SaveFolderAsync(copy);
                    _folders[copy.Id] = copy;
                }
                else continue;
                moved++;
                last = id;
            }
        }
        catch (ConflictException ex)
        {
            StatusText = ex.Message;
            await ReloadFromSourceAsync();
            return;
        }
        catch (Exception ex)
        {
            StatusText = $"Verschieben fehlgeschlagen: {ex.Message}";
            if (moved > 0) RebuildTree();
            return;
        }
        if (moved == 0)
        {
            if (skipped > 0) StatusText = "Ein Ordner kann nicht in sich selbst oder einen Unterordner verschoben werden.";
            return;
        }
        RefreshDocumentTabs();
        ExpandPathTo(target);
        RebuildTree();
        if (last is { } sel) SelectById(sel);
        var where = target is { } t && _folders.TryGetValue(t, out var tf) ? $"„{tf.Name}“" : "die oberste Ebene";
        StatusText = (moved == 1 ? "1 Element" : $"{moved} Elemente") + $" nach {where} verschoben."
            + (skipped > 0 ? $" {skipped} übersprungen (Ordner in sich selbst)." : "");
    }

    // ---- Alle erweitern / reduzieren ----

    [RelayCommand]
    private void ExpandAll() => SetAllExpanded(Nodes, true);

    [RelayCommand]
    private void CollapseAll() => SetAllExpanded(Nodes, false);

    private static void SetAllExpanded(IEnumerable<NodeViewModel> nodes, bool expanded)
    {
        foreach (var node in nodes.OfType<FolderNodeViewModel>())
        {
            node.IsExpanded = expanded;
            SetAllExpanded(node.Children, expanded);
        }
    }
}
