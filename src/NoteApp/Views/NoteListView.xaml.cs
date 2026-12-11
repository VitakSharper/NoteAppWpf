using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace NoteApp.Views;

public partial class NoteListView : UserControl
{
    public NoteListView()
    {
        InitializeComponent();
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is ViewModels.NoteListViewModel vm)
            vm.LoadNotesCommand.Execute(null);
    }

    // A reload (after every save) replaces the rows and starts the list from the top again; the
    // view model then selects the open note again, and this brings it back on screen. Once the
    // new rows exist, hence deferred.
    private void OnNoteSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (NotesList.SelectedItem is not { } selected)
            return;

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (ReferenceEquals(NotesList.SelectedItem, selected))
                NotesList.ScrollIntoView(selected);
        }));
    }

    // Markdown and text files dropped on the list become notes (MainViewModel.ImportFilesAsync).
    private void OnFilesDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetData(DataFormats.FileDrop) is string[] paths && paths.Any(Services.Import.MarkdownImport.CanImport)
            ? DragDropEffects.Copy
            : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnFilesDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths || Window.GetWindow(this)?.DataContext is not ViewModels.MainViewModel shell)
            return;

        e.Handled = true;
        await shell.ImportFilesAsync(paths);
    }

    // Ctrl+F from anywhere outside a text block (MainWindow.OnFocusSearch). The
    // existing text is selected so the next keystroke replaces it.
    public void FocusSearchBox()
    {
        SearchBox.Focus();
        SearchBox.SelectAll();
    }
}
