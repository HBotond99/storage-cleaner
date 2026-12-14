using System.Numerics;
using Microsoft.Graphics.Canvas;
using Microsoft.Graphics.Canvas.Text;
using Microsoft.Graphics.Canvas.UI.Xaml;
using Microsoft.UI;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using StorageCleaner.Core.Scanning;
using StorageCleaner.Core.Treemap;
using StorageCleaner.Core.Util;
using Windows.Foundation;
using Windows.System;
using Windows.UI;

namespace StorageCleaner.App.Controls;

public sealed class TileEventArgs(TreemapTile? tile, Point position, bool control) : EventArgs
{
    public TreemapTile? Tile { get; } = tile;
    public Point Position { get; } = position;
    public bool Control { get; } = control;
}

/// <summary>
/// Draws a <see cref="TreemapResult"/> with Win2D. All tiles are rendered once into an off-screen image; hover and
/// selection only redraw outlines on top of it, so pointer movement stays cheap even with tens of thousands of tiles.
/// </summary>
public sealed partial class TreemapCanvas : UserControl
{
    private static readonly Color BackColor = Color.FromArgb(255, 28, 28, 28);
    private static readonly Color HeaderText = Color.FromArgb(255, 235, 235, 235);
    private static readonly Color TileText = Color.FromArgb(235, 20, 20, 20);
    private static readonly Color SmallItemsColor = Color.FromArgb(255, 92, 92, 92);
    private static readonly Color HoverColor = Colors.White;

    private readonly CanvasControl _canvas;
    private CanvasRenderTarget? _base;
    private bool _baseDirty = true;
    private TreemapResult? _result;
    private TreemapTile? _hover;
    private IReadOnlyCollection<FsNode> _selected = [];

    public TreemapCanvas()
    {
        _canvas = new CanvasControl { ClearColor = BackColor };
        _canvas.Draw += OnDraw;
        _canvas.CreateResources += (_, _) => _baseDirty = true;
        Content = _canvas;
        Background = new Microsoft.UI.Xaml.Media.SolidColorBrush(BackColor);
        IsTabStop = true;
        UseSystemFocusVisuals = true;

        PointerMoved += OnPointerMoved;
        PointerExited += (_, _) => SetHover(null);
        Tapped += (_, e) => TileClicked?.Invoke(this, Args(e.GetPosition(this)));
        DoubleTapped += (_, e) => TileDoubleClicked?.Invoke(this, Args(e.GetPosition(this)));
        RightTapped += (_, e) => TileRightClicked?.Invoke(this, Args(e.GetPosition(this)));
        // The page is cached and reused, so the Win2D canvas must survive being unloaded: only drop the cached
        // image (it is rebuilt on the next draw) instead of calling RemoveFromVisualTree.
        Unloaded += (_, _) => { _base?.Dispose(); _base = null; };
        Loaded += (_, _) => { _baseDirty = true; _canvas.Invalidate(); };
    }

    public event EventHandler<TileEventArgs>? HoverChanged;
    public event EventHandler<TileEventArgs>? TileClicked;
    public event EventHandler<TileEventArgs>? TileDoubleClicked;
    public event EventHandler<TileEventArgs>? TileRightClicked;

    public TreemapResult? Result
    {
        get => _result;
        set
        {
            _result = value;
            _hover = null;
            _baseDirty = true;
            _canvas.Invalidate();
        }
    }

    public IReadOnlyCollection<FsNode> Selected
    {
        get => _selected;
        set
        {
            _selected = value;
            _canvas.Invalidate();
        }
    }

    public TreemapTile? Hover => _hover;

    protected override Microsoft.UI.Xaml.Automation.Peers.AutomationPeer OnCreateAutomationPeer() => new TreemapAutomationPeer(this);

    internal void RaiseTileClicked(TreemapTile tile, bool control) =>
        TileClicked?.Invoke(this, new TileEventArgs(tile, new Point(tile.Rect.X + 1, tile.Rect.Y + 1), control));

    internal void RaiseTileDoubleClicked(TreemapTile tile) =>
        TileDoubleClicked?.Invoke(this, new TileEventArgs(tile, new Point(tile.Rect.X + 1, tile.Rect.Y + 1), false));

    private TileEventArgs Args(Point p)
    {
        bool ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(Windows.UI.Core.CoreVirtualKeyStates.Down);
        return new TileEventArgs(_result?.HitTest(p.X, p.Y), p, ctrl);
    }

    private void OnPointerMoved(object sender, PointerRoutedEventArgs e)
    {
        var p = e.GetCurrentPoint(this).Position;
        SetHover(_result?.HitTest(p.X, p.Y), p);
    }

    private void SetHover(TreemapTile? tile, Point p = default)
    {
        if (ReferenceEquals(tile, _hover)) return;
        _hover = tile;
        _canvas.Invalidate();
        HoverChanged?.Invoke(this, new TileEventArgs(tile, p, false));
    }

    // ---- Drawing ----------------------------------------------------------------------------

