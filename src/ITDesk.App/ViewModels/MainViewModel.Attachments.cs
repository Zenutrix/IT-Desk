using System.Collections.ObjectModel;
using System.Diagnostics;
using CommunityToolkit.Mvvm.Input;
using ITDesk.Core;

namespace ITDesk.App.ViewModels;

/// <summary>Zeile in der Anhangliste der Übersicht.</summary>
public sealed record AttachmentRow(Attachment Attachment)
{
    public string Name => Attachment.Name;
    public string Info => $"{SftpTabViewModel.FormatSize(Attachment.Size)} · {Attachment.UpdatedAt.ToLocalTime():dd.MM.yyyy}"
        + (Attachment.UpdatedBy is { Length: > 0 } by ? $" · {by}" : "");
}

/// <summary>Dokument-Anhänge der gewählten Sitzung: anhängen, öffnen, speichern, löschen. Inhalte bleiben verschlüsselt in der Datenquelle.</summary>
public partial class MainViewModel
{
    // Ausführbares wird nie direkt geöffnet, nur gespeichert (Schutz vor untergeschobenen Programmen).
    private static readonly HashSet<string> BlockedOpenExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".exe", ".com", ".bat", ".cmd", ".scr", ".pif", ".msi", ".msp", ".ps1", ".psm1", ".vbs", ".vbe", ".js", ".jse", ".wsf", ".wsh",
        ".hta", ".lnk", ".url", ".jar", ".reg", ".cpl", ".dll", ".sh", ".app", ".command", ".appimage", ".desktop", ".scf", ".inf",
    };

    private int _attachmentLoad;

    public ObservableCollection<AttachmentRow> Attachments { get; } = [];
    public bool HasAttachments => Attachments.Count > 0;

    /// <summary>Anhänge der gewählten Sitzung neu laden (nach Auswahlwechsel oder Änderung).</summary>
    private async Task LoadAttachmentsAsync()
    {
        var ticket = ++_attachmentLoad;
        var entryId = SelectedEntry?.Id;
        IReadOnlyList<Attachment> list = [];
        if (_source is { } source && entryId is { } id)
        {
            try { list = await source.GetAttachmentsAsync(id); }
            catch (Exception ex) when (ex is not OperationCanceledException) { StatusText = $"Anhänge konnten nicht geladen werden: {ex.Message}"; }
        }
        if (ticket != _attachmentLoad) return; // inzwischen andere Sitzung gewählt
        Attachments.Clear();
        foreach (var a in list) Attachments.Add(new AttachmentRow(a));
        OnPropertyChanged(nameof(HasAttachments));
    }

    [RelayCommand(CanExecute = nameof(HasEntry))]
    private async Task AddAttachment()
    {
        if (_source is not { } source || Host is null || SelectedEntry is not { } node) return;
        var files = await Host.PickFilesAsync("Dokumente anhängen");
        var added = 0;
        foreach (var path in files)
        {
            var info = new FileInfo(path);
            if (info.Length > Attachment.MaxBytes)
            {
                StatusText = $"„{info.Name}“ ist zu groß ({SftpTabViewModel.FormatSize(info.Length)}). Erlaubt sind höchstens {Attachment.MaxBytes / 1024 / 1024} MB je Anhang.";
                continue;
            }
            try
            {
                var content = await File.ReadAllBytesAsync(path);
                await source.SaveAttachmentAsync(new Attachment { EntryId = node.Id, Name = info.Name }, content);
                added++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or DataSourceException or ConflictException)
            {
                StatusText = $"„{info.Name}“ wurde nicht angehängt: {ex.Message}";
            }
        }
        if (added > 0) StatusText = added == 1 ? "1 Dokument angehängt (verschlüsselt gespeichert)." : $"{added} Dokumente angehängt (verschlüsselt gespeichert).";
        await LoadAttachmentsAsync();
    }

    [RelayCommand]
    private async Task SaveAttachment(AttachmentRow? row)
    {
        if (row is null || Host is null || await ReadAttachmentAsync(row) is not { } content) return;
        var target = await Host.PickDownloadTargetAsync(row.Name);
        if (target is null) return;
        try
        {
            await File.WriteAllBytesAsync(target, content);
            StatusText = $"„{row.Name}“ gespeichert unter {target}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { StatusText = $"Speichern fehlgeschlagen: {ex.Message}"; }
    }

    /// <summary>
    /// Öffnen mit dem Standardprogramm: Der Inhalt wird dazu entschlüsselt in einen eigenen Temp-Ordner geschrieben,
    /// der beim nächsten Öffnen und beim Beenden geleert wird. Ausführbare Dateien werden nur gespeichert, nie gestartet.
    /// </summary>
    [RelayCommand]
    private async Task OpenAttachment(AttachmentRow? row)
    {
        if (row is null) return;
        if (BlockedOpenExtensions.Contains(Path.GetExtension(row.Name)))
        {
            StatusText = $"„{row.Name}“ ist ausführbar und wird aus Sicherheitsgründen nicht direkt geöffnet – bitte speichern und bewusst prüfen.";
            return;
        }
        if (await ReadAttachmentAsync(row) is not { } content) return;
        try
        {
            CleanAttachmentTemp();
            var dir = Directory.CreateDirectory(Path.Combine(AttachmentTempRoot, Guid.NewGuid().ToString("N"))).FullName;
            var file = Path.Combine(dir, ITDesk.Protocols.Ssh.RemotePath.SafeLocalName(row.Name));
            await File.WriteAllBytesAsync(file, content);
            Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
            StatusText = $"„{row.Name}“ geöffnet. Die entschlüsselte Kopie wird beim Beenden gelöscht.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            StatusText = $"Öffnen fehlgeschlagen: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task DeleteAttachment(AttachmentRow? row)
    {
        if (row is null || _source is not { } source) return;
        var confirm = new ConfirmDialogViewModel("Anhang löschen?", $"„{row.Name}“ wird aus der Sitzung gelöscht.", "Löschen", danger: true);
        if (!await ShowDialogAsync(confirm)) return;
        try
        {
            await source.DeleteAttachmentAsync(row.Attachment.Id);
            StatusText = $"Anhang „{row.Name}“ gelöscht.";
        }
        catch (Exception ex) when (ex is DataSourceException or ConflictException) { StatusText = $"Löschen fehlgeschlagen: {ex.Message}"; }
        await LoadAttachmentsAsync();
    }

    private async Task<byte[]?> ReadAttachmentAsync(AttachmentRow row)
    {
        if (_source is not { } source) return null;
        try
        {
            if (await source.GetAttachmentContentAsync(row.Attachment.Id) is { } content) return content;
            StatusText = $"„{row.Name}“ gibt es nicht mehr.";
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { StatusText = $"Anhang kann nicht gelesen werden: {ex.Message}"; }
        await LoadAttachmentsAsync();
        return null;
    }

    private static string AttachmentTempRoot => Path.Combine(Path.GetTempPath(), "IT-Desk", "Anhaenge");

    /// <summary>Entschlüsselte Kopien früherer Öffnungen entfernen (noch geöffnete Dateien bleiben bis zum nächsten Mal).</summary>
    public static void CleanAttachmentTemp()
    {
        if (!Directory.Exists(AttachmentTempRoot)) return;
        foreach (var dir in Directory.EnumerateDirectories(AttachmentTempRoot))
            try { Directory.Delete(dir, recursive: true); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* noch geöffnet */ }
    }
}
