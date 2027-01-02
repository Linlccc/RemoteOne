namespace RemoteOne;

public enum PaneSide { Left, Right, Top, Bottom }

/// <summary>一块区域在整个画面里占的比例，0 到 1。</summary>
public readonly record struct PaneBox(double X, double Y, double Width, double Height);

/// <summary>分隔线。<paramref name="Area"/> 是它两边合起来的区域，拖动时按这个算比例。</summary>
public readonly record struct PaneDivider(Guid Id, bool IsVertical, PaneBox Area, double Ratio);

/// <summary>分屏的布局：一棵二叉树，叶子是内容，其余的是左右或上下两半。不可变。</summary>
public abstract record PaneLayout<T> where T : class
{
    const double MinRatio = 0.15;

    sealed record Leaf(T Item) : PaneLayout<T>;
    sealed record Split(Guid Id, bool IsVertical, double Ratio, PaneLayout<T> First, PaneLayout<T> Second) : PaneLayout<T>;

    public static PaneLayout<T> Of(T item) => new Leaf(item);

    public static PaneLayout<T> Join(bool isVertical, double ratio, PaneLayout<T> first, PaneLayout<T> second) =>
        new Split(Guid.NewGuid(), isVertical, Math.Clamp(ratio, MinRatio, 1 - MinRatio), first, second);

    /// <summary>从叶子开始一层层合起来。</summary>
    public TResult Fold<TResult>(Func<T, TResult> leaf, Func<bool, double, TResult, TResult, TResult> split) => this switch
    {
        Leaf one => leaf(one.Item),
        Split two => split(two.IsVertical, two.Ratio, two.First.Fold(leaf, split), two.Second.Fold(leaf, split)),
        _ => throw new InvalidOperationException(),
    };

    public List<T> Items => this switch
    {
        Leaf leaf => [leaf.Item],
        Split split => [.. split.First.Items, .. split.Second.Items],
        _ => [],
    };

    /// <summary>把 <paramref name="item"/> 放到 <paramref name="target"/> 的一边，两者平分原来的位置。</summary>
    public PaneLayout<T> Insert(T item, T target, PaneSide side) => this switch
    {
        Leaf leaf when leaf.Item == target => new Split(Guid.NewGuid(), side is PaneSide.Left or PaneSide.Right, 0.5,
            side is PaneSide.Left or PaneSide.Top ? Of(item) : leaf, side is PaneSide.Left or PaneSide.Top ? leaf : Of(item)),
        Split split => split with { First = split.First.Insert(item, target, side), Second = split.Second.Insert(item, target, side) },
        _ => this,
    };

    /// <summary>拿走一个，旁边的补上；一个不剩时返回 null。</summary>
    public PaneLayout<T>? Remove(T item) => this switch
    {
        Leaf leaf => leaf.Item == item ? null : this,
        Split split => (split.First.Remove(item), split.Second.Remove(item)) switch
        {
            (null, var rest) => rest,
            (var rest, null) => rest,
            (var first, var second) => split with { First = first, Second = second },
        },
        _ => this,
    };

    public PaneLayout<T> Resize(Guid divider, double ratio) => this is not Split split ? this
        : split.Id == divider ? split with { Ratio = Math.Clamp(ratio, MinRatio, 1 - MinRatio) }
        : split with { First = split.First.Resize(divider, ratio), Second = split.Second.Resize(divider, ratio) };

    public List<(T Item, PaneBox Box)> Boxes => [.. Walk(new(0, 0, 1, 1)).Where(p => p.Item is not null).Select(p => (p.Item!, p.Box))];

    public List<PaneDivider> Dividers => [.. Walk(new(0, 0, 1, 1)).Where(p => p.Divider is not null).Select(p => p.Divider!.Value)];

    IEnumerable<(T? Item, PaneBox Box, PaneDivider? Divider)> Walk(PaneBox box)
    {
        if (this is Leaf leaf) return [(leaf.Item, box, null)];
        var split = (Split)this;
        var (first, second) = split.IsVertical
            ? (box with { Width = box.Width * split.Ratio }, box with { X = box.X + box.Width * split.Ratio, Width = box.Width * (1 - split.Ratio) })
            : (box with { Height = box.Height * split.Ratio }, box with { Y = box.Y + box.Height * split.Ratio, Height = box.Height * (1 - split.Ratio) });
        return [.. split.First.Walk(first), .. split.Second.Walk(second), (null, box, new PaneDivider(split.Id, split.IsVertical, box, split.Ratio))];
    }

    /// <summary>指针离哪一边近就放在哪一边；在正中间时返回 null，表示不分屏。</summary>
    public static PaneSide? SideAt(double x, double y)
    {
        const double Edge = 0.35;
        (double Distance, PaneSide Side) nearest = new[] { (x, PaneSide.Left), (1 - x, PaneSide.Right), (y, PaneSide.Top), (1 - y, PaneSide.Bottom) }.MinBy(p => p.Item1);
        return nearest.Distance < Edge ? nearest.Side : null;
    }

    public static PaneBox Half(PaneBox box, PaneSide side) => side switch
    {
        PaneSide.Left => box with { Width = box.Width / 2 },
        PaneSide.Right => box with { X = box.X + box.Width / 2, Width = box.Width / 2 },
        PaneSide.Top => box with { Height = box.Height / 2 },
        _ => box with { Y = box.Y + box.Height / 2, Height = box.Height / 2 },
    };
}
