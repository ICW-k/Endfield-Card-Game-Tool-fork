// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;

namespace Endfield.CardGame.Core;

// Fast structural estimates used for candidate generation, search fallback and
// readable move explanations. These are not a replacement for the neural models.
public static class HandEvaluator
{
    // Greedy lower-bound-ish estimate of how many turns a hand needs to shed.
    public static int EstimateTurns(Cards hand)
    {
        var c = new int[15];
        for (int r = 0; r < 15; r++) c[r] = hand[r];
        int turns = 0;
        if (c[Cards.Small] > 0 && c[Cards.Big] > 0) { c[Cards.Small]--; c[Cards.Big]--; turns++; }
        for (int r = 0; r < 13; r++) if (c[r] == 4) { c[r] = 0; turns++; }

        // Pair chains (>=3 pairs), only ranks 3..A.
        while (true)
        {
            int bestStart = -1, bestLen = 0;
            for (int s = 0; s <= 11;)
            {
                if (c[s] < 2) { s++; continue; }
                int e = s;
                while (e <= 11 && c[e] >= 2) e++;
                if (e - s >= 3 && e - s > bestLen) { bestLen = e - s; bestStart = s; }
                s = e;
            }
            if (bestLen == 0) break;
            for (int r = bestStart; r < bestStart + bestLen; r++) c[r] -= 2;
            turns++;
        }
        // Straights (>=5 singles), only ranks 3..A.
        while (true)
        {
            int bestStart = -1, bestLen = 0;
            for (int s = 0; s <= 11;)
            {
                if (c[s] < 1) { s++; continue; }
                int e = s;
                while (e <= 11 && c[e] >= 1) e++;
                if (e - s >= 5 && e - s > bestLen) { bestLen = e - s; bestStart = s; }
                s = e;
            }
            if (bestLen == 0) break;
            for (int r = bestStart; r < bestStart + bestLen; r++) c[r] -= 1;
            turns++;
        }
        // Triples absorb singles / pairs first.
        for (int r = 0; r < 13; r++)
        {
            if (c[r] < 3) continue;
            c[r] -= 3;
            turns++;
            bool kicked = false;
            for (int k = 0; k < 13 && !kicked; k++)
                if (c[k] == 1) { c[k] = 0; kicked = true; }
            if (!kicked)
                for (int k = 0; k < 13; k++)
                    if (c[k] >= 2 && k != r) { c[k] -= 2; kicked = true; break; }
        }
        for (int r = 0; r < 13; r++)
        {
            if (c[r] >= 2) { c[r] -= 2; turns++; }
            turns += c[r];
        }
        turns += c[Cards.Small] + c[Cards.Big];
        return turns;
    }

    public static int ControlCards(Cards hand)
    {
        int n = 0;
        if (hand[Cards.Small] + hand[Cards.Big] > 0) n += hand[Cards.Small] + hand[Cards.Big];
        if (hand[12] > 0) n++;
        if (hand[11] > 0) n++;
        for (int r = 0; r < 13; r++) if (hand[r] == 4) n++;
        return n;
    }

    public static int BombCount(Cards hand)
    {
        int n = 0;
        for (int r = 0; r < 13; r++) if (hand[r] == 4) n++;
        if (hand[Cards.Small] == 1 && hand[Cards.Big] == 1) n++;
        return n;
    }
}

// Deterministic, transparent policy. Used only to propose candidates and as an
// emergency fallback if neural models cannot be loaded.
public sealed class HeuristicPolicy : ILocalPolicy
{
    public string Name => "Heuristic";

    public Move Choose(Position p, Move[] moves, CancellationToken cancel, TimeSpan? budget = null)
    {
        cancel.ThrowIfCancellationRequested();
        if (moves.Length == 1) return moves[0];
        bool leading = p.Target.Length == 0 || p.Leader == null;
        bool partnerAhead = !leading && p.Landlord != Seat.Self && p.Leader != p.Landlord;
        Seat? leader = p.Leader;
        Move? target = leading ? null : p.Target[0];
        double bestScore = double.NegativeInfinity;
        Move best = moves[0];
        int oppositeMin = Enum.GetValues<Seat>().Where(s => s != Seat.Self && (p.Landlord == Seat.Self || s == p.Landlord))
            .Select(s => p.Counts.Get(s)).DefaultIfEmpty(20).Min();
        for (int i = 0; i < moves.Length; i++)
        {
            var m = moves[i];
            double s;
            if (m.Cards.Empty)
            {
                s = leading ? -1000 : (partnerAhead ? 12 : -2 - oppositeMin * 0.15);
            }
            else if (m.Cards == p.Hand)
            {
                s = 1000;
            }
            else
            {
                var after = p.Hand - m.Cards;
                int turnsBefore = HandEvaluator.EstimateTurns(p.Hand);
                int turnsAfter = HandEvaluator.EstimateTurns(after);
                s = (turnsBefore - turnsAfter) * 12 - after.Count * 0.18 - m.High * 0.35;
                if (m.Kind is Kind.Bomb or Kind.Rocket)
                    s -= oppositeMin <= 2 ? 0.5 : 9 + m.Cards.Count;
                if (leading)
                {
                    s += m.Cards.Count * 0.45 - m.High * 0.22;
                    if (m.Kind == Kind.Single && m.High >= 12 && after.Count > 2) s -= 2.2;
                    if (m.Kind == Kind.Pair && m.High >= 12 && after.Count > 2) s -= 1.2;
                }
                else
                {
                    s -= m.High * 0.55;
                    // Breaking a bomb/rocket to follow is usually bad.
                    if (SimTable.IsBomb(m.Cards) is false && HandEvaluator.BombCount(p.Hand) > HandEvaluator.BombCount(after)
                        && m.Kind != Kind.FourSingles && m.Kind != Kind.FourPairs)
                        s -= 7;
                    if (partnerAhead)
                    {
                        if (oppositeMin <= 2) s += 3; // landlord is close: help suppress
                        else s += 2.5 - m.High * 0.55;
                        if (p.Counts.Get(leader!.Value) <= p.Counts.Get(p.Leader!.Value.Next()) && m.High >= 11) s -= 2;
                    }
                    else if (oppositeMin <= 2) s += 6 + p.Target[0].High * 0.4;
                    else if (p.Counts.Get(p.Leader ?? Seat.Self) <= 2) s += 2;
                }
            }
            if (s > bestScore) { bestScore = s; best = m; }
        }
        return best;
    }

    public void Dispose() { }
}
