using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Media;
using DiffPlex;
using DiffPlex.DiffBuilder.Model;
using FModel.Settings;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace FModel.Views.Resources.Controls.Diff;

public partial class DataDiffViewer
{
    /// <summary>
    /// 行の背景の色。ダークは濃い地、ホワイトは淡い地にして、どちらでも上の文字が読めるようにする。
    /// 右端の目印（ExpandingNavbar）は細い線なので、テーマによらず濃い色（*Marker）を使う
    /// </summary>
    public static class DiffColors
    {
        private static readonly Brush _darkInsert = Frozen(50, 90, 30);
        private static readonly Brush _darkDelete = Frozen(140, 50, 50);
        private static readonly Brush _darkModify = Frozen(110, 100, 70);
        private static readonly Brush _darkMove = Frozen(70, 100, 155);
        private static readonly Brush _darkCharDiff = Frozen(160, 140, 90);

        private static readonly Brush _whiteInsert = Frozen(0xDA, 0xFB, 0xE1);
        private static readonly Brush _whiteDelete = Frozen(0xFF, 0xE0, 0xDE);
        private static readonly Brush _whiteModify = Frozen(0xFF, 0xF5, 0xCC);
        private static readonly Brush _whiteMove = Frozen(0xDD, 0xEB, 0xFF);
        private static readonly Brush _whiteCharDiff = Frozen(0xF5, 0xD6, 0x8B);

        private static bool IsWhite => UserSettings.Default.Theme == ETheme.White;

        public static Brush Insert => IsWhite ? _whiteInsert : _darkInsert;
        public static Brush Delete => IsWhite ? _whiteDelete : _darkDelete;
        public static Brush Modify => IsWhite ? _whiteModify : _darkModify;
        public static Brush Move => IsWhite ? _whiteMove : _darkMove;
        public static Brush CharDiff => IsWhite ? _whiteCharDiff : _darkCharDiff;
        public static readonly Brush Transparent = Brushes.Transparent;

        public static Brush InsertMarker => _darkInsert;
        public static Brush DeleteMarker => _darkDelete;
        public static Brush ModifyMarker => _darkModify;
        public static Brush MoveMarker => _darkMove;

        private static Brush Frozen(byte r, byte g, byte b)
        {
            var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
            brush.Freeze();
            return brush;
        }
    }

    public class DiffAlignment(List<string> l, List<string> r, List<LineMeta> m)
    {
        public List<string> LeftLines { get; } = l;
        public List<string> RightLines { get; } = r;
        public List<LineMeta> Meta { get; } = m;
    }

    public class LineMeta(DiffPiece old, DiffPiece @new)
    {
        public DiffPiece Old { get; } = old;
        public DiffPiece New { get; } = @new;
    }

