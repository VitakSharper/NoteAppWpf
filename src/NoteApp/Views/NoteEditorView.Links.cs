using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Threading;
using NoteApp.Domain.Functional;
using NoteApp.Domain.ValueObjects;
using NoteApp.Services;
using NoteApp.ViewModels;

namespace NoteApp.Views;

// Web addresses and note links: opening on click, the hand cursor, the copy buttons.
public partial class NoteEditorView
{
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
}
