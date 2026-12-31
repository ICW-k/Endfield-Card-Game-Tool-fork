// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;

namespace Endfield.CardGame.Core;

public sealed record PartnerLeadEvent(int TurnNumber, Kind Kind, int High, int Count);

public sealed record PartnerWatchResult(bool Farmer, int Count, PartnerLeadEvent[] Events, bool Triggered, bool Endgame)
{
    public static readonly PartnerWatchResult None = new(false, 0, [], false, false);
}

// Heuristic only: counts turns where the partner leads a small combination while
// the landlord sits right after them (so the landlord can take the lead cheaply).
// It never changes any decision; the UI only shows a hint.
public static class PartnerWatch
{
    // Rank index of 10 (3=0 ... 10=7). Small leads are capped at 10.
    private const int SmallHigh = 7;
    private const int TriggerCount = 2;
    private const int EndgameCards = 5;

    public static PartnerWatchResult Evaluate(Position p)
    {
        if (p.Landlord == Seat.Self) return PartnerWatchResult.None;
        var partner = p.Landlord == Seat.Left ? Seat.Right : Seat.Left;
        var partnerIsNextToLandlord = partner.Next() == p.Landlord;
        var events = new List<PartnerLeadEvent>();
        Seat? leader = null;
        int passes = 0;
        foreach (var turn in p.History)
        {
            if (turn.Cards.Empty)
            {
                if (leader == null) continue;
                if (++passes < 2) continue;
                leader = null;
                passes = 0;
                continue;
            }
            bool isLead = leader == null;
            leader = turn.Seat;
            passes = 0;
            if (!isLead || turn.Seat != partner || !partnerIsNextToLandlord) continue;
            var moves = Rules.Parse(turn.Cards);
            if (moves.Length == 0) continue;
            var m = moves[0];
            if (IsSmallLead(m)) events.Add(new(turn.Number, m.Kind, m.High, turn.Cards.Count));
        }
        bool endgame = p.Counts.Get(p.Landlord) <= EndgameCards;
        bool triggered = events.Count >= TriggerCount || events.Count >= 1 && endgame;
        return new(true, events.Count, [.. events], triggered, endgame);
    }

    private static bool IsSmallLead(Move m)
    {
        if (m.High > SmallHigh) return false;
        return m.Kind switch
        {
            Kind.Single or Kind.Pair or Kind.Triple => true,
            Kind.Straight => m.Length <= 5,
            Kind.Pairs => m.Length <= 3,
            _ => false
        };
    }
}