    private class DataDiffColorizer(
        DiffAlignment alignment,
        HashSet<string> movedStrings,
        bool isLeft,
        int lineOffset = 0)
        : DocumentColorizingTransformer
    {
        private static readonly char[] _wordSeparators = [' ', '\t', '\r', '\n', ',', '.', ':', ';', '"', '\'', '[', ']', '{', '}', '(', ')', '=', '!'];

        protected override void ColorizeLine(DocumentLine line)
        {
            int row = line.LineNumber - 1 - lineOffset;
            if (row < 0 || row >= alignment.Meta.Count)
                return;

            var meta = alignment.Meta[row];
            var piece = isLeft ? meta.Old : meta.New;

            if (piece == null || piece.Type == ChangeType.Unchanged)
                return;

            Brush baseBrush = piece.Type switch
            {
                ChangeType.Inserted => DiffColors.Insert,
                ChangeType.Deleted => DiffColors.Delete,
                ChangeType.Modified => DiffColors.Modify,
                _ => DiffColors.Transparent
            };

            if (piece.Type == ChangeType.Inserted && movedStrings.Contains(piece.Text))
            {
                baseBrush = DiffColors.Move;
            }

            ChangeLinePart(line.Offset, line.EndOffset, e =>
                e.TextRunProperties.SetBackgroundBrush(baseBrush));

            if (piece.Type == ChangeType.Modified && meta.Old != null && meta.New != null)
            {
                var diff = Differ.Instance.CreateWordDiffs(meta.Old.Text ?? "", meta.New.Text ?? "", ignoreWhitespace: false, _wordSeparators);

                string lineText = CurrentContext.Document.GetText(line);
                int lineStart = line.Offset;

                if (isLeft)
                {
                    var oldWords = diff.PiecesOld;
                    int charIndex = 0;

                    foreach (var block in diff.DiffBlocks)
                    {
                        for (int i = block.DeleteStartA; i < block.DeleteStartA + block.DeleteCountA; i++)
                        {
                            var word = oldWords[i];
                            int index = lineText.IndexOf(word, charIndex, StringComparison.Ordinal);

                            if (index < 0) continue;

                            ChangeLinePart(
                                lineStart + index,
                                lineStart + index + word.Length,
                                e => e.TextRunProperties.SetBackgroundBrush(DiffColors.CharDiff));
                            charIndex = index + word.Length;
                        }
                    }
                }
                else
                {
                    var newWords = diff.PiecesNew;
                    int charIndex = 0;

                    foreach (var block in diff.DiffBlocks)
                    {
                        for (int i = block.InsertStartB; i < block.InsertStartB + block.InsertCountB; i++)
                        {
                            var word = newWords[i];
                            int index = lineText.IndexOf(word, charIndex, StringComparison.Ordinal);

                            if (index < 0) continue;

                            ChangeLinePart(
                                lineStart + index,
                                lineStart + index + word.Length,
                                e => e.TextRunProperties.SetBackgroundBrush(DiffColors.CharDiff));
                            charIndex = index + word.Length;
                        }
                    }
                }
            }
        }

        // 片側にしか無い行の空いたところに引く斜線。ホワイトでは薄くする
        public static DrawingBrush CreateGapBrush(bool white)
        {
            var background = new SolidColorBrush(white ? Color.FromArgb(40, 140, 150, 160) : Color.FromArgb(120, 60, 60, 60));
            var line = new GeometryDrawing(
                null,
                new Pen(new SolidColorBrush(white ? Color.FromArgb(110, 160, 170, 180) : Color.FromArgb(180, 100, 100, 100)), 1),
                new GeometryGroup
                {
                    Children = { new LineGeometry(new Point(0, 0), new Point(4, 4)) }
                });

            return new DrawingBrush
            {
                Drawing = new DrawingGroup
                {
                    Children =
                    {
                        new GeometryDrawing(background, null, new RectangleGeometry(new Rect(0, 0, 4, 4))),
                        line
                    }
                },
                TileMode = TileMode.Tile,
                Viewport = new Rect(0, 0, 4, 4),
                ViewportUnits = BrushMappingMode.Absolute,
                Viewbox = new Rect(0, 0, 4, 4),
                ViewboxUnits = BrushMappingMode.Absolute,
                Stretch = Stretch.None
            };
        }
    }

    private static readonly DrawingBrush _darkGapBrush = DataDiffColorizer.CreateGapBrush(white: false);
    private static readonly DrawingBrush _whiteGapBrush = DataDiffColorizer.CreateGapBrush(white: true);
    public class GapWidthBackgroundRenderer(Dictionary<int, double> gapLineToWidth)
        : IBackgroundRenderer
    {
        public KnownLayer Layer => KnownLayer.Background;

        // Maps 0-based line index to the pixel width to fill with the gap brush
        public void Draw(TextView textView, DrawingContext drawingContext)
        {
            if (gapLineToWidth == null || gapLineToWidth.Count == 0)
                return;

            textView.EnsureVisualLines();

            foreach (var visualLine in textView.VisualLines)
            {
                int lineNumber = visualLine.FirstDocumentLine.LineNumber - 1;

                if (!gapLineToWidth.TryGetValue(lineNumber, out double width) || !(width > 0))
                    continue;

                var textLine = visualLine.GetTextLine(0);
                double x = textLine.WidthIncludingTrailingWhitespace - textView.HorizontalOffset;
                double y = visualLine.GetTextLineVisualYPosition(textLine, VisualYPosition.TextTop)
                           - textView.VerticalOffset;

                var rect = new Rect(new Point(x, y), new Size(width, textLine.Height));
                drawingContext.DrawRectangle(UserSettings.Default.Theme == ETheme.White ? _whiteGapBrush : _darkGapBrush, null, rect);
            }
        }
    }
}