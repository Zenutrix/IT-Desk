using CommunityToolkit.Mvvm.ComponentModel;

namespace ITDesk.App.ViewModels;

/// <summary>„Verschieben nach …“: Zielordner wählen.</summary>
public sealed partial class FolderPickerDialogViewModel(string itemName, IReadOnlyList<FolderOption> folders, FolderOption current) : DialogViewModel
{
    public override string Title => "Verschieben nach";
    public override string ConfirmText => "Verschieben";
    public string ItemName { get; } = itemName;
    public IReadOnlyList<FolderOption> Folders { get; } = folders;

    [ObservableProperty] public partial FolderOption? SelectedFolder { get; set; } = current;

    protected override Task<bool> ValidateAsync()
    {
        if (SelectedFolder is null) { Error = "Bitte einen Zielordner wählen."; return Task.FromResult(false); }
        return Task.FromResult(true);
    }
}
