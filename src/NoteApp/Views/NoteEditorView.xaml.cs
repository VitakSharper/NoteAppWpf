using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Threading;
using NoteApp.Domain.Models;
using NoteApp.Services;
using NoteApp.ViewModels;

namespace NoteApp.Views;

public partial class NoteEditorView : UserControl
{
    private readonly Dictionary<Guid, RichTextBox> _richTextBoxes = [];
    private readonly Dictionary<Guid, Border> _searchBars = [];
    private readonly Dictionary<Guid, TextBox> _searchTextBoxes = [];
    private readonly Dictionary<Guid, TextBlock> _searchStatusBlocks = [];
    private readonly Dictionary<Guid, List<TextRange>> _searchMatches = [];
    private readonly Dictionary<Guid, int> _searchCurrentIndex = [];
    // The highlighter marks under the matches: the find bar paints with the same Background
    // property, so clearing its colours would wipe them — they are put back instead.
    private readonly Dictionary<Guid, List<(TextRange Range, Brush Mark)>> _marksUnderMatches = [];
    private DispatcherTimer? _searchDebounceTimer;
    private Guid _pendingSearchBlockId;
    private string _pendingSearchText = string.Empty;
    private bool _suppressTagToggle;
    private NoteEditorViewModel? _subscribedViewModel;