    private void OnDraw(CanvasControl sender, CanvasDrawEventArgs args)
    {
        var ds = args.DrawingSession;
        if (_result is null) return;

        float w = (float)sender.Size.Width, h = (float)sender.Size.Height;
        if (w < 1 || h < 1) return;
        if (_baseDirty || _base is null || Math.Abs(_base.Size.Width - w) > 0.5 || Math.Abs(_base.Size.Height - h) > 0.5)
        {
            _base?.Dispose();
            _base = new CanvasRenderTarget(sender, w, h);
            using (var bds = _base.CreateDrawingSession())
            {
                bds.Clear(BackColor);
                DrawTiles(bds, _result);
            }
            _baseDirty = false;
        }
        ds.DrawImage(_base);

        // Selection: thick accent outline; hover: thin white outline.
        var accent = (Color)Application.Current.Resources["SystemAccentColorLight2"];
        foreach (var node in _selected)
            if (_result.Find(node) is { } t)
                ds.DrawRectangle(R(t.Rect, 1.5f), accent, 3f);
        if (_hover is { } hv && !ReferenceEquals(hv, _result.Root))
            ds.DrawRectangle(R(hv.Rect, 0.5f), HoverColor, 1.5f);
    }

    private static void DrawTiles(CanvasDrawingSession ds, TreemapResult result)
    {
        using var headerFormat = new CanvasTextFormat
        {
            FontFamily = "Segoe UI Variable Text", FontSize = 11, WordWrapping = CanvasWordWrapping.NoWrap,
            TrimmingGranularity = CanvasTextTrimmingGranularity.Character, TrimmingSign = CanvasTrimmingSign.Ellipsis,
            VerticalAlignment = CanvasVerticalAlignment.Center,
        };
        using var tileFormat = new CanvasTextFormat
        {
            FontFamily = "Segoe UI Variable Text", FontSize = 11, WordWrapping = CanvasWordWrapping.NoWrap,
            TrimmingGranularity = CanvasTextTrimmingGranularity.Character, TrimmingSign = CanvasTrimmingSign.Ellipsis,
        };

        foreach (var t in result.Tiles())
        {
            var r = R(t.Rect);
            switch (t.Kind)
            {
                case TileKind.Folder:
                    if (t.Depth == 0) break;
                    ds.FillRectangle(r, FolderFrame(t.Depth));
                    if (t.Header is { } hdr && t.Node is { } fn)
                        DrawText(ds, $"{fn.Name}  ·  {ByteSize.Format(fn.SizeOnDisk)}", R(hdr), headerFormat, HeaderText, 4);
                    break;
                case TileKind.SmallItems:
                    Cushion(ds, r, SmallItemsColor);
                    if (r.Width > 90 && r.Height > 30)
                        DrawText(ds, $"{t.SmallItemCount:N0} smaller items", new Rect(r.X, r.Y + 2, r.Width, 16), tileFormat, HeaderText, 4);
                    break;
                default:
                    var color = t.Kind == TileKind.CollapsedFolder
                        ? Dim(CategoryPalette.ColorOf(FileCategory.Folder), 0.7f)
                        : CategoryPalette.ColorOf(FileCategories.Of(t.Node!));
                    Cushion(ds, r, color);
                    if (r.Width > 64 && r.Height > 30 && t.Node is { } n)
                    {
                        DrawText(ds, n.Name, new Rect(r.X, r.Y + 2, r.Width, 15), tileFormat, TileText, 4);
                        DrawText(ds, ByteSize.Format(n.SizeOnDisk), new Rect(r.X, r.Y + 16, r.Width, 15), tileFormat, TileText, 4);
                    }
                    break;
            }
        }
    }

    /// <summary>Flat fill with a light top/left and dark bottom/right edge: reads as a raised cushion at any size.</summary>
    private static void Cushion(CanvasDrawingSession ds, Rect r, Color c)
    {
        ds.FillRectangle(r, c);
        if (r.Width < 3 || r.Height < 3)
            return;
        var light = Color.FromArgb(70, 255, 255, 255);
        var dark = Color.FromArgb(110, 0, 0, 0);
        float x0 = (float)r.X, y0 = (float)r.Y, x1 = (float)(r.X + r.Width), y1 = (float)(r.Y + r.Height);
        ds.DrawLine(x0 + 0.5f, y0 + 0.5f, x1 - 0.5f, y0 + 0.5f, light);
        ds.DrawLine(x0 + 0.5f, y0 + 0.5f, x0 + 0.5f, y1 - 0.5f, light);
        ds.DrawLine(x0 + 0.5f, y1 - 0.5f, x1 - 0.5f, y1 - 0.5f, dark);
        ds.DrawLine(x1 - 0.5f, y0 + 0.5f, x1 - 0.5f, y1 - 0.5f, dark);
    }

    private static void DrawText(CanvasDrawingSession ds, string text, Rect r, CanvasTextFormat format, Color color, float inset)
    {
        float width = (float)r.Width - 2 * inset;
        if (width < 12) return;
        using var layout = new CanvasTextLayout(ds, text, format, width, (float)r.Height);
        ds.DrawTextLayout(layout, new Vector2((float)r.X + inset, (float)r.Y), color);
    }

    private static Color FolderFrame(int depth)
    {
        byte v = (byte)Math.Min(78, 44 + depth * 6);
        return Color.FromArgb(255, v, v, v);
    }

    private static Color Dim(Color c, float f) =>
        Color.FromArgb(255, (byte)(c.R * f), (byte)(c.G * f), (byte)(c.B * f));

    private static Rect R(RectD r, float inset = 0) =>
        new(r.X + inset, r.Y + inset, Math.Max(0, r.Width - 2 * inset), Math.Max(0, r.Height - 2 * inset));
}
