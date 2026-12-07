namespace DivaScanner.WinForms;

/// <summary>
/// Who is asking for a row to be ticked. A tick means "this mod gives up this number", so it
/// matters whether the user pointed at that mod's own row or a command picked the row for them.
/// </summary>
internal enum TickSource
{
    /// <summary>The user clicked this mod's own row, or pressed Space with it selected.</summary>
    ByHand,
    /// <summary>
    /// A command chose the row: select all, invert, smart select, "move every other mod", or the
    /// box on a whole conflict under the by-ID arrangement.
    /// </summary>
    ByCommand
}

/// <summary>Whether a row may be ticked, and where it may not, why.</summary>
internal enum TickGate
{
    Free,
    /// <summary>The base game never gives up a number.</summary>
    BaseGame,
    /// <summary>The clash is held back until the review window settles it.</summary>
    AwaitingReview,
    /// <summary>
    /// The user set the clash aside with 忽略此冲突 or 忽略此Mod. Nothing ticks it, by hand or by
    /// command, shown or not, until it is brought back with 取消忽略.
    /// </summary>
    Ignored,
    /// <summary>A protected mod keeps its number unless the user ticks its own row by hand.</summary>
    Protected,
    /// <summary>The filters or the search hide the row.</summary>
    Hidden
}

internal static class TickRules
{
    /// <summary>
    /// The one rule every way of ticking a row answers to. A row that is not on screen cannot be
    /// ticked by anything, nor can one the user ignored even when 显示忽略项 shows it; a protected
    /// mod can be ticked only by hand.
    /// </summary>
    public static TickGate GateFor(bool isBaseGame, bool awaitingReview, bool ignored, bool isProtected,
                                   bool visible, TickSource source) =>
        isBaseGame ? TickGate.BaseGame
        : awaitingReview ? TickGate.AwaitingReview
        : ignored ? TickGate.Ignored
        : isProtected && source == TickSource.ByCommand ? TickGate.Protected
        : !visible ? TickGate.Hidden
        : TickGate.Free;
}

/// <summary>
/// The ticked rows. The set is private and <see cref="Add"/> is the only way into it, so no way
/// of ticking a row can leave the gate out: it has to say who is asking, and the gate answers.
///
/// It used to be a bare HashSet on the window with a helper beside it. Six places added to it,
/// each deciding for itself which rows it was allowed to touch, and each time one of them was
/// corrected the others kept their own copy of the mistake -- a single click honoured the
/// filters while Space on several rows did not; select-all left protected mods alone while
/// "move every other mod" ticked them.
/// </summary>
internal sealed class TickBoard
{
    private readonly HashSet<(string ModName, DbIdType Type, int Id)> _keys = new();
    private readonly Func<(string ModName, DbIdType Type, int Id), TickSource, TickGate> _gate;

    public TickBoard(Func<(string ModName, DbIdType Type, int Id), TickSource, TickGate> gate) => _gate = gate;

    public IReadOnlyCollection<(string ModName, DbIdType Type, int Id)> Keys => _keys;
    public int Count => _keys.Count;
    public bool Contains((string ModName, DbIdType Type, int Id) key) => _keys.Contains(key);

    public TickGate GateFor((string ModName, DbIdType Type, int Id) key, TickSource source) => _gate(key, source);

    /// <summary>Tick one row if the gate lets this asker tick it. False when refused or already ticked.</summary>
    public bool Add((string ModName, DbIdType Type, int Id) key, TickSource source) =>
        _gate(key, source) == TickGate.Free && _keys.Add(key);

    /// <summary>Unticking is never refused: a tick that should not be there must be removable.</summary>
    public bool Remove((string ModName, DbIdType Type, int Id) key) => _keys.Remove(key);

    public int RemoveWhere(Predicate<(string ModName, DbIdType Type, int Id)> match) => _keys.RemoveWhere(match);

    public void Clear() => _keys.Clear();

    /// <summary>
    /// What a click on a row's box means. <paramref name="all"/> is every row the box stands for,
    /// <paramref name="toTick"/> the ones a tick would pick. Anything ticked among the first means
    /// the click clears them; nothing ticked means it ticks the second. Filling a part-ticked box
    /// first, the way a file explorer does, made "untick this" cost two clicks of which the first
    /// selected more.
    /// </summary>
    /// <returns>How many rows changed, and whether the click cleared rather than ticked.</returns>
    public (int Changed, bool Cleared) Click(
        IReadOnlyCollection<(string ModName, DbIdType Type, int Id)> all,
        IReadOnlyCollection<(string ModName, DbIdType Type, int Id)> toTick, TickSource source)
    {
        var clear = all.Any(_keys.Contains);
        return (Set(clear ? all : toTick, !clear, source), clear);
    }

    /// <summary>Put these rows in one state, for several selected rows changed together.</summary>
    public int Set(IReadOnlyCollection<(string ModName, DbIdType Type, int Id)> rows, bool ticked, TickSource source)
    {
        int changed = 0;
        foreach (var key in rows)
            if (ticked ? Add(key, source) : _keys.Remove(key)) changed++;
        return changed;
    }
}
