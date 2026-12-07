using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using Brush = System.Windows.Media.Brush;
using Point = System.Windows.Point;

namespace PaperTodo;

public enum CapsuleIconKind
{
    Todo,
    Note,
    Script
}

public enum PaperIconGlyph
{
    CapsuleTodo,
    CapsuleTodoEmpty,
    CapsuleNote,
    CapsuleNoteEmpty,
    CapsuleScript,
    TopNewTodo,
    TopNewNote,
    LinkTargetOff,
    LinkTargetOn,
    ExternalOpen,
    PinOutline,
    PinFilled,
    CollapseMinus,
    CloseCross,
    Plus,
    Trash,
    LinkChain,
    FolderLink,
    Lightning,
    SearchMagnifier,
    ChevronUp,
    ChevronDown,
    ChevronLeft,
    ChevronRight,
    DragGrip,
    Checkmark
}

public static class PaperIcons
{
    private readonly record struct GlyphSpec(string Data, double StrokeThickness = 1.5, bool FillClosed = false);

    private static readonly Dictionary<PaperIconGlyph, (Geometry Geometry, double StrokeThickness, bool FillClosed)> Cache = new();

    public static PaperIconGlyph ForCapsuleKind(CapsuleIconKind kind, bool isEmptyVisual = false) => kind switch
    {
        CapsuleIconKind.Todo => isEmptyVisual ? PaperIconGlyph.CapsuleTodoEmpty : PaperIconGlyph.CapsuleTodo,
        CapsuleIconKind.Script => PaperIconGlyph.CapsuleScript,
        _ => isEmptyVisual ? PaperIconGlyph.CapsuleNoteEmpty : PaperIconGlyph.CapsuleNote
    };

    public static CapsuleIconKind ResolveCapsuleKind(PaperData paper, bool isScriptCapsule)
    {
        if (paper.Type == PaperTypes.Todo)
        {
            return CapsuleIconKind.Todo;
        }

        return isScriptCapsule
            ? CapsuleIconKind.Script
            : CapsuleIconKind.Note;
    }

    public static Viewbox Create(PaperIconGlyph glyph, double size = 13, Brush? brush = null)
    {
        var (geometry, strokeThickness, fillClosed) = GetCached(glyph);
        var viewbox = new Viewbox
        {
            Width = size,
            Height = size,
            Stretch = Stretch.Uniform,
            SnapsToDevicePixels = true,
            UseLayoutRounding = true,
            IsHitTestVisible = false,
            Focusable = false
        };

        if (brush != null)
        {
            TextElement.SetForeground(viewbox, brush);
        }

        var foregroundBinding = new Binding
        {
            Path = new PropertyPath(TextElement.ForegroundProperty),
            Source = viewbox
        };

        var path = new Path
        {
            Data = geometry,
            StrokeThickness = strokeThickness,
            StrokeStartLineCap = PenLineCap.Round,
            StrokeEndLineCap = PenLineCap.Round,
            StrokeLineJoin = PenLineJoin.Round,
            Stretch = Stretch.None
        };
        BindingOperations.SetBinding(path, Shape.StrokeProperty, foregroundBinding);
        if (fillClosed)
        {
            BindingOperations.SetBinding(path, Shape.FillProperty, foregroundBinding);
        }

        var canvas = new Canvas
        {
            Width = 16,
            Height = 16,
            ClipToBounds = false
        };
        canvas.Children.Add(path);
        viewbox.Child = canvas;
        viewbox.Tag = glyph;
        return viewbox;
    }

    public static void SetGlyph(Viewbox viewbox, PaperIconGlyph glyph)
    {
        if (viewbox.Tag is PaperIconGlyph existing && existing == glyph)
        {
            return;
        }

        var (geometry, strokeThickness, fillClosed) = GetCached(glyph);
        if (viewbox.Child is Canvas canvas && canvas.Children.Count > 0 && canvas.Children[0] is Path path)
        {
            path.Data = geometry;
            path.StrokeThickness = strokeThickness;
            if (fillClosed)
            {
                BindingOperations.SetBinding(path, Shape.FillProperty, new Binding
                {
                    Path = new PropertyPath(TextElement.ForegroundProperty),
                    Source = viewbox
                });
            }
            else
            {
                BindingOperations.ClearBinding(path, Shape.FillProperty);
                path.Fill = null;
            }
        }

        viewbox.Tag = glyph;
    }

    public static void SetBrush(DependencyObject iconOrOwner, Brush brush)
    {
        TextElement.SetForeground(iconOrOwner, brush);
    }

