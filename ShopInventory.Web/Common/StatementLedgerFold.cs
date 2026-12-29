namespace ShopInventory.Web.Common;

/// <summary>
/// How a statement's ledger is cut: the entries drawn at its head, the middle folded into one line,
/// and the entries drawn at its tail.
/// </summary>
/// <param name="Head">Entries drawn before the fold, or all of them when nothing is folded.</param>
/// <param name="Folded">Entries the fold stands for. Zero when nothing is folded.</param>
/// <param name="Tail">Entries drawn after the fold.</param>
public readonly record struct StatementLedgerFold(int Head, int Folded, int Tail)
{
    /// <summary>Entries at the head before anybody presses Expand.</summary>
    public const int OpeningHead = 8;

    /// <summary>Entries always kept at the tail: what has just happened.</summary>
    public const int TailLength = 4;

    /// <summary>
    /// The fewest entries worth a fold. There is no point folding three rows into a row that says it
    /// folded three rows.
    /// </summary>
    public const int SmallestFold = 4;

    /// <param name="lines">How many entries the ledger has.</param>
    /// <param name="head">How many to draw before the fold; <see cref="int.MaxValue"/> for all.</param>
    public static StatementLedgerFold For(int lines, int head)
    {
        var shown = Math.Min(head, lines);
        var folded = lines - shown - TailLength;

        return folded >= SmallestFold
            ? new StatementLedgerFold(shown, folded, TailLength)
            : new StatementLedgerFold(lines, 0, 0);
    }
}