    public NoteEditorView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += OnUnloaded;
        DataObject.AddCopyingHandler(this, OnCopying);
    }

    // Ctrl+C / Ctrl+X anywhere in an encrypted note, or in a field of a secret block: the
    // copy is kept out of the clipboard history and wiped after a while (SensitiveClipboard),
    // the way the copy buttons of a secret do it. After the copy has landed, hence deferred.
    private void OnCopying(object sender, DataObjectCopyingEventArgs e)
    {
        var fromSecret = e.OriginalSource is FrameworkElement { Tag: BlockViewModel { BlockType: BlockType.Secret } };
        if (e.IsDragDrop || DataContext is not NoteEditorViewModel vm || !(vm.IsEncrypted || fromSecret))
            return;

        SensitiveClipboard.MarkPrivate(e.DataObject);
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(SensitiveClipboard.ClearLater));
    }

    // The editor pane reuses this view instance across notes, so the view model
    // subscriptions have to follow the DataContext rather than be wired once.
    private void OnLoaded(object sender, RoutedEventArgs e) =>
        Subscribe(DataContext as NoteEditorViewModel);

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        ResetBlockRegistrations();
        Subscribe(e.NewValue as NoteEditorViewModel);
    }

    private void OnUnloaded(object sender, RoutedEventArgs e) => Subscribe(null);

    private void Subscribe(NoteEditorViewModel? vm)
    {
        if (ReferenceEquals(_subscribedViewModel, vm))
            return;

        if (_subscribedViewModel is not null)
        {
            _subscribedViewModel.SyncAllBlocksRequested -= SyncAllRichTextBoxes;
            _subscribedViewModel.SnapshotRequested -= SnapshotAllRichTextBoxes;
            _subscribedViewModel.PasswordRequested -= OnPasswordRequested;
            _subscribedViewModel.NewPasswordRequested -= OnNewPasswordRequested;
        }

        _subscribedViewModel = vm;

        if (vm is not null)
        {
            vm.SyncAllBlocksRequested += SyncAllRichTextBoxes;
            vm.SnapshotRequested += SnapshotAllRichTextBoxes;
            vm.PasswordRequested += OnPasswordRequested;
            vm.NewPasswordRequested += OnNewPasswordRequested;
        }
    }

    // Element registrations are keyed by block id, and another note means
    // another set of blocks: stale entries must not survive the swap.
    private void ResetBlockRegistrations()
    {
        _searchTermShown = false;

        foreach (var rtb in _richTextBoxes.Values)
            CommandManager.RemovePreviewExecutedHandler(rtb, OnPreviewPasteExecuted);

        _richTextBoxes.Clear();
        _searchBars.Clear();
        _searchTextBoxes.Clear();
        _searchStatusBlocks.Clear();
        _searchMatches.Clear();
        _searchCurrentIndex.Clear();
        _marksUnderMatches.Clear();
        _searchDebounceTimer?.Stop();
    }

    private string? OnPasswordRequested()
    {
        var dialog = new PasswordDialog(isSetMode: true)
        {
            Owner = Window.GetWindow(this)
        };
        return dialog.ShowDialog() == true ? dialog.Password : null;
    }

    private string? OnNewPasswordRequested()
    {
        var dialog = new PasswordDialog(isSetMode: true, "Change Password",
            "Choose the new password. The note is saved with it right away; earlier versions keep the password they were saved with.")
        {
            Owner = Window.GetWindow(this)
        };
        return dialog.ShowDialog() == true ? dialog.Password : null;
    }

    // --- Serialization: XamlPackage (supports images) with XAML fallback ---

    private static string SerializeDocument(FlowDocument doc)
    {
        var range = new TextRange(doc.ContentStart, doc.ContentEnd);
        using var ms = new MemoryStream();
        range.Save(ms, DataFormats.XamlPackage);
        return Convert.ToBase64String(ms.ToArray());
    }

    private static void DeserializeIntoRichTextBox(RichTextBox rtb, string content)
    {
        // Try XamlPackage (Base64) first — new format with image support
        try
        {
            var bytes = Convert.FromBase64String(content);
            using var ms = new MemoryStream(bytes);
            var range = new TextRange(rtb.Document.ContentStart, rtb.Document.ContentEnd);
            range.Load(ms, DataFormats.XamlPackage);
            ClearForeground(rtb.Document);
            return;
        }
        catch { /* Not Base64/XamlPackage — try legacy XAML */ }

        // Fall back to plain XAML (existing notes saved before image support)
        try
        {
            if (XamlReader.Parse(content) is FlowDocument doc)
            {
                ClearForeground(doc);
                rtb.Document = doc;
                return;
            }
        }
        catch { /* Not valid XAML either */ }

        // Last resort: treat as plain text
        rtb.Document.Blocks.Clear();
        rtb.Document.Blocks.Add(new Paragraph(new Run(content)));
    }

    // TextRange.Save bakes the inherited Foreground into the payload — the dark-theme
    // body colour for a note written in dark mode — so it came back white-on-white in
    // the light theme. The editor has no text-colour feature, so every stored Foreground
    // is theme leakage: drop them all and let the document inherit the current theme.
    private static void ClearForeground(FlowDocument doc)
    {
        doc.ClearValue(FlowDocument.ForegroundProperty);
        foreach (var block in doc.Blocks)
            ClearForeground(block);
    }

    private static void ClearForeground(TextElement element)
    {
        element.ClearValue(TextElement.ForegroundProperty);

        IEnumerable<TextElement> children = element switch
        {
            Paragraph paragraph => paragraph.Inlines,
            Span span => span.Inlines,
            Section section => section.Blocks,
            ListItem item => item.Blocks,
            List list => list.ListItems,
            _ => []
        };

        foreach (var child in children)
            ClearForeground(child);
    }

    private void SyncAllRichTextBoxes() => SyncAll(linkify: true);

    // For drafts: taken on a timer, possibly mid-word, so no address is linked by it.
    private void SnapshotAllRichTextBoxes() => SyncAll(linkify: false);

    private void SyncAll(bool linkify)
    {
        if (DataContext is not NoteEditorViewModel vm)
            return;

        foreach (var (blockId, rtb) in _richTextBoxes)
        {
            var block = vm.Blocks.FirstOrDefault(b => b.Id == blockId);
            if (block is not null)
                SyncBlock(block, rtb, linkify);
        }
    }

    // Pushes the document into the block: the rich payload for storage and the
    // plain text the list/search rely on. Search highlights are ordinary document
    // properties and would be saved with it, so they are stripped and restored.
    private void SyncBlock(BlockViewModel block, RichTextBox rtb, bool linkify = true) => WithoutDirtyTracking(() =>
    {
        var hadHighlights = ClearHighlights(block.Id);

        // An address typed last, with no space after it yet, is linked before it is stored.
        if (linkify)
            RichTextLinks.Linkify(rtb.Document, rtb.Selection);

        block.RichTextContent = SerializeDocument(rtb.Document);
        block.PlainTextContent = new TextRange(rtb.Document.ContentStart, rtb.Document.ContentEnd).Text;
        block.NoteLinks = RichTextLinks.NoteLinksIn(rtb.Document);

        if (hadHighlights)
            ReapplyHighlights(block.Id);
    });

    // --- Modified state ---

    // Every write to the document raises TextChanged, the user's and ours alike:
    // loading a block, and the search highlights, which are plain document properties.
    // Bracketing our own writes keeps a note from looking edited when it is not.
    private int _suppressDirty;

    private void WithoutDirtyTracking(Action action)
    {
        _suppressDirty++;
        try { action(); }
        finally { _suppressDirty--; }
    }

    private void OnRichTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressDirty != 0 || DataContext is not NoteEditorViewModel vm)
            return;

        vm.MarkDirty();
        if (sender is RichTextBox { Tag: BlockViewModel counted } typedIn)
            ScheduleWordCount(typedIn, counted);

        // Not on undo or redo: undoing an automatic link (or heading) must not bring it straight back.
        if (sender is not RichTextBox rtb || e.UndoAction is UndoAction.Undo or UndoAction.Redo)
            return;

        if (EndsAWord(rtb, e.Changes))
        {
            ScheduleLinkify(rtb);
            ScheduleLineShortcut(rtb);
        }

        if (e.Changes.Any(c => c.AddedLength > 0) && TextBefore(rtb.CaretPosition, 2) == "[[")
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() => OpenNotePicker(rtb)));
    }

    // The status line's word count follows the typing, a little behind it.
    private readonly HashSet<RichTextBox> _wordCountPending = [];

    private void ScheduleWordCount(RichTextBox rtb, BlockViewModel block)
    {
        if (!_wordCountPending.Add(rtb))
            return;

        _ = Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, new Action(() =>
        {
            _wordCountPending.Remove(rtb);
            if (DataContext is NoteEditorViewModel vm)
                vm.UpdateLiveText(block.Id, new TextRange(rtb.Document.ContentStart, rtb.Document.ContentEnd).Text);
        }));
    }

    // The characters just before the position, across runs (not across paragraphs).
    private static string TextBefore(TextPointer position, int count)
    {
        var start = position;
        for (var i = 0; i < count && start.GetNextInsertionPosition(LogicalDirection.Backward) is { } previous; i++)
            start = previous;
        return new TextRange(start, position).Text;
    }

    private void OnRichTextBoxLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is RichTextBox rtb && rtb.Tag is BlockViewModel block)
        {
            _richTextBoxes[block.Id] = rtb;
            // Remove first: Loaded can fire again for the same box on re-attach.
            CommandManager.RemovePreviewExecutedHandler(rtb, OnPreviewPasteExecuted);
            CommandManager.AddPreviewExecutedHandler(rtb, OnPreviewPasteExecuted);

            // Linked on load too: notes written before links existed have their addresses as plain text.
            if (!string.IsNullOrEmpty(block.RichTextContent))
                WithoutDirtyTracking(() =>
                {
                    DeserializeIntoRichTextBox(rtb, block.RichTextContent);
                    RichTextLinks.Linkify(rtb.Document);
                });

            ShowSearchTermIfFound(block.Id, rtb);
        }
    }

    private void OnRichTextBoxUnloaded(object sender, RoutedEventArgs e)
    {
        if (sender is not RichTextBox rtb || rtb.Tag is not BlockViewModel block)
            return;

        // Only drop the registration while it still points at this very box:
        // reordering blocks can raise Loaded for the new container first.
        if (!_richTextBoxes.TryGetValue(block.Id, out var registered) || !ReferenceEquals(registered, rtb))
            return;

        CommandManager.RemovePreviewExecutedHandler(rtb, OnPreviewPasteExecuted);
        _richTextBoxes.Remove(block.Id);
        _searchBars.Remove(block.Id);
        _searchTextBoxes.Remove(block.Id);
        _searchStatusBlocks.Remove(block.Id);
        _searchMatches.Remove(block.Id);
        _searchCurrentIndex.Remove(block.Id);
        _marksUnderMatches.Remove(block.Id);
    }

    // Ctrl+wheel zooms the blocks, anywhere in the editor. Tunnelling from the root, so it
    // runs before the RichTextBox forwards the wheel to the pane's scroll.
    private void OnEditorPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.Control || Window.GetWindow(this)?.DataContext is not MainViewModel shell)
            return;

        e.Handled = true;
        shell.ZoomEditorCommand.Execute(Math.Sign(e.Delta));
    }

    // Pixels scrolled per wheel notch — WPF's default of three 16px lines.
    private const double WheelPixelsPerNotch = 48;

    // The box no longer scrolls on its own, but its inner ScrollViewer would still
    // swallow the wheel: scroll the pane's ScrollViewer with the delta instead.
    private void OnRichTextBoxPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled)
            return;

        e.Handled = true;
        var notches = e.Delta / (double)Mouse.MouseWheelDeltaForOneLine;
        BlocksScrollViewer.ScrollToVerticalOffset(BlocksScrollViewer.VerticalOffset - notches * WheelPixelsPerNotch);
    }

    private void OnRichTextLostFocus(object sender, RoutedEventArgs e)
    {
        if (sender is RichTextBox rtb && rtb.Tag is BlockViewModel block)
            SyncBlock(block, rtb);
    }

    private void OnTagToggleLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is System.Windows.Controls.Primitives.ToggleButton toggle
            && toggle.Tag is Domain.Models.Tag tag
            && DataContext is NoteEditorViewModel vm)
        {
            _suppressTagToggle = true;
            toggle.IsChecked = vm.IsTagSelected(tag);
            _suppressTagToggle = false;
        }
    }

    private void OnTagChecked(object sender, RoutedEventArgs e)
    {
        if (_suppressTagToggle) return;
        if (sender is System.Windows.Controls.Primitives.ToggleButton toggle
            && toggle.Tag is Domain.Models.Tag tag
            && DataContext is NoteEditorViewModel vm)
        {
            vm.ToggleTagCommand.Execute(tag);
        }
    }

    private void OnTagUnchecked(object sender, RoutedEventArgs e)
    {
        if (_suppressTagToggle) return;
        if (sender is System.Windows.Controls.Primitives.ToggleButton toggle
            && toggle.Tag is Domain.Models.Tag tag
            && DataContext is NoteEditorViewModel vm)
        {
            vm.ToggleTagCommand.Execute(tag);
        }
    }
}