    private static (Geometry Geometry, double StrokeThickness, bool FillClosed) GetCached(PaperIconGlyph glyph)
    {
        if (Cache.TryGetValue(glyph, out var entry))
        {
            return entry;
        }

        var spec = GetSpec(glyph);
        var parsed = Geometry.Parse(spec.Data);
        if (parsed.CanFreeze)
        {
            parsed.Freeze();
        }

        entry = (parsed, spec.StrokeThickness, spec.FillClosed);
        Cache[glyph] = entry;
        return entry;
    }

    private static GlyphSpec GetSpec(PaperIconGlyph glyph) => glyph switch
    {
        PaperIconGlyph.CapsuleTodo => new GlyphSpec(
            "M 3.1,4.2 C 3.1,3.48 3.68,2.9 4.4,2.9 L 11.6,2.9 C 12.32,2.9 12.9,3.48 12.9,4.2 L 12.9,11.8 C 12.9,12.52 12.32,13.1 11.6,13.1 L 4.4,13.1 C 3.68,13.1 3.1,12.52 3.1,11.8 Z M 5.5,8.1 L 7.2,9.8 L 10.6,6.2",
            1.45),
        PaperIconGlyph.CapsuleTodoEmpty => new GlyphSpec(
            "M 3.1,4.2 C 3.1,3.48 3.68,2.9 4.4,2.9 L 11.6,2.9 C 12.32,2.9 12.9,3.48 12.9,4.2 L 12.9,11.8 C 12.9,12.52 12.32,13.1 11.6,13.1 L 4.4,13.1 C 3.68,13.1 3.1,12.52 3.1,11.8 Z",
            1.45),
        PaperIconGlyph.CapsuleNote => new GlyphSpec(
            "M 3.8,2.6 L 9.8,2.6 L 12.5,5.3 L 12.5,13.4 L 3.8,13.4 Z M 9.6,2.7 L 9.6,5.5 L 12.4,5.5 M 6.0,8.3 L 10.3,8.3 M 6.0,10.8 L 9.0,10.8",
            1.45),
        PaperIconGlyph.CapsuleNoteEmpty => new GlyphSpec(
            "M 3.8,2.6 L 9.8,2.6 L 12.5,5.3 L 12.5,13.4 L 3.8,13.4 Z M 9.6,2.7 L 9.6,5.5 L 12.4,5.5",
            1.45),
        PaperIconGlyph.CapsuleScript or PaperIconGlyph.Lightning => new GlyphSpec(
            "M 9.1,2.2 L 4.4,8.5 L 7.9,8.5 L 6.9,13.8 L 11.6,7.5 L 8.1,7.5 Z",
            1.4),
        PaperIconGlyph.TopNewTodo => new GlyphSpec(
            "M 8.3,3.5 L 4.2,3.5 C 3.54,3.5 3.0,4.04 3.0,4.7 L 3.0,11.8 C 3.0,12.46 3.54,13.0 4.2,13.0 L 10.6,13.0 C 11.26,13.0 11.8,12.46 11.8,11.8 L 11.8,8.7 M 5.1,8.6 L 6.8,10.3 L 9.7,6.9 M 11.8,2.4 L 11.8,6.6 M 9.7,4.5 L 13.9,4.5",
            1.45),
        PaperIconGlyph.TopNewNote => new GlyphSpec(
            "M 8.3,3.5 L 4.2,3.5 C 3.54,3.5 3.0,4.04 3.0,4.7 L 3.0,11.8 C 3.0,12.46 3.54,13.0 4.2,13.0 L 10.6,13.0 C 11.26,13.0 11.8,12.46 11.8,11.8 L 11.8,8.7 M 5.4,8.0 L 9.2,8.0 M 5.4,10.4 L 8.2,10.4 M 11.8,2.4 L 11.8,6.6 M 9.7,4.5 L 13.9,4.5",
            1.45),
        PaperIconGlyph.LinkTargetOff => new GlyphSpec(
            "M 8,3.3 A 4.7,4.7 0 1 1 7.99,3.3 M 8,1.5 L 8,3.2 M 8,12.8 L 8,14.5 M 1.5,8 L 3.2,8 M 12.8,8 L 14.5,8",
            1.45),
        PaperIconGlyph.LinkTargetOn => new GlyphSpec(
            "M 8,3.3 A 4.7,4.7 0 1 1 7.99,3.3 M 8,6.5 A 1.5,1.5 0 1 1 7.99,6.5 M 8,1.5 L 8,3.2 M 8,12.8 L 8,14.5 M 1.5,8 L 3.2,8 M 12.8,8 L 14.5,8",
            1.5),
        PaperIconGlyph.ExternalOpen => new GlyphSpec(
            "M 9.3,3.0 L 13.0,3.0 L 13.0,6.7 M 12.8,3.2 L 7.5,8.5 M 11.2,9.3 L 11.2,12.2 C 11.2,12.64 10.84,13.0 10.4,13.0 L 3.8,13.0 C 3.36,13.0 3.0,12.64 3.0,12.2 L 3.0,5.6 C 3.0,5.16 3.36,4.8 3.8,4.8 L 6.7,4.8",
            1.45),
        PaperIconGlyph.PinOutline => new GlyphSpec(
            "M 5.4,3.0 L 10.6,3.0 L 9.8,7.1 L 11.7,9.0 L 4.3,9.0 L 6.2,7.1 Z M 8.0,9.0 L 8.0,13.5",
            1.45),
        PaperIconGlyph.PinFilled => new GlyphSpec(
            "M 5.4,3.0 L 10.6,3.0 L 9.8,7.1 L 11.7,9.0 L 4.3,9.0 L 6.2,7.1 Z M 8.0,9.0 L 8.0,13.5",
            1.45,
            FillClosed: true),
        PaperIconGlyph.CollapseMinus => new GlyphSpec(
            "M 3.7,8.0 L 12.3,8.0",
            1.6),
        PaperIconGlyph.CloseCross => new GlyphSpec(
            "M 4.4,4.4 L 11.6,11.6 M 11.6,4.4 L 4.4,11.6",
            1.55),
        PaperIconGlyph.Plus => new GlyphSpec(
            "M 8.0,3.5 L 8.0,12.5 M 3.5,8.0 L 12.5,8.0",
            1.55),
        PaperIconGlyph.Trash => new GlyphSpec(
            "M 3.4,4.8 L 12.6,4.8 M 6.2,4.8 L 6.2,3.4 C 6.2,3.05 6.45,2.8 6.8,2.8 L 9.2,2.8 C 9.55,2.8 9.8,3.05 9.8,3.4 L 9.8,4.8 M 4.7,4.8 L 5.25,12.5 C 5.29,12.95 5.65,13.3 6.1,13.3 L 9.9,13.3 C 10.35,13.3 10.71,12.95 10.75,12.5 L 11.3,4.8 M 6.9,7.3 L 6.9,10.9 M 9.1,7.3 L 9.1,10.9",
            1.4),
        PaperIconGlyph.LinkChain => new GlyphSpec(
            "M 6.5,9.5 L 9.5,6.5 M 5.8,7.2 L 4.4,8.6 C 3.3,9.7 3.3,11.5 4.4,12.6 C 5.5,13.7 7.3,13.7 8.4,12.6 L 9.8,11.2 M 10.2,8.8 L 11.6,7.4 C 12.7,6.3 12.7,4.5 11.6,3.4 C 10.5,2.3 8.7,2.3 7.6,3.4 L 6.2,4.8",
            1.45),
        PaperIconGlyph.FolderLink => new GlyphSpec(
            "M 2.6,5.0 C 2.6,4.45 3.05,4.0 3.6,4.0 L 6.4,4.0 L 7.7,5.4 L 12.4,5.4 C 12.95,5.4 13.4,5.85 13.4,6.4 L 13.4,11.8 C 13.4,12.35 12.95,12.8 12.4,12.8 L 3.6,12.8 C 3.05,12.8 2.6,12.35 2.6,11.8 Z",
            1.45),
        PaperIconGlyph.SearchMagnifier => new GlyphSpec(
            "M 7.2,3.3 A 3.9,3.9 0 1 1 7.19,3.3 M 10.1,10.1 L 13.1,13.1",
            1.5),
        PaperIconGlyph.ChevronUp => new GlyphSpec(
            "M 4.3,10.0 L 8.0,6.2 L 11.7,10.0",
            1.6),
        PaperIconGlyph.ChevronDown => new GlyphSpec(
            "M 4.3,6.2 L 8.0,10.0 L 11.7,6.2",
            1.6),
        PaperIconGlyph.ChevronLeft => new GlyphSpec(
            "M 9.8,4.3 L 6.0,8.0 L 9.8,11.7",
            1.65),
        PaperIconGlyph.ChevronRight => new GlyphSpec(
            "M 6.2,4.3 L 10.0,8.0 L 6.2,11.7",
            1.65),
        PaperIconGlyph.DragGrip => new GlyphSpec(
            "M 6.0,4.2 L 6.05,4.2 M 10.0,4.2 L 10.05,4.2 M 6.0,8.0 L 6.05,8.0 M 10.0,8.0 L 10.05,8.0 M 6.0,11.8 L 6.05,11.8 M 10.0,11.8 L 10.05,11.8",
            2.1),
        PaperIconGlyph.Checkmark => new GlyphSpec(
            "M 3.5,8.3 L 6.6,11.4 L 12.6,4.8",
            1.8),
        _ => new GlyphSpec("M 4,8 L 12,8", 1.5)
    };
}
