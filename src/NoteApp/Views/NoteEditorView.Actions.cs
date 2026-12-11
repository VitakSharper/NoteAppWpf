using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using Microsoft.Win32;
using NoteApp.Domain.Models;
using NoteApp.Services;
using NoteApp.Services.Export;
using NoteApp.ViewModels;

namespace NoteApp.Views;

// Reminders, the ⋮ menu and the exports.
public partial class NoteEditorView
{
    // --- Reminders ---

    private async void OnNoteReminder(object sender, RoutedEventArgs e)
    {
        if (DataContext is not NoteEditorViewModel vm)
            return;

        if (!vm.CanRemind)
        {
            Notify("Save the note first: a reminder belongs to a stored note.");
            return;
        }

        var window = new ReminderWindow($"Remind me of “{vm.Title.Trim()}”", vm.RemindAt) { Owner = Window.GetWindow(this) };
        if (window.ShowDialog() != true)
            return;

        await vm.SetReminderAsync(window.Removed ? null : window.Chosen);
    }

    // An item's reminder is part of the checklist: it is saved with the note.
    private void OnItemReminder(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ChecklistItemViewModel item })
            return;

        var what = string.IsNullOrWhiteSpace(item.Text) ? "Remind me of this item" : $"Remind me of “{item.Text.Trim()}”";
        var window = new ReminderWindow(what, item.Due) { Owner = Window.GetWindow(this) };
        if (window.ShowDialog() != true)
            return;

        item.Due = window.Removed ? null : window.Chosen;
        if (DataContext is NoteEditorViewModel { IsEncrypted: true })
            Notify("Reminders on checklist items of an encrypted note cannot be seen while it is locked: set one on the note itself instead.");
    }

    // --- The ⋮ menu ---

    private void OnMoreActions(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || DataContext is not NoteEditorViewModel vm)
            return;

        var shell = Window.GetWindow(this)?.DataContext as MainViewModel;
        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        menu.Items.Add(new MenuItem { Header = "Save as template", Command = vm.SaveAsTemplateCommand,
            ToolTip = "Start new notes from this one (the rail's template button)" });
        if (shell is not null)
            menu.Items.Add(new MenuItem { Header = "Duplicate", Command = shell.DuplicateOpenNoteCommand,
                ToolTip = "A copy of this note, opened right away (unsaved changes are saved first)" });

        var history = new MenuItem { Header = "Version history…", IsEnabled = vm.HasHistory,
            ToolTip = "The states earlier saves replaced; bring one back" };
        history.Click += (_, _) => new VersionHistoryWindow(vm) { Owner = Window.GetWindow(this) }.ShowDialog();
        menu.Items.Add(history);
        if (vm.CanChangePassword)
            menu.Items.Add(new MenuItem { Header = "Change password…", Command = vm.ChangePasswordCommand,
                ToolTip = "Encrypt the note with a new password (it is saved right away)" });
        menu.IsOpen = true;
    }

    // --- Export ---

    private void OnExportToPdf(object sender, RoutedEventArgs e) =>
        Export("PDF", "pdf", "PDF Files (*.pdf)|*.pdf", PdfExportService.Export);

    private void OnExportToWord(object sender, RoutedEventArgs e) =>
        Export("Word", "docx", "Word documents (*.docx)|*.docx", WordExportService.Export);

    private void OnExportToMarkdown(object sender, RoutedEventArgs e) =>
        Export("Markdown", "md", "Markdown (*.md)|*.md", MarkdownExportService.Export);

    // Every exporter takes the same blocks, in note order, and differs only in how it
    // renders them (Markdown writes its images to a folder next to the file).
    private void Export(string format, string extension, string filter,
        Action<string, IReadOnlyList<ExportBlock>, string> export)
    {
        if (DataContext is not NoteEditorViewModel vm) return;

        SyncAllRichTextBoxes();

        var blocks = vm.Blocks.Select<BlockViewModel, ExportBlock>(b => b.BlockType switch
        {
            BlockType.Text => new TextExportBlock(b.RichTextContent),
            BlockType.Link => new LinkExportBlock(b.LinkUrlText, b.LinkDescription),
            BlockType.Checklist => new ChecklistExportBlock(
                b.ChecklistItems
                    .Where(i => !string.IsNullOrWhiteSpace(i.Text))
                    .Select(i => new DocChecklistItem(i.Text.Trim(), i.State, i.Note))
                    .ToList()),
            // Never the password: it does not even reach the exporter.
            BlockType.Secret => new SecretExportBlock(b.SecretLabel.Trim(), b.SecretUserName.Trim(), b.SecretUrl.Trim()),
            BlockType.Code => new CodeExportBlock(b.CodeText),
            _ => new FileExportBlock(b.FileName, b.FileSize)
        }).ToList();

        if (blocks.Count == 0)
        {
            MessageBox.Show("Nothing to export.", $"Export to {format}",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dialog = new SaveFileDialog
        {
            Filter = filter,
            FileName = ExportFileName(vm.Title, extension),
            Title = $"Export to {format}"
        };

        if (dialog.ShowDialog() != true) return;

        try
        {
            export(ExportTitle(vm.Title), blocks, dialog.FileName);

            MessageBox.Show($"{format} exported successfully!", $"Export to {format}",
                MessageBoxButton.OK, MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"Failed to export {format}: {ex.Message}", $"Export to {format}",
                MessageBoxButton.OK, MessageBoxImage.Error);
        }
    }

    private static string ExportTitle(string title) =>
        string.IsNullOrWhiteSpace(title) ? "Untitled Note" : title;

    private static string ExportFileName(string title, string extension)
    {
        var safe = string.Join("_", title.Split(Path.GetInvalidFileNameChars(), StringSplitOptions.RemoveEmptyEntries));
        return string.IsNullOrWhiteSpace(safe) ? $"note.{extension}" : $"{safe}.{extension}";
    }
}
