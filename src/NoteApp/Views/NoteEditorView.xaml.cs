using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using Microsoft.Win32;
using NoteApp.Domain.Functional;
using NoteApp.Domain.Models;
using NoteApp.Domain.ValueObjects;
using NoteApp.Services;
using NoteApp.Services.Export;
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

    // --- "[[": link to another note ---

    private RichTextBox? _notePickerBox;
    private IReadOnlyList<NoteRef> _linkableNotes = [];

    internal async void OpenNotePicker(RichTextBox rtb)
    {
        if (DataContext is not NoteEditorViewModel vm)
            return;

        _notePickerBox = rtb;
        _linkableNotes = await vm.LinkableNotesAsync();

        var caret = rtb.CaretPosition.GetCharacterRect(LogicalDirection.Forward);
        NotePicker.PlacementTarget = rtb;
        NotePicker.HorizontalOffset = caret.Left;
        NotePicker.VerticalOffset = caret.Bottom + 4;
        NotePickerFilter.Text = string.Empty;
        FilterNotePicker();
        NotePicker.IsOpen = true;
        NotePickerFilter.Focus();
    }

    private void OnNotePickerFilterChanged(object sender, TextChangedEventArgs e) => FilterNotePicker();

    private void FilterNotePicker()
    {
        var term = NotePickerFilter.Text.Trim();
        var matches = _linkableNotes
            .Where(n => term.Length == 0 || n.Title.Value.Contains(term, StringComparison.CurrentCultureIgnoreCase))
            .Take(50)
            .ToList();
        NotePickerList.ItemsSource = matches;
        NotePickerList.SelectedIndex = matches.Count > 0 ? 0 : -1;
        NotePickerEmpty.Visibility = matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    // Handled here, in the preview: Escape must not reach the window, which would close the editor.
    private void OnNotePickerKeyDown(object sender, KeyEventArgs e)
    {
        switch (e.Key)
        {
            case Key.Down or Key.Up when NotePickerList.Items.Count > 0:
                var next = NotePickerList.SelectedIndex + (e.Key == Key.Down ? 1 : -1);
                NotePickerList.SelectedIndex = Math.Clamp(next, 0, NotePickerList.Items.Count - 1);
                NotePickerList.ScrollIntoView(NotePickerList.SelectedItem);
                e.Handled = true;
                break;
            case Key.Enter or Key.Tab:
                PickNote(NotePickerList.SelectedItem as NoteRef);
                e.Handled = true;
                break;
            case Key.Escape:
                NotePicker.IsOpen = false;
                e.Handled = true;
                break;
        }
    }

    private void OnNotePickerClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && ItemsControl.ContainerFromElement(NotePickerList, source) is ListBoxItem { DataContext: NoteRef note })
            PickNote(note);
    }

    private void OnNotePickerClosed(object? sender, EventArgs e)
    {
        if (_notePickerBox is { } rtb)
            rtb.Focus();
    }

    // The typed "[[" gives way to the link, and typing goes on after it.
    internal void PickNote(NoteRef? note)
    {
        var rtb = _notePickerBox;
        NotePicker.IsOpen = false;
        if (rtb is null || note is null)
            return;

        rtb.BeginChange();
        try
        {
            var caret = rtb.CaretPosition;
            var start = caret;
            for (var i = 0; i < 2 && start.GetNextInsertionPosition(LogicalDirection.Backward) is { } previous; i++)
                start = previous;
            if (new TextRange(start, caret).Text == "[[")
                new TextRange(start, caret).Text = string.Empty;

            rtb.CaretPosition = RichTextLinks.InsertNoteLink(rtb.CaretPosition, note.Id, note.Title.Value);
        }
        finally
        {
            rtb.EndChange();
        }

        rtb.Focus();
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

    // --- The note-list search, carried into the note it opened ---

    // Blocks load top to bottom, so the first one to contain the term gets the find bar.
    private bool _searchTermShown;

    private void ShowSearchTermIfFound(Guid blockId, RichTextBox rtb)
    {
        if (_searchTermShown || DataContext is not NoteEditorViewModel { SearchTerm: { } term })
            return;

        var text = new TextRange(rtb.Document.ContentStart, rtb.Document.ContentEnd).Text;
        if (!text.Contains(term, StringComparison.OrdinalIgnoreCase))
            return;

        _searchTermShown = true;

        // After this pass: the find bar and its text box register on their own Loaded.
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => ShowSearch(blockId, term)));
    }

    // Opens the find bar on a term without taking the focus: the list keeps it, so the
    // arrow keys still move from note to note.
    private void ShowSearch(Guid blockId, string term)
    {
        if (!_searchBars.TryGetValue(blockId, out var bar) || !_searchTextBoxes.TryGetValue(blockId, out var box))
            return;

        bar.Visibility = Visibility.Visible;
        box.Text = term;
        _searchDebounceTimer?.Stop();
        PerformSearch(blockId, term);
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

    // --- Links ---

    private readonly HashSet<RichTextBox> _linkifyPending = [];

    // An address is complete once a space, a tab or a new line follows it: linking it on
    // every keystroke would wrap the first letters of an address still being typed.
    private static bool EndsAWord(RichTextBox rtb, ICollection<TextChange> changes) =>
        changes.Any(change => change.AddedLength > 0
            && rtb.Document.ContentStart.GetPositionAtOffset(change.Offset) is { } start
            && start.GetPositionAtOffset(change.AddedLength) is { } end
            && new TextRange(start, end).Text.Any(char.IsWhiteSpace));

    // Deferred until the edit is over (a paste is announced before it lands). The link is not
    // an edit of its own: the keystroke already marked the note, and a save can come in between.
    private void ScheduleLinkify(RichTextBox rtb)
    {
        if (!_linkifyPending.Add(rtb))
            return;

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _linkifyPending.Remove(rtb);
            WithoutDirtyTracking(() => RichTextLinks.Linkify(rtb.Document, rtb.Selection));
        }));
    }

    // Ctrl+Click opens the link under the pointer, in a text block, a checklist item or a
    // link block alike; a plain click still places the caret, so a link stays editable.
    // In a text block a plain click opens a link too — on the release, so a drag that
    // starts on a link still selects — and Alt+Click places the caret to edit its text.
    // In a TextBox (checklist item, link block) a click has to edit: Ctrl+Click only.
    private void OnLinkPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _linkPress = null;
        _notePress = null;
        if (sender is not IInputElement host)
            return;

        var point = e.GetPosition(host);

        // A link to another note: the same clicks as a web link, and the shell opens the note.
        if (sender is RichTextBox noteBox && NoteAt(noteBox, point) is Option<NoteId>.Some { Value: var noteId })
        {
            if (Keyboard.Modifiers == ModifierKeys.Control)
            {
                OpenNote(noteId);
                e.Handled = true;
            }
            else if (OpensOnPlainClick(Keyboard.Modifiers, e.ClickCount))
            {
                _notePress = new NotePress(noteBox, noteId, point);
            }
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && LinkAt(sender, point) is Option<LinkUrl>.Some { Value: var url })
        {
            OpenLink(url);
            e.Handled = true;
            return;
        }

        if (sender is RichTextBox box && OpensOnPlainClick(Keyboard.Modifiers, e.ClickCount)
            && LinkAt(box, point) is Option<LinkUrl>.Some { Value: var pressed })
            _linkPress = new LinkPress(box, pressed, point);
    }

    private sealed record LinkPress(RichTextBox Box, LinkUrl Url, Point At);
    private sealed record NotePress(RichTextBox Box, NoteId Note, Point At);

    private NotePress? _notePress;

    private static Option<NoteId> NoteAt(RichTextBox rtb, Point point) =>
        rtb.GetPositionFromPoint(point, snapToText: false) is { } position ? RichTextLinks.NoteAt(position) : Option<NoteId>.Empty();

    private void OpenNote(NoteId id)
    {
        if (DataContext is NoteEditorViewModel vm)
            vm.RequestOpenNote(id);
    }

    private LinkPress? _linkPress;

    internal static bool OpensOnPlainClick(ModifierKeys modifiers, int clickCount) =>
        modifiers == ModifierKeys.None && clickCount == 1;

    private void OnRichTextPreviewMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_notePress is { } notePress && ReferenceEquals(notePress.Box, sender))
        {
            _notePress = null;
            var releasedAt = e.GetPosition(notePress.Box);
            var moved = releasedAt - notePress.At;
            if (Math.Abs(moved.X) <= SystemParameters.MinimumHorizontalDragDistance
                && Math.Abs(moved.Y) <= SystemParameters.MinimumVerticalDragDistance
                && notePress.Box.Selection.IsEmpty
                && NoteAt(notePress.Box, releasedAt) is Option<NoteId>.Some { Value: var released } && released == notePress.Note)
                OpenNote(released);
            return;
        }

        if (_linkPress is not { } press || !ReferenceEquals(press.Box, sender))
            return;

        _linkPress = null;
        if (ReleasedOnSameLink(press, e.GetPosition(press.Box)) is Option<LinkUrl>.Some { Value: var url })
            OpenLink(url);
    }

    // Not a drag, nothing selected, and still over the link it started on.
    internal static Option<LinkUrl> ReleasedOnSameLink(RichTextBox box, LinkUrl pressed, Point pressedAt, Point releasedAt) =>
        ReleasedOnSameLink(new LinkPress(box, pressed, pressedAt), releasedAt);

    private static Option<LinkUrl> ReleasedOnSameLink(LinkPress press, Point releasedAt)
    {
        var moved = releasedAt - press.At;
        if (Math.Abs(moved.X) > SystemParameters.MinimumHorizontalDragDistance
            || Math.Abs(moved.Y) > SystemParameters.MinimumVerticalDragDistance
            || !press.Box.Selection.IsEmpty)
            return Option<LinkUrl>.Empty();

        return LinkAt(press.Box, releasedAt) is Option<LinkUrl>.Some { Value: var url } && url == press.Url
            ? new Option<LinkUrl>.Some(url)
            : Option<LinkUrl>.Empty();
    }

    private static Option<LinkUrl> LinkAt(object host, Point point) => host switch
    {
        RichTextBox rtb when rtb.GetPositionFromPoint(point, snapToText: false) is { } position =>
            RichTextLinks.LinkAt(position),
        TextBox box when box.GetCharacterIndexFromPoint(point, snapToText: false) is >= 0 and var index =>
            TextLinks.At(box.Text, index),
        _ => Option<LinkUrl>.Empty()
    };

    // --- The hand over a link while Ctrl is down: what a Ctrl+Click would open ---

    private FrameworkElement? _linkHost;

    private void OnLinkHostMouseMove(object sender, MouseEventArgs e)
    {
        if (sender is not FrameworkElement host)
            return;

        _linkHost = host;
        UpdateLinkCursor(host, e.GetPosition(host), Keyboard.Modifiers);
    }

    private void OnLinkHostMouseLeave(object sender, MouseEventArgs e)
    {
        if (sender is FrameworkElement host)
            UpdateLinkCursor(host, default, ModifierKeys.None, leaving: true);
        _linkHost = null;
    }

    // Pressing or releasing Ctrl or Alt with the mouse still: no move comes to say so.
    private void OnEditorPreviewKeyChanged(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (key is Key.LeftCtrl or Key.RightCtrl or Key.LeftAlt or Key.RightAlt && _linkHost is { } host)
            UpdateLinkCursor(host, Mouse.GetPosition(host), Keyboard.Modifiers);
    }

    // The hand shows over exactly what a click would open: in a text block a plain click or
    // a Ctrl+Click (not Alt, which edits), in a TextBox only a Ctrl+Click. ForceCursor: the
    // RichTextBox's own cursor logic would otherwise put its I-beam back.
    internal static void UpdateLinkCursor(FrameworkElement host, Point point, ModifierKeys modifiers, bool leaving = false)
    {
        var opens = host is RichTextBox
            ? modifiers is ModifierKeys.None or ModifierKeys.Control
            : modifiers == ModifierKeys.Control;
        var overLink = !leaving && opens && (LinkAt(host, point).IsSome || host is RichTextBox rtb && NoteAt(rtb, point).IsSome);
        if (overLink == (host.ForceCursor && host.Cursor == Cursors.Hand))
            return;

        if (overLink)
        {
            host.Cursor = Cursors.Hand;
            host.ForceCursor = true;
        }
        else
        {
            host.ClearValue(CursorProperty);
            host.ClearValue(ForceCursorProperty);
        }

        Mouse.UpdateCursor();
    }

    private void OnOpenChecklistLink(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ChecklistItemViewModel item } && TextLinks.First(item.Text) is Option<LinkUrl>.Some { Value: var url })
            OpenLink(url);
    }

    private void OnOpenLinkBlock(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BlockViewModel block } && LinkUrl.From(block.LinkUrlText).TryGet(out var url, out _))
            OpenLink(url);
    }

    private void OnOpenSecretUrl(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BlockViewModel block } && LinkUrl.From(block.SecretUrl).TryGet(out var url, out _))
            OpenLink(url);
    }

    private void OnCopySecretUserName(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BlockViewModel block })
            CopySecret(block.SecretUserName, "User name");
    }

    private void OnCopySecretPassword(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: BlockViewModel block })
            CopySecret(block.SecretPassword, "Password");
    }

    // An encrypted note's code is as private as the rest of it.
    private void OnCopyCode(object sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: BlockViewModel block } || block.CodeText.Length == 0 || DataContext is not NoteEditorViewModel vm)
            return;

        if (vm.IsEncrypted)
        {
            CopySecret(block.CodeText, "Code");
            return;
        }

        try
        {
            Clipboard.SetText(block.CodeText);
            Notify("Code copied.");
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            Notify("The clipboard is busy (another program has it open). Try again.");
        }
    }

    private void CopySecret(string value, string what)
    {
        if (value.Length == 0)
            return;

        var seconds = SensitiveClipboard.ClearAfter.TotalSeconds;
        Notify(SensitiveClipboard.Copy(value)
            ? $"{what} copied — wiped from the clipboard in {seconds:0} s."
            : "The clipboard is busy (another program has it open). Try again.");
    }

    // The shell's snackbar, when there is one (not in the view's tests).
    private void Notify(string message) =>
        (Window.GetWindow(this)?.DataContext as MainViewModel)?.MessageQueue.Enqueue(message);

    private void OpenLink(LinkUrl url) =>
        LinkLauncher.Open(url).Match(
            success: _ => { },
            failure: error => MessageBox.Show(error.Message, "Open link", MessageBoxButton.OK, MessageBoxImage.Warning));

    // --- Image paste & insert ---

    private void OnPreviewPasteExecuted(object sender, ExecutedRoutedEventArgs e)
    {
        if (e.Command != ApplicationCommands.Paste || sender is not RichTextBox rtb)
            return;

        ScheduleLinkify(rtb);

        if (ClipboardData() is { } data && PasteImages(rtb, ClipboardImages.From(data)))
            e.Handled = true;
    }

    // Another program holding the clipboard open: no images, the RichTextBox's own paste goes on.
    private static IDataObject? ClipboardData()
    {
        try
        {
            return Clipboard.GetDataObject();
        }
        catch (System.Runtime.InteropServices.ExternalException)
        {
            return null;
        }
    }

    // In order at the caret, over the selection, as one undo step. false when there are none.
    internal static bool PasteImages(RichTextBox rtb, IReadOnlyList<BitmapSource> images)
    {
        if (images.Count == 0)
            return false;

        rtb.BeginChange();
        try
        {
            if (!rtb.Selection.IsEmpty)
                rtb.Selection.Text = string.Empty;

            foreach (var image in images)
                InsertImageAtCaret(rtb, image);
        }
        finally
        {
            rtb.EndChange();
        }

        return true;
    }

    private void OnInsertImage(object sender, RoutedEventArgs e)
    {
        var rtb = FindRichTextBox(sender);
        if (rtb is null) return;

        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Filter = "Image files|*.png;*.jpg;*.jpeg;*.bmp;*.gif;*.webp|All files|*.*",
            Title = "Select an image"
        };

        if (dialog.ShowDialog() != true) return;

        var bitmapImage = new BitmapImage();
        bitmapImage.BeginInit();
        bitmapImage.CacheOption = BitmapCacheOption.OnLoad;
        bitmapImage.UriSource = new Uri(dialog.FileName);
        bitmapImage.EndInit();
        bitmapImage.Freeze();

        InsertImageAtCaret(rtb, bitmapImage);
    }

    private static void InsertImageAtCaret(RichTextBox rtb, BitmapSource source)
    {
        var pngImage = EncodeToPngBitmapImage(source);
        var image = new Image
        {
            Source = pngImage,
            MaxWidth = 600,
            Stretch = Stretch.Uniform
        };

        var insertionPoint = rtb.CaretPosition.GetInsertionPosition(LogicalDirection.Forward);
        var container = new InlineUIContainer(image, insertionPoint);
        rtb.CaretPosition = container.ElementEnd;
    }

    private static BitmapImage EncodeToPngBitmapImage(BitmapSource source)
    {
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(source));
        using var ms = new MemoryStream();
        encoder.Save(ms);
        ms.Position = 0;

        var bmp = new BitmapImage();
        bmp.BeginInit();
        bmp.CacheOption = BitmapCacheOption.OnLoad;
        bmp.StreamSource = ms;
        bmp.EndInit();
        bmp.Freeze();
        return bmp;
    }

    private RichTextBox? FindRichTextBox(object sender)
    {
        if (sender is Button btn && btn.Tag is BlockViewModel block && _richTextBoxes.TryGetValue(block.Id, out var rtb))
            return rtb;
        return null;
    }

    private void OnBold(object sender, RoutedEventArgs e)
    {
        var rtb = FindRichTextBox(sender);
        if (rtb is null) return;
        var selection = rtb.Selection;
        var current = selection.GetPropertyValue(TextElement.FontWeightProperty);
        selection.ApplyPropertyValue(TextElement.FontWeightProperty,
            current is FontWeight w && w == FontWeights.Bold ? FontWeights.Normal : FontWeights.Bold);
    }

    private void OnItalic(object sender, RoutedEventArgs e)
    {
        var rtb = FindRichTextBox(sender);
        if (rtb is null) return;
        var selection = rtb.Selection;
        var current = selection.GetPropertyValue(TextElement.FontStyleProperty);
        selection.ApplyPropertyValue(TextElement.FontStyleProperty,
            current is FontStyle s && s == FontStyles.Italic ? FontStyles.Normal : FontStyles.Italic);
    }

    private void OnUnderline(object sender, RoutedEventArgs e)
    {
        var rtb = FindRichTextBox(sender);
        if (rtb is null) return;
        var selection = rtb.Selection;
        var current = selection.GetPropertyValue(Inline.TextDecorationsProperty);
        selection.ApplyPropertyValue(Inline.TextDecorationsProperty,
            current == TextDecorations.Underline ? null : TextDecorations.Underline);
    }

    private void OnStrikethrough(object sender, RoutedEventArgs e)
    {
        if (FindRichTextBox(sender) is { } rtb)
            ToggleStrikethrough(rtb);
    }

    private void OnHighlight(object sender, RoutedEventArgs e)
    {
        if (FindRichTextBox(sender) is { } rtb)
            WithSearchPaused(rtb, () => ToggleHighlight(rtb));
    }

    // The find bar paints with the highlighter's property: its colours come off first, and go
    // back on over the new marks, which it then remembers as the ones to restore.
    private void WithSearchPaused(RichTextBox rtb, Action change)
    {
        if (rtb.Tag is not BlockViewModel block || !ClearHighlights(block.Id))
        {
            change();
            return;
        }

        change();
        if (_searchMatches.TryGetValue(block.Id, out var matches))
            _marksUnderMatches[block.Id] = matches.SelectMany(MarksUnder).ToList();
        ReapplyHighlights(block.Id);
    }

    private void OnInlineCode(object sender, RoutedEventArgs e)
    {
        if (FindRichTextBox(sender) is { } rtb)
            ToggleInlineCode(rtb);
    }

    internal static void ToggleStrikethrough(RichTextBox rtb) =>
        RichTextFormat.ToggleDecoration(rtb.Selection, TextDecorationLocation.Strikethrough);

    // On when the selection starts in unmarked text, off when it starts in marked text: a
    // highlighter mark can sit on a span as well as on its runs, so the runs' own value
    // alone would not tell.
    internal static void ToggleHighlight(RichTextBox rtb)
    {
        var selection = rtb.Selection;
        var marked = selection.Start.GetInsertionPosition(LogicalDirection.Forward).Parent is TextElement element
            && RichTextFormat.IsHighlighted(element);
        if (!marked)
        {
            selection.ApplyPropertyValue(TextElement.BackgroundProperty, RichTextFormat.Highlighter);
            return;
        }

        rtb.BeginChange();
        try
        {
            selection.ApplyPropertyValue(TextElement.BackgroundProperty, null);
            foreach (var span in SpansWithin(rtb.Document, selection))
                span.ClearValue(TextElement.BackgroundProperty);
        }
        finally
        {
            rtb.EndChange();
        }
    }

    // Spans whose text lies within the selection, whatever part of the tree they are in.
    private static IEnumerable<Span> SpansWithin(FlowDocument document, TextRange range) =>
        RichTextFormat.InlinesOf(document)
            .OfType<Span>()
            .Where(s => s.ContentStart.CompareTo(range.Start) >= 0 && s.ContentEnd.CompareTo(range.End) <= 0)
            .ToList();

    internal static void ToggleInlineCode(RichTextBox rtb)
    {
        var selection = rtb.Selection;
        var isCode = selection.GetPropertyValue(TextElement.FontFamilyProperty) is FontFamily family
            && family.Source.Equals(RichTextFormat.CodeFont.Source, StringComparison.OrdinalIgnoreCase);
        selection.ApplyPropertyValue(TextElement.FontFamilyProperty, isCode ? rtb.Document.FontFamily : RichTextFormat.CodeFont);
    }

    private void OnHeadingMenu(object sender, RoutedEventArgs e)
    {
        if (sender is not Button button || FindRichTextBox(sender) is not { } rtb)
            return;

        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        foreach (var (label, level) in new[] { ("Heading 1", 1), ("Heading 2", 2), ("Heading 3", 3), ("Normal text", 0) })
        {
            var item = new MenuItem { Header = label, InputGestureText = level == 0 ? "" : new string('#', level) + " + space" };
            item.Click += (_, _) =>
            {
                ApplyHeading(rtb, level);
                rtb.Focus();
            };
            menu.Items.Add(item);
        }

        menu.IsOpen = true;
    }

    // Every top-level paragraph the selection touches; list items keep their own look.
    internal static void ApplyHeading(RichTextBox rtb, int level)
    {
        var start = rtb.Selection.Start.Paragraph;
        var end = rtb.Selection.End.Paragraph;
        if (start is null || end is null)
            return;

        rtb.BeginChange();
        try
        {
            var inRange = false;
            foreach (var paragraph in rtb.Document.Blocks.OfType<Paragraph>().ToList())
            {
                inRange |= ReferenceEquals(paragraph, start);
                if (inRange)
                    RichTextFormat.SetHeading(paragraph, level);
                if (ReferenceEquals(paragraph, end))
                    break;
            }
        }
        finally
        {
            rtb.EndChange();
        }
    }

    private void OnRichTextPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not RichTextBox rtb)
            return;

        if (Keyboard.Modifiers == (ModifierKeys.Control | ModifierKeys.Shift))
        {
            Action<RichTextBox>? toggle = e.Key switch
            {
                Key.X => ToggleStrikethrough,
                Key.H => box => WithSearchPaused(box, () => ToggleHighlight(box)),
                Key.C => ToggleInlineCode,
                _ => null
            };
            if (toggle is not null)
            {
                toggle(rtb);
                e.Handled = true;
            }
            return;
        }

        // Enter at the end of a heading: the new line is body text, as in any word processor
        // (WPF would copy the heading's size and weight onto it).
        if (e.Key == Key.Enter && Keyboard.Modifiers == ModifierKeys.None
            && rtb.CaretPosition.Paragraph is { } heading && RichTextFormat.HeadingLevel(heading) > 0
            && string.IsNullOrWhiteSpace(new TextRange(rtb.CaretPosition, heading.ContentEnd).Text))
        {
            _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
            {
                if (rtb.CaretPosition.Paragraph is { } line && !ReferenceEquals(line, heading)
                    && new TextRange(line.ContentStart, line.ContentEnd).Text.Length == 0)
                    RichTextFormat.SetHeading(line, 0);
            }));
        }
    }

    // --- Markdown line starters (LineShortcuts): "# " … "### ", "- ", "1. ", "[] " ---

    private readonly HashSet<RichTextBox> _lineShortcutPending = [];

    // Same deferral as the linkify: the space has to have landed.
    private void ScheduleLineShortcut(RichTextBox rtb)
    {
        if (!_lineShortcutPending.Add(rtb))
            return;

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Background, new Action(() =>
        {
            _lineShortcutPending.Remove(rtb);
            ApplyLineShortcut(rtb);
        }));
    }

    // Only a top-level paragraph whose text up to the caret is exactly a starter: a starter
    // typed inside a list, or after other text, stays text.
    internal void ApplyLineShortcut(RichTextBox rtb)
    {
        var caret = rtb.CaretPosition;
        if (!rtb.Selection.IsEmpty || caret.Paragraph is not { Parent: FlowDocument } paragraph)
            return;

        var shortcut = LineShortcuts.For(new TextRange(paragraph.ContentStart, caret).Text);
        if (shortcut == LineShortcut.None)
            return;

        if (shortcut == LineShortcut.Checklist)
        {
            if (rtb.Tag is BlockViewModel block)
                SplitIntoChecklist(rtb, block, paragraph, caret);
            return;
        }

        // One undo step: Ctrl+Z gives the typed "# " back.
        rtb.BeginChange();
        try
        {
            new TextRange(paragraph.ContentStart, caret).Text = string.Empty;
            switch (shortcut)
            {
                case LineShortcut.Bullets:
                    EditingCommands.ToggleBullets.Execute(null, rtb);
                    break;
                case LineShortcut.Numbering:
                    EditingCommands.ToggleNumbering.Execute(null, rtb);
                    break;
                default:
                    RichTextFormat.SetHeading(paragraph, LineShortcuts.HeadingLevel(shortcut));
                    break;
            }
        }
        finally
        {
            rtb.EndChange();
        }
    }

    // "[] " starts a checklist: the rest of the line becomes its first item, right below this
    // block, and the lines after it move into a text block of their own below the checklist.
    private void SplitIntoChecklist(RichTextBox rtb, BlockViewModel block, Paragraph paragraph, TextPointer caret)
    {
        if (DataContext is not NoteEditorViewModel vm)
            return;

        var document = rtb.Document;
        var itemText = new TextRange(caret, paragraph.ContentEnd).Text.Trim();
        var following = document.Blocks.SkipWhile(b => !ReferenceEquals(b, paragraph)).Skip(1).ToList();
        var tail = following.Count > 0 && HoldsContent(new TextRange(following[0].ContentStart, document.ContentEnd))
            ? SerializeRange(new TextRange(following[0].ElementStart, document.ContentEnd))
            : null;

        foreach (var gone in following.Prepend(paragraph))
            document.Blocks.Remove(gone);
        var nothingLeft = !HoldsContent(new TextRange(document.ContentStart, document.ContentEnd));
        if (document.Blocks.Count == 0)
            document.Blocks.Add(new Paragraph());

        SyncBlock(block, rtb);
        var item = vm.SplitIntoChecklist(block, itemText, tail, dropTextBlock: nothingLeft);

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (FindChecklistTextBox(BlocksScrollViewer, item) is not { } box)
                return;

            box.Focus();
            box.CaretIndex = box.Text.Length;
        }));
    }

    // Text that is not blank, or an image.
    private static bool HoldsContent(TextRange range)
    {
        if (!string.IsNullOrWhiteSpace(range.Text))
            return true;

        for (var position = range.Start; position is not null && position.CompareTo(range.End) < 0;
             position = position.GetNextContextPosition(LogicalDirection.Forward))
        {
            if (position.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.EmbeddedElement)
                return true;
        }

        return false;
    }

    private static string SerializeRange(TextRange range)
    {
        using var ms = new MemoryStream();
        range.Save(ms, DataFormats.XamlPackage);
        return Convert.ToBase64String(ms.ToArray());
    }

    private void OnBulletList(object sender, RoutedEventArgs e)
    {
        var rtb = FindRichTextBox(sender);
        if (rtb is null) return;

        // Toggle bullets on the current selection: building a fresh List and
        // appending it moved the text to the bottom of the document instead.
        rtb.Focus();
        EditingCommands.ToggleBullets.Execute(null, rtb);
    }

    // Same toggle, "1." markers: both exporters already render Decimal lists.
    private void OnNumberedList(object sender, RoutedEventArgs e)
    {
        var rtb = FindRichTextBox(sender);
        if (rtb is null) return;

        rtb.Focus();
        EditingCommands.ToggleNumbering.Execute(null, rtb);
    }

    // --- Search bar element registration ---

    private void OnSearchBarLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Border border && border.Tag is BlockViewModel block)
            _searchBars[block.Id] = border;
    }

    private void OnSearchTextBoxLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBox tb && tb.Tag is BlockViewModel block)
            _searchTextBoxes[block.Id] = tb;
    }

    private void OnSearchStatusLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextBlock tb && tb.Tag is BlockViewModel block)
            _searchStatusBlocks[block.Id] = tb;
    }

    // --- Search functionality ---

    private void OnToggleSearch(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not BlockViewModel block) return;

        if (_searchBars.TryGetValue(block.Id, out var bar) && bar.Visibility == Visibility.Visible)
            CloseSearch(block.Id);
        else
            OpenSearch(block.Id);
    }

    // Also the Ctrl+F target when the focus sits in this block (MainWindow.OnFocusSearch).
    // An already-open bar just takes the focus back, the way a browser's find bar does.
    public void OpenSearch(Guid blockId)
    {
        if (!_searchBars.TryGetValue(blockId, out var bar))
            return;

        bar.Visibility = Visibility.Visible;
        if (_searchTextBoxes.TryGetValue(blockId, out var tb))
        {
            tb.Focus();
            tb.SelectAll();
        }
    }

    private void OnCloseSearch(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is BlockViewModel block)
            CloseSearch(block.Id);
    }

    private void CloseSearch(Guid blockId)
    {
        ClearHighlights(blockId);
        _searchMatches.Remove(blockId);
        _searchCurrentIndex.Remove(blockId);
        _marksUnderMatches.Remove(blockId);

        if (_searchBars.TryGetValue(blockId, out var bar))
            bar.Visibility = Visibility.Collapsed;

        if (_searchTextBoxes.TryGetValue(blockId, out var tb))
            tb.Text = string.Empty;

        if (_searchStatusBlocks.TryGetValue(blockId, out var status))
            status.Text = string.Empty;
    }

    private void OnSearchTextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is not TextBox tb || tb.Tag is not BlockViewModel block) return;

        _pendingSearchBlockId = block.Id;
        _pendingSearchText = tb.Text;

        if (_searchDebounceTimer == null)
        {
            _searchDebounceTimer = new DispatcherTimer
            {
                Interval = TimeSpan.FromMilliseconds(300)
            };
            _searchDebounceTimer.Tick += (_, _) =>
            {
                _searchDebounceTimer.Stop();
                PerformSearch(_pendingSearchBlockId, _pendingSearchText);
            };
        }

        _searchDebounceTimer.Stop();
        _searchDebounceTimer.Start();
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox tb || tb.Tag is not BlockViewModel block) return;

        if (e.Key == Key.Enter)
        {
            // Flush any pending debounced search immediately
            if (_searchDebounceTimer is { IsEnabled: true })
            {
                _searchDebounceTimer.Stop();
                PerformSearch(_pendingSearchBlockId, _pendingSearchText);
            }
            // If no search has run yet for current text, run it now
            else if (!_searchMatches.ContainsKey(block.Id) && !string.IsNullOrEmpty(tb.Text))
            {
                PerformSearch(block.Id, tb.Text);
            }

            if (Keyboard.Modifiers == ModifierKeys.Shift)
                NavigateMatch(block.Id, -1);
            else
                NavigateMatch(block.Id, 1);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CloseSearch(block.Id);
            e.Handled = true;
        }
    }

    private void OnSearchNext(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is BlockViewModel block)
            NavigateMatch(block.Id, 1);
    }

    private void OnSearchPrevious(object sender, RoutedEventArgs e)
    {
        if (sender is Button btn && btn.Tag is BlockViewModel block)
            NavigateMatch(block.Id, -1);
    }

    private void PerformSearch(Guid blockId, string searchText)
    {
        ClearHighlights(blockId);
        _searchMatches.Remove(blockId);
        _searchCurrentIndex.Remove(blockId);
        _marksUnderMatches.Remove(blockId);

        if (string.IsNullOrEmpty(searchText) || !_richTextBoxes.TryGetValue(blockId, out var rtb))
        {
            UpdateSearchStatus(blockId);
            return;
        }

        var matches = FindAllMatches(rtb.Document, searchText);
        _searchMatches[blockId] = matches;
        _marksUnderMatches[blockId] = matches.SelectMany(MarksUnder).ToList();

        if (matches.Count > 0)
        {
            foreach (var match in matches)
                ApplyHighlight(match, Brushes.Yellow);

            _searchCurrentIndex[blockId] = 0;
            ApplyHighlight(matches[0], Brushes.Orange);
            BringIntoView(rtb, matches[0]);
        }

        UpdateSearchStatus(blockId);
    }

    private void NavigateMatch(Guid blockId, int direction)
    {
        if (!_searchMatches.TryGetValue(blockId, out var matches) || matches.Count == 0) return;
        if (!_searchCurrentIndex.TryGetValue(blockId, out var current)) return;

        // Reset current highlight to yellow
        ApplyHighlight(matches[current], Brushes.Yellow);

        // Move to next/previous
        var next = (current + direction + matches.Count) % matches.Count;
        _searchCurrentIndex[blockId] = next;

        // Highlight active match in orange
        ApplyHighlight(matches[next], Brushes.Orange);

        if (_richTextBoxes.TryGetValue(blockId, out var rtb))
            BringIntoView(rtb, matches[next]);

        UpdateSearchStatus(blockId);
    }

    private static List<TextRange> FindAllMatches(FlowDocument doc, string searchText)
    {
        // Build a flat list of TextPointers — one per text character — by walking
        // through each text run and advancing a pointer symbol by symbol.
        // This avoids O(n) GetPositionAtOffset calls per character.
        var charPointers = new List<TextPointer>();
        var textBuilder = new System.Text.StringBuilder();
        var position = doc.ContentStart;

        while (position != null && position.CompareTo(doc.ContentEnd) < 0)
        {
            if (position.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text)
            {
                var text = position.GetTextInRun(LogicalDirection.Forward);
                var pointer = position;
                for (var i = 0; i < text.Length; i++)
                {
                    charPointers.Add(pointer);
                    textBuilder.Append(text[i]);
                    pointer = pointer.GetNextInsertionPosition(LogicalDirection.Forward) ?? pointer;
                }
            }

            position = position.GetNextContextPosition(LogicalDirection.Forward);
        }

        var fullText = textBuilder.ToString();
        var matches = new List<TextRange>();
        if (fullText.Length < searchText.Length)
            return matches;

        var searchIndex = 0;
        while (searchIndex <= fullText.Length - searchText.Length)
        {
            var found = fullText.IndexOf(searchText, searchIndex, StringComparison.OrdinalIgnoreCase);
            if (found < 0) break;

            var start = charPointers[found];
            var endCharIndex = found + searchText.Length;
            var end = endCharIndex < charPointers.Count
                ? charPointers[endCharIndex]
                : doc.ContentEnd;

            matches.Add(new TextRange(start, end));
            searchIndex = found + searchText.Length;
        }

        return matches;
    }

    private void ApplyHighlight(TextRange range, Brush background) => WithoutDirtyTracking(() =>
        range.ApplyPropertyValue(TextElement.BackgroundProperty, background));

    private bool ClearHighlights(Guid blockId)
    {
        if (!_searchMatches.TryGetValue(blockId, out var matches) || matches.Count == 0) return false;
        if (!_richTextBoxes.ContainsKey(blockId)) return false;

        // null rather than Transparent: Transparent is still a value, and it
        // would be written into the note along with the rest of the document.
        WithoutDirtyTracking(() =>
        {
            foreach (var match in matches)
                match.ApplyPropertyValue(TextElement.BackgroundProperty, null);
            foreach (var (range, mark) in _marksUnderMatches.GetValueOrDefault(blockId) ?? [])
                range.ApplyPropertyValue(TextElement.BackgroundProperty, mark);
        });

        return true;
    }

    // Each stretch of a match that sits in marked text (on its run, or a span around it), with
    // the mark it had.
    private static IEnumerable<(TextRange Range, Brush Mark)> MarksUnder(TextRange match)
    {
        var marks = new List<(TextRange, Brush)>();
        for (var position = match.Start; position.CompareTo(match.End) < 0;)
        {
            var next = position.GetNextContextPosition(LogicalDirection.Forward);
            if (next is null)
                break;

            if (position.GetPointerContext(LogicalDirection.Forward) == TextPointerContext.Text && MarkOf(position.Parent) is { } mark)
                marks.Add((new TextRange(position, next.CompareTo(match.End) > 0 ? match.End : next), mark));
            position = next;
        }

        return marks;
    }

    private static Brush? MarkOf(DependencyObject? node)
    {
        for (; node is Inline inline; node = inline.Parent)
        {
            if (inline.ReadLocalValue(TextElement.BackgroundProperty) is Brush brush)
                return brush;
        }

        return null;
    }

    private void ReapplyHighlights(Guid blockId)
    {
        if (!_searchMatches.TryGetValue(blockId, out var matches) || matches.Count == 0) return;

        var current = _searchCurrentIndex.GetValueOrDefault(blockId, 0);
        for (var i = 0; i < matches.Count; i++)
            ApplyHighlight(matches[i], i == current ? Brushes.Orange : Brushes.Yellow);
    }

    private void UpdateSearchStatus(Guid blockId)
    {
        if (!_searchStatusBlocks.TryGetValue(blockId, out var status)) return;

        if (!_searchMatches.TryGetValue(blockId, out var matches) || matches.Count == 0)
        {
            var hasSearchText = _searchTextBoxes.TryGetValue(blockId, out var tb)
                                && !string.IsNullOrEmpty(tb.Text);
            status.Text = hasSearchText ? "No matches" : string.Empty;
            return;
        }

        var current = _searchCurrentIndex.GetValueOrDefault(blockId, 0);
        status.Text = $"{current + 1} of {matches.Count}";
    }

    private static void BringIntoView(RichTextBox rtb, TextRange range)
    {
        rtb.Selection.Select(range.Start, range.End);

        var frameworkElement = range.Start.GetAdjacentElement(LogicalDirection.Forward) as FrameworkContentElement
                              ?? range.Start.Paragraph;
        frameworkElement?.BringIntoView();

        // Also scroll the outer ScrollViewer so the RichTextBox itself is visible
        for (DependencyObject? parent = VisualTreeHelper.GetParent(rtb); parent != null; parent = VisualTreeHelper.GetParent(parent))
        {
            if (parent is ScrollViewer sv)
            {
                var transform = rtb.TransformToAncestor(sv);
                var rect = range.Start.GetCharacterRect(LogicalDirection.Forward);
                if (rect != Rect.Empty)
                {
                    var pointInScrollViewer = transform.Transform(new Point(0, rect.Top));
                    var targetOffset = sv.VerticalOffset + pointInScrollViewer.Y - sv.ViewportHeight / 2;
                    sv.ScrollToVerticalOffset(Math.Max(0, targetOffset));
                }
                break;
            }
        }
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

    // Enter in an item adds one below it and moves the caret there, the way every
    // checklist behaves; the row itself only exists after the next layout pass.
    private void OnChecklistItemKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not TextBox box || box.Tag is not ChecklistItemViewModel item || DataContext is not NoteEditorViewModel vm)
            return;

        if (ChecklistMoveOffset(e.Key == Key.System ? e.SystemKey : e.Key, Keyboard.Modifiers) is { } offset)
        {
            e.Handled = true;
            MoveChecklistItem(vm, item, offset, box.CaretIndex);
            return;
        }

        if (OpensItemNote(e.Key, Keyboard.Modifiers))
        {
            e.Handled = true;
            OpenItemNote(item);
            return;
        }

        if (e.Key != Key.Enter)
            return;

        var block = vm.Blocks.FirstOrDefault(b => b.ChecklistItems.Contains(item));
        if (block is null)
            return;

        var added = vm.InsertChecklistItemAfter(block, item);
        e.Handled = true;

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded,
            new Action(() => FindChecklistTextBox(BlocksScrollViewer, added)?.Focus()));
    }

    // Shift+Enter in an item opens its note; Enter alone adds the next item.
    internal static bool OpensItemNote(Key key, ModifierKeys modifiers) =>
        key == Key.Enter && modifiers == ModifierKeys.Shift;

    private void OnItemNote(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ChecklistItemViewModel item })
            OpenItemNote(item);
    }

    // The field only exists once the open state has been laid out: focus it a pass later,
    // caret at the end of what is already there.
    private void OpenItemNote(ChecklistItemViewModel item)
    {
        item.IsNoteOpen = true;
        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (FindTextBox(BlocksScrollViewer, box => box.Name == "ItemNote" && ReferenceEquals(box.DataContext, item)) is not { } box)
                return;

            box.Focus();
            box.CaretIndex = box.Text.Length;
        }));
    }

    // Held open while it has the focus, so emptying a note does not make its field vanish
    // under the caret; left empty, it closes.
    private void OnItemNoteGotFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChecklistItemViewModel item })
            item.IsNoteOpen = true;
    }

    private void OnItemNoteLostFocus(object sender, KeyboardFocusChangedEventArgs e)
    {
        if (sender is FrameworkElement { DataContext: ChecklistItemViewModel item } && !item.HasNote)
            item.IsNoteOpen = false;
    }

    // Alt turns the arrow keys into Key.System, with the real key in SystemKey.
    internal static int? ChecklistMoveOffset(Key key, ModifierKeys modifiers) =>
        modifiers != ModifierKeys.Alt ? null : key switch
        {
            Key.Up => -1,
            Key.Down => 1,
            _ => null
        };

    // The row is rebuilt by the move: the focus and the caret follow it to its new place.
    internal void MoveChecklistItem(NoteEditorViewModel vm, ChecklistItemViewModel item, int offset, int caretIndex)
    {
        if (!vm.MoveChecklistItem(item, offset))
            return;

        _ = Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() =>
        {
            if (FindChecklistTextBox(BlocksScrollViewer, item) is not { } box)
                return;

            box.Focus();
            box.CaretIndex = Math.Min(caretIndex, box.Text.Length);
        }));
    }

    private static TextBox? FindChecklistTextBox(DependencyObject root, ChecklistItemViewModel item) =>
        FindTextBox(root, box => ReferenceEquals(box.Tag, item));

    private static TextBox? FindTextBox(DependencyObject root, Func<TextBox, bool> match)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is TextBox box && match(box))
                return box;
            if (FindTextBox(child, match) is { } hit)
                return hit;
        }

        return null;
    }

    // --- Drag and drop: files from Explorer, blocks by their grip ---

    // Tunnelling, from the root: a file dropped on a text block must not land in its
    // RichTextBox as a file path or an embedded object.
    private void OnEditorPreviewDragOver(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop))
            return;

        e.Effects = DragDropEffects.Copy;
        e.Handled = true;
    }

    private void OnEditorPreviewDrop(object sender, DragEventArgs e)
    {
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] paths)
            return;

        e.Handled = true;
        DropFiles(paths);
    }

    internal void DropFiles(IReadOnlyList<string> paths)
    {
        if (DataContext is NoteEditorViewModel vm)
            vm.AddFileBlocks(paths);
    }

    private Point _gripDownAt;

    private void OnBlockGripMouseDown(object sender, MouseButtonEventArgs e) => _gripDownAt = e.GetPosition(this);

    private void OnBlockGripMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || sender is not FrameworkElement { DataContext: BlockViewModel block } grip)
            return;

        var moved = e.GetPosition(this) - _gripDownAt;
        if (Math.Abs(moved.X) < SystemParameters.MinimumHorizontalDragDistance
            && Math.Abs(moved.Y) < SystemParameters.MinimumVerticalDragDistance)
            return;

        DragDrop.DoDragDrop(grip, new DataObject(typeof(BlockViewModel), block), DragDropEffects.Move);
    }

    private void OnBlockPreviewDragOver(object sender, DragEventArgs e)
    {
        if (sender is not Border { DataContext: BlockViewModel target } card || e.Data.GetData(typeof(BlockViewModel)) is not BlockViewModel dragged)
            return;

        e.Handled = true;
        if (ReferenceEquals(dragged, target))
        {
            e.Effects = DragDropEffects.None;
            HideDropMarker(card);
            return;
        }

        e.Effects = DragDropEffects.Move;
        ShowDropMarker(card, below: IsLowerHalf(card, e));
    }

    private void OnBlockDragLeave(object sender, DragEventArgs e)
    {
        if (sender is Border card)
            HideDropMarker(card);
    }

    private void OnBlockPreviewDrop(object sender, DragEventArgs e)
    {
        if (sender is not Border { DataContext: BlockViewModel target } card || e.Data.GetData(typeof(BlockViewModel)) is not BlockViewModel dragged)
            return;

        e.Handled = true;
        HideDropMarker(card);
        DropBlock(dragged, target, below: IsLowerHalf(card, e));
    }

    // Moving a block rebuilds its card, and a RichTextBox reloads from its block: whatever
    // was typed since the last sync would be lost, so every text block is synced first.
    internal void DropBlock(BlockViewModel dragged, BlockViewModel target, bool below)
    {
        if (DataContext is not NoteEditorViewModel vm || ReferenceEquals(dragged, target))
            return;

        var from = vm.Blocks.IndexOf(dragged);
        var to = vm.Blocks.IndexOf(target) + (below ? 1 : 0);
        if (from < to)
            to--; // the dragged block leaves its place first

        SyncAllRichTextBoxes();
        vm.MoveBlock(dragged, to);
    }

    private static bool IsLowerHalf(FrameworkElement card, DragEventArgs e) =>
        e.GetPosition(card).Y > card.ActualHeight / 2;

    private static void ShowDropMarker(Border card, bool below)
    {
        card.BorderBrush = (Brush)card.FindResource("AccentBrush");
        card.BorderThickness = below ? new Thickness(1, 1, 1, 4) : new Thickness(1, 4, 1, 1);
    }

    private static void HideDropMarker(Border card)
    {
        card.ClearValue(Border.BorderBrushProperty);
        card.BorderThickness = new Thickness(1);
    }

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
