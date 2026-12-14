using Microsoft.UI.Xaml.Automation;
using Microsoft.UI.Xaml.Automation.Peers;
using Microsoft.UI.Xaml.Automation.Provider;
using StorageCleaner.Core.Treemap;
using StorageCleaner.Core.Util;
using Windows.Foundation;

namespace StorageCleaner.App.Controls;

/// <summary>
/// Exposes the treemap to screen readers and UI automation as a list of the tiles in the current view
/// (the zoomed folder's direct contents, largest first). Tiles can be selected, added to the selection,
/// and invoked (zoom into a folder), exactly like clicking, Ctrl+clicking and double-clicking.
/// </summary>
public sealed partial class TreemapAutomationPeer : FrameworkElementAutomationPeer, ISelectionProvider
{
    private readonly TreemapCanvas _owner;
    private readonly Dictionary<TreemapTile, TileAutomationPeer> _peers = new(ReferenceEqualityComparer.Instance);
    private TreemapResult? _peersFor;

    public TreemapAutomationPeer(TreemapCanvas owner) : base(owner) => _owner = owner;

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.List;
    protected override string GetClassNameCore() => nameof(TreemapCanvas);
    protected override object? GetPatternCore(PatternInterface pattern) =>
        pattern == PatternInterface.Selection ? this : base.GetPatternCore(pattern);

    protected override IList<AutomationPeer> GetChildrenCore()
    {
        var result = _owner.Result;
        if (!ReferenceEquals(result, _peersFor))
        {
            _peers.Clear();
            _peersFor = result;
        }
        if (result is null) return [];
        var list = new List<AutomationPeer>();
        foreach (var tile in result.Root.Children)
        {
            if (!_peers.TryGetValue(tile, out var peer)) _peers[tile] = peer = new TileAutomationPeer(this, tile);
            list.Add(peer);
        }
        return list;
    }

    internal TreemapCanvas Owner => _owner;

    /// <summary>Screen rectangle of a tile, from the canvas's own screen rectangle and the layout coordinates.</summary>
    internal Rect ScreenRect(RectD r)
    {
        var host = GetBoundingRectangle();
        double sx = _owner.ActualWidth > 0 ? host.Width / _owner.ActualWidth : 1;
        double sy = _owner.ActualHeight > 0 ? host.Height / _owner.ActualHeight : 1;
        return new Rect(host.X + r.X * sx, host.Y + r.Y * sy, r.Width * sx, r.Height * sy);
    }

    // ISelectionProvider
    public bool CanSelectMultiple => true;
    public bool IsSelectionRequired => false;
    public IRawElementProviderSimple[] GetSelection() =>
        _peers.Values.Where(p => p.IsSelected).Select(ProviderFromPeer).ToArray();
}

public sealed partial class TileAutomationPeer : AutomationPeer, ISelectionItemProvider, IInvokeProvider
{
    private readonly TreemapAutomationPeer _list;
    private readonly TreemapTile _tile;

    internal TileAutomationPeer(TreemapAutomationPeer list, TreemapTile tile)
    {
        _list = list;
        _tile = tile;
    }

    protected override AutomationControlType GetAutomationControlTypeCore() => AutomationControlType.ListItem;
    protected override string GetClassNameCore() => "TreemapTile";
    protected override bool IsContentElementCore() => true;
    protected override bool IsControlElementCore() => true;
    protected override bool IsEnabledCore() => true;
    protected override bool IsKeyboardFocusableCore() => false;
    protected override bool IsOffscreenCore() => false;
    protected override object NavigateCore(AutomationNavigationDirection direction) =>
        direction == AutomationNavigationDirection.Parent ? _list : base.NavigateCore(direction);
    protected override Rect GetBoundingRectangleCore() => _list.ScreenRect(_tile.Rect);

    protected override string GetNameCore() => _tile.Kind == TileKind.SmallItems
        ? $"{_tile.SmallItemCount:N0} smaller items"
        : _tile.Node?.Name ?? "";

    protected override string GetHelpTextCore() => _tile.Kind switch
    {
        TileKind.SmallItems => $"{ByteSize.Format(_tile.SmallItemBytes)} together",
        TileKind.File => $"File, {ByteSize.Format(_tile.Bytes)}",
        _ => $"Folder, {ByteSize.Format(_tile.Bytes)}",
    };

    protected override object? GetPatternCore(PatternInterface pattern) => pattern switch
    {
        PatternInterface.SelectionItem when _tile.Kind != TileKind.SmallItems => this,
        PatternInterface.Invoke when _tile.Kind != TileKind.File => this,
        _ => base.GetPatternCore(pattern),
    };

    // ISelectionItemProvider: the same as click / Ctrl+click.
    public bool IsSelected => _tile.Node is { } n && _list.Owner.Selected.Contains(n);
    public IRawElementProviderSimple SelectionContainer => ProviderFromPeer(_list);
    public void Select() => _list.Owner.RaiseTileClicked(_tile, control: false);
    public void AddToSelection() { if (!IsSelected) _list.Owner.RaiseTileClicked(_tile, control: true); }
    public void RemoveFromSelection() { if (IsSelected) _list.Owner.RaiseTileClicked(_tile, control: true); }

    // IInvokeProvider: the same as double-click (zoom into a folder or the small-items folder).
    public void Invoke() => _list.Owner.RaiseTileDoubleClicked(_tile);
}
