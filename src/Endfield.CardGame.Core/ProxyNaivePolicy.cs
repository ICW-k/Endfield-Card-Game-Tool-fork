// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;

namespace Endfield.CardGame.Core;

// Deliberately weak deterministic proxy used by the asymmetric partner test bed
// (PLAN_WEAK_PARTNER.md v2). It knows to finish the hand when a single move
// empties the hand, but otherwise follows a simple "lowest High first" rule
// and never coordinates with the partner. Not exposed in product UI.
public sealed class ProxyNaivePolicy : ILocalPolicy
{
    public string Name => "Proxy-Naive";

    public Move Choose(Position p, Move[] moves, CancellationToken cancel, TimeSpan? budget = null)
    {
        cancel.ThrowIfCancellationRequested();
        if (moves.Length == 1) return moves[0];
        // Whole-hand finish first (a legal single move that empties the hand).
        foreach (var m in moves)
            if (!m.Cards.Empty && m.Cards == p.Hand)
                return m;

        var nonPass = moves.Where(m => !m.Cards.Empty).ToArray();
        if (nonPass.Length == 0) return moves[0];

        // Avoid bombs/rockets unless they are the only non-pass options.
        var plain = nonPass.Where(m => !SimTable.IsBomb(m.Cards)).ToArray();
        var pool = plain.Length > 0 ? plain : nonPass;
        Move best = pool[0];
        for (int i = 1; i < pool.Length; i++)
            if (Compare(pool[i], best) < 0)
                best = pool[i];
        return best;
    }

    // (High asc, Count desc, rank-count vector v0..v14 asc lexicographic).
    private static int Compare(Move a, Move b)
    {
        int c = a.High.CompareTo(b.High);
        if (c != 0) return c;
        c = b.Cards.Count.CompareTo(a.Cards.Count);
        if (c != 0) return c;
        for (int r = 0; r < 15; r++)
        {
            c = a.Cards[r].CompareTo(b.Cards[r]);
            if (c != 0) return c;
        }
        return 0;
    }

    public void Dispose() { }
}
