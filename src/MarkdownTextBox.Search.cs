using System;
using System.Collections.Generic;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace PaperTodo;

public sealed partial class MarkdownTextBox
{
    public static int[] FindSearchMatchOffsets(string? text, string? query, bool matchCase)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(query) || query.Length > text.Length)
        {
            return Array.Empty<int>();
        }

        var comparison = matchCase
            ? StringComparison.Ordinal
            : StringComparison.OrdinalIgnoreCase;
        var textSpan = text.AsSpan();
        var querySpan = query.AsSpan();
        var queryLength = querySpan.Length;

        List<int>? matches = null;
        var searchStart = 0;
        while (searchStart <= textSpan.Length - queryLength)
        {
            var relative = textSpan[searchStart..].IndexOf(querySpan, comparison);
            if (relative < 0)
            {
                break;
            }

            var matchOffset = searchStart + relative;
            matches ??= new List<int>(16);
            matches.Add(matchOffset);
            searchStart = matchOffset + queryLength;
        }

        return matches is null ? Array.Empty<int>() : matches.ToArray();
    }

    public static int FindNearestSearchMatchIndex(ReadOnlySpan<int> matchOffsets, int anchorOffset, bool forward = true)
    {
        if (matchOffsets.IsEmpty)
        {
            return -1;
        }

        var index = matchOffsets.BinarySearch(anchorOffset);
        if (index >= 0)
        {
            return index;
        }

        var insertionIndex = ~index;
        if (forward)
        {
            return insertionIndex < matchOffsets.Length ? insertionIndex : 0;
        }

        return insertionIndex > 0 ? insertionIndex - 1 : matchOffsets.Length - 1;
    }

    public void SetSearchHighlights(int[] matchOffsets, int matchLength, int activeMatchIndex)
    {
        _searchHighlightRenderer.UpdateMatches(matchOffsets, matchLength, activeMatchIndex);
        TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
    }

    public void SetActiveSearchMatchIndex(int activeMatchIndex)
    {
        if (_searchHighlightRenderer.SetActiveIndex(activeMatchIndex))
        {
            TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
        }
    }

    public void ClearSearchHighlights()
    {
        if (_searchHighlightRenderer.Clear())
        {
            TextArea.TextView.InvalidateLayer(KnownLayer.Selection);
        }
    }

    public void ScrollToSearchMatch(int matchOffset, int matchLength, bool selectInEditor = false)
    {
        var document = Document;
        if (document == null || document.TextLength <= 0 || matchLength <= 0)
        {
            return;
        }

        var clampedStart = Math.Clamp(matchOffset, 0, document.TextLength);
        var clampedLength = Math.Clamp(matchLength, 0, document.TextLength - clampedStart);

        if (selectInEditor && !_isPreviewMode && !IsReadOnly)
        {
            Select(clampedStart, clampedLength);
            CaretOffset = clampedStart + clampedLength;
        }
        else
        {
            if (_isPreviewMode && SelectionLength > 0)
            {
                Select(clampedStart, 0);
            }
            CaretOffset = clampedStart;
        }

        var location = document.GetLocation(clampedStart);
        ScrollTo(location.Line, location.Column);
    }

    private sealed class NoteSearchHighlightRenderer : IBackgroundRenderer
    {
        private const int MaxRenderedMatchesPerFrame = 400;
        private readonly MarkdownTextBox _owner;
        private int[] _matchOffsets = Array.Empty<int>();
        private int _matchLength;
        private int _activeMatchIndex = -1;

        public NoteSearchHighlightRenderer(MarkdownTextBox owner)
        {
            _owner = owner;
        }

        public KnownLayer Layer => KnownLayer.Selection;

        public void UpdateMatches(int[] matchOffsets, int matchLength, int activeMatchIndex)
        {
            _matchOffsets = matchOffsets ?? Array.Empty<int>();
            _matchLength = Math.Max(0, matchLength);
            _activeMatchIndex = _matchOffsets.Length > 0 && activeMatchIndex >= 0 && activeMatchIndex < _matchOffsets.Length
                ? activeMatchIndex
                : -1;
        }

        public bool SetActiveIndex(int activeMatchIndex)
        {
            var normalized = _matchOffsets.Length > 0 && activeMatchIndex >= 0 && activeMatchIndex < _matchOffsets.Length
                ? activeMatchIndex
                : -1;
            if (_activeMatchIndex == normalized)
            {
                return false;
            }

            _activeMatchIndex = normalized;
            return true;
        }

        public bool Clear()
        {
            if (_matchOffsets.Length == 0 && _matchLength == 0 && _activeMatchIndex == -1)
            {
                return false;
            }

            _matchOffsets = Array.Empty<int>();
            _matchLength = 0;
            _activeMatchIndex = -1;
            return true;
        }

        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            var document = textView.Document;
            if (document == null ||
                _matchOffsets.Length == 0 ||
                _matchLength <= 0 ||
                !textView.VisualLinesValid ||
                textView.VisualLines.Count == 0)
            {
                return;
            }

            var docLength = document.TextLength;
            if (docLength <= 0)
            {
                return;
            }

            var firstVisibleOffset = textView.VisualLines[0].FirstDocumentLine.Offset;
            var lastVisibleOffset = textView.VisualLines[^1].LastDocumentLine.EndOffset;
            var startIndex = FindFirstOverlappingMatchIndex(_matchOffsets, _matchLength, firstVisibleOffset);
            if (startIndex >= _matchOffsets.Length)
            {
                return;
            }

            BackgroundGeometryBuilder? matchBuilder = null;
            var renderedCount = 0;
            for (var i = startIndex; i < _matchOffsets.Length; i++)
            {
                var start = _matchOffsets[i];
                if (start > lastVisibleOffset)
                {
                    break;
                }

                if (i == _activeMatchIndex)
                {
                    continue;
                }

                var segStart = Math.Clamp(start, 0, docLength);
                var segLen = Math.Clamp(_matchLength, 0, docLength - segStart);
                if (segLen <= 0)
                {
                    continue;
                }

                matchBuilder ??= new BackgroundGeometryBuilder
                {
                    AlignToWholePixels = true,
                    CornerRadius = 2.5,
                    BorderThickness = 0
                };
                matchBuilder.AddSegment(textView, new TextSegment
                {
                    StartOffset = segStart,
                    Length = segLen
                });

                renderedCount++;
                if (renderedCount >= MaxRenderedMatchesPerFrame)
                {
                    break;
                }
            }

            if (matchBuilder != null)
            {
                var matchGeometry = matchBuilder.CreateGeometry();
                if (matchGeometry != null)
                {
                    drawingContext.DrawGeometry(Theme.SearchMatchBrush, null, matchGeometry);
                }
            }

            if (_activeMatchIndex >= 0 && _activeMatchIndex < _matchOffsets.Length)
            {
                var activeStart = _matchOffsets[_activeMatchIndex];
                var activeEnd = activeStart + _matchLength;
                if (activeEnd >= firstVisibleOffset && activeStart <= lastVisibleOffset)
                {
                    var segStart = Math.Clamp(activeStart, 0, docLength);
                    var segLen = Math.Clamp(_matchLength, 0, docLength - segStart);
                    if (segLen > 0)
                    {
                        var activeBuilder = new BackgroundGeometryBuilder
                        {
                            AlignToWholePixels = true,
                            CornerRadius = 2.5,
                            BorderThickness = 1.0
                        };
                        activeBuilder.AddSegment(textView, new TextSegment
                        {
                            StartOffset = segStart,
                            Length = segLen
                        });
                        var activeGeometry = activeBuilder.CreateGeometry();
                        if (activeGeometry != null)
                        {
                            var activePen = new Pen(Theme.SearchActiveMatchBorderBrush, 1.0);
                            activePen.Freeze();
                            drawingContext.DrawGeometry(Theme.SearchActiveMatchBrush, activePen, activeGeometry);
                        }
                    }
                }
            }
        }

        private static int FindFirstOverlappingMatchIndex(int[] matchOffsets, int matchLength, int firstVisibleOffset)
        {
            var minStart = Math.Max(0, firstVisibleOffset - matchLength + 1);
            var index = Array.BinarySearch(matchOffsets, minStart);
            return index >= 0 ? index : ~index;
        }
    }
}
