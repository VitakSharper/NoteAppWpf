using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NoteApp.ViewModels;

namespace NoteApp.Views;

// The find bar of each text block, and the list's search carried into the note it opened.
public partial class NoteEditorView
{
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
}
