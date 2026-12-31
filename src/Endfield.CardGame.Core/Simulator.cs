// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;
using static Endfield.CardGame.UiText;

namespace Endfield.CardGame.Core;

// Lightweight mutable table used by determinized rollouts. Seats keep their
// original meaning, so a sampled world can be viewed from any seat.
public sealed class SimTable
{
    public static readonly VersionKey Version = new(Guid.Empty, 0);
    public Seat Landlord { get; init; }
    public Cards Bottom { get; init; }
    public Cards[] Initial { get; } = new Cards[3];
    public Cards[] Hands { get; } = new Cards[3];
    public int[] Counts { get; } = new int[3];
    public Seat Active { get; set; }
    public Seat? Leader { get; set; }
    public Move[] Targets { get; set; } = [];
    public int Passes { get; set; }
    public List<Turn> History { get; set; } = [];
    public int Bombs { get; set; }
    public Seat? Winner { get; set; }

    public static bool IsBomb(Cards c) =>
        c.Count == 4 && c[c.Highest] == 4 || c.Count == 2 && c[Cards.Small] == 1 && c[Cards.Big] == 1;

    public static int BombCount(IEnumerable<Turn> history)
    {
        int n = 0;
        foreach (var t in history) if (IsBomb(t.Cards)) n++;
        return n;
    }

    // Build a table from the protagonist's view and a full assignment of hands.
    public static SimTable From(Position p, Cards[] currentHands)
    {
        if (!p.Full) throw new InvalidOperationException(Tr("需要完整牌局历史。", "Full history required."));
        var t = new SimTable { Landlord = p.Landlord, Bottom = p.Start.Bottom };
        var played = new Cards[3];
        foreach (var turn in p.History) played[(int)turn.Seat] += turn.Cards;
        for (int i = 0; i < 3; i++)
        {
            t.Hands[i] = currentHands[i];
            t.Counts[i] = currentHands[i].Count;
            t.Initial[i] = currentHands[i] + played[i];
        }
        if (t.Hands[(int)Seat.Self] != p.Hand) throw new InvalidOperationException("Protagonist hand mismatch");
        t.Active = p.Active;
        t.Leader = p.Leader;
        t.Targets = p.Target.ToArray();
        t.Passes = p.Passes;
        t.History = new List<Turn>(p.History);
        t.Bombs = BombCount(p.History);
        return t;
    }

    public SimTable Clone()
    {
        var t = new SimTable { Landlord = Landlord, Bottom = Bottom };
        Array.Copy(Initial, t.Initial, 3);
        Array.Copy(Hands, t.Hands, 3);
        Array.Copy(Counts, t.Counts, 3);
        t.Active = Active;
        t.Leader = Leader;
        t.Targets = Targets;
        t.Passes = Passes;
        t.History = new List<Turn>(History);
        t.Bombs = Bombs;
        t.Winner = Winner;
        return t;
    }

    public Move[] LegalMoves() => Winner != null ? [] : Rules.Legal(Hands[(int)Active], Targets);

    public Position View(Seat view)
    {
        // Rotate every seat so that `view` becomes Self (the protagonist). The
        // policies (DouZero/HyperDou) read the position from Self's seat, so
        // keeping the old labels would pair the wrong hand with the wrong
        // landlord/active/counts/history. Seat order satisfies Next() == +1.
        static Seat Map(Seat seat, Seat origin) => (Seat)(((int)seat - (int)origin + 3) % 3);
        Seat m(Seat seat) => Map(seat, view);
        var landlord = m(Landlord);
        var counts = new CardCounts(Counts[(int)view], Counts[(int)view.Next()], Counts[(int)view.Previous()]);
        var history = History.Select(t => t with { Seat = m(t.Seat) }).ToArray();
        var start = new DealStart(landlord, Initial[(int)view], Bottom, DealStart.InitialCounts(landlord), landlord, null, true, 0);
        return new Position(Version, start, Hands[(int)view], counts,
            m(Active), Leader.HasValue ? m(Leader.Value) : null, Targets, Passes, history);
    }

    public void Apply(Move move)
    {
        if (Winner != null) return;
        var seat = Active;
        if (move.Cards.Empty)
        {
            if (Targets.Length == 0) throw new InvalidOperationException("Cannot pass when leading");
            Passes++;
            if (Passes == 2)
            {
                Targets = [];
                Leader = null;
                Passes = 0;
            }
        }
        else
        {
            if (Passes == 2 && Leader != null) throw new InvalidOperationException("Invalid table state");
            if (Targets.Length > 0 && !move.Beats(Targets[0])) throw new InvalidOperationException("Move does not beat target");
            Hands[(int)seat] -= move.Cards;
            Counts[(int)seat] -= move.Cards.Count;
            if (Counts[(int)seat] < 0) throw new InvalidOperationException("Negative hand count");
            Targets = [move];
            Leader = seat;
            Passes = 0;
            if (IsBomb(move.Cards)) Bombs++;
            if (Counts[(int)seat] == 0) Winner = seat;
        }
        Active = seat.Next();
        History.Add(new Turn(History.Count + 1, seat, move.Cards, Counts[(int)seat], TimeSpan.Zero, Evidence.Simulation, 0));
    }
}

public readonly record struct RolloutResult(Seat? Winner, int Bombs);

public static class Rollout
{
    // Plays a sampled world to the end with the supplied policy. Returns the winner.
    public static RolloutResult PlayOut(SimTable table, ILocalPolicy policy, CancellationToken cancel)
    {
        while (table.Winner == null)
        {
            cancel.ThrowIfCancellationRequested();
            var moves = table.LegalMoves();
            Move move;
            if (moves.Length == 0) throw new InvalidOperationException("No legal move in rollout");
            if (moves.Length == 1) move = moves[0];
            else
            {
                var view = table.ToPositionForRollout(table.Active);
                move = policy.Choose(view, moves, cancel);
            }
            table.Apply(move);
        }
        return new RolloutResult(table.Winner, table.Bombs);
    }
}

public static class SimTableExtensions
{
    // Rollout policies never need a valid protagonist hand, so every seat can
    // reuse the cheap SimTable.View construction.
    public static Position ToPositionForRollout(this SimTable table, Seat active) => table.View(active);
}

// Known-partner world construction (PLAN_ASSIST_KNOWN_PHASE2.md §2.1).
// Given the protagonist's complete history and the partner's exact remaining
// hand (farmer view only), the whole world is determined: the landlord holds
// the rest of the unseen cards. No shuffle and no opponent weighting.
public static class KnownHands
{
    public static Seat PartnerSeat(Seat landlord) => landlord == Seat.Left ? Seat.Right : Seat.Left;

    public static bool TryBuild(Position p, Cards knownPartner, out Cards[] hands, out string error)
    {
        hands = [];
        error = "";
        if (p.Landlord == Seat.Self) { error = "not-farmer"; return false; }
        if (!p.Full || p.Outside is not { } outside) { error = "partial-history"; return false; }
        var partnerSeat = PartnerSeat(p.Landlord);
        if (knownPartner.Count != p.Counts.Get(partnerSeat)) { error = "count-mismatch"; return false; }
        if (!outside.Contains(knownPartner)) { error = "outside-conflict"; return false; }
        var lordPlayed = default(Cards);
        foreach (var t in p.History) if (t.Seat == p.Landlord) lordPlayed += t.Cards;
        // Bonus cards the landlord has not played yet are guaranteed to sit in the
        // landlord's hand (rank-wise). The partner may hold other copies of the same
        // rank, so the invariant is that the reconstructed landlord hand still
        // contains every forced bonus copy.
        var forced = default(Cards);
        for (int r = 0; r < 15; r++)
            forced += Cards.Of(r, Math.Max(0, p.Start.Bottom[r] - lordPlayed[r]));
        var landlordHand = outside - knownPartner;
        if (!outside.Contains(forced) || !landlordHand.Contains(forced)) { error = "bottom-conflict"; return false; }
        if (landlordHand.Count != p.Counts.Get(p.Landlord)) { error = "count-mismatch"; return false; }
        var result = new Cards[3];
        result[(int)Seat.Self] = p.Hand;
        result[(int)partnerSeat] = knownPartner;
        result[(int)p.Landlord] = landlordHand;
        hands = result;
        return true;
    }
}

// Samples the opponents' hidden cards from the unseen pool, respecting the
// public bonus cards and each seat's remaining count. An optional soft opponent
// model tilts the sample toward hands that explain observed passes.
public static class Determinizer
{
    public static Cards[] Sample(Position p, Random rng, OpponentModel? model = null, int attempts = 1, Cards? knownPartner = null)
    {
        if (knownPartner is { } kp)
        {
            if (!KnownHands.TryBuild(p, kp, out var known, out var error))
                throw new InvalidOperationException("known partner hand invalid: " + error);
            return known;
        }
        if (!p.Full) throw new InvalidOperationException(Tr("需要完整牌局历史。", "Full history required."));
        var unseen = p.Outside ?? throw new InvalidOperationException("Missing unseen cards");
        var pool = new List<int>(unseen.Count);
        foreach (var r in unseen.Ranks()) pool.Add(r);
        if (pool.Count != p.Counts.Left + p.Counts.Right) throw new InvalidOperationException("Unseen card count mismatch");

        Seat? lordSeat = p.Landlord == Seat.Self ? null : p.Landlord;
        Seat? otherSeat = lordSeat switch { null => null, Seat.Left => Seat.Right, _ => Seat.Left };
        Cards forced = default;
        if (lordSeat is { } ls)
        {
            var lordPlayed = p.History.Where(t => t.Seat == ls).Aggregate(default(Cards), (a, t) => a + t.Cards);
            // Remaining bonus cards = bottom cards the landlord has not played yet.
            for (int r = 0; r < 15; r++)
                forced += Cards.Of(r, Math.Max(0, p.Start.Bottom[r] - lordPlayed[r]));
            if (!unseen.Contains(forced)) throw new InvalidOperationException("Bonus cards conflict with unseen pool");
            // Remove the forced bonus cards from the random pool.
            foreach (var r in forced.Ranks()) pool.Remove(r);
        }

        Cards[]? best = null;
        double bestWeight = double.NegativeInfinity;
        int tries = model == null ? 1 : Math.Max(1, attempts);
        for (int attempt = 0; attempt < tries; attempt++)
        {
            Shuffle(pool, rng);
            var hands = new Cards[3];
            hands[(int)Seat.Self] = p.Hand;
            int idx = 0;
            if (lordSeat is { } l)
            {
                int need = p.Counts.Get(l) - forced.Count;
                Cards lh = forced;
                for (int k = 0; k < need; k++) lh += Cards.Of(pool[idx++]);
                hands[(int)l] = lh;
                Cards oh = default;
                while (idx < pool.Count) oh += Cards.Of(pool[idx++]);
                hands[(int)otherSeat!.Value] = oh;
            }
            else
            {
                Cards lh = default, rh = default;
                for (int k = 0; k < p.Counts.Left; k++) lh += Cards.Of(pool[idx++]);
                while (idx < pool.Count) rh += Cards.Of(pool[idx++]);
                hands[(int)Seat.Left] = lh;
                hands[(int)Seat.Right] = rh;
            }
            if (hands[(int)Seat.Left].Count != p.Counts.Left || hands[(int)Seat.Right].Count != p.Counts.Right)
                throw new InvalidOperationException("Sampled hand count mismatch");
            if (model == null) return hands;
            double w = model.LogWeight(hands, p);
            if (w > bestWeight) { bestWeight = w; best = hands; }
        }
        return best!;
    }

    private static void Shuffle(List<int> pool, Random rng)
    {
        for (int i = pool.Count - 1; i > 0; i--)
        {
            int j = rng.Next(i + 1);
            (pool[i], pool[j]) = (pool[j], pool[i]);
        }
    }
}

// Soft opponent model: an opponent who passes while holding several legal
// ways to beat an opponent's move is less likely to hold such a hand. The
// likelihood is deliberately weak because passing is often strategic.
public sealed class OpponentModel
{
    public double PassPenalty { get; init; } = 0.35;
    public bool Enabled { get; init; } = true;

    public double LogWeight(Cards[] hands, Position p)
    {
        if (!Enabled || p.History.Length == 0) return 0;
        double log = 0;
        for (int i = 0; i < p.History.Length; i++)
        {
            var turn = p.History[i];
            if (!turn.Cards.Empty || turn.Seat == Seat.Self) continue;
            // Find the move this seat was answering.
            int j = i - 1;
            while (j >= 0 && p.History[j].Cards.Empty) j--;
            if (j < 0) continue;
            var target = p.History[j];
            if (target.Seat == turn.Seat) continue;
            bool passerIsFarmer = turn.Seat != p.Landlord;
            bool leaderIsPartner = passerIsFarmer && target.Seat != p.Landlord;
            if (leaderIsPartner) continue; // passing to partner is usually cooperative
            var patterns = Rules.Parse(target.Cards);
            if (patterns.Length == 0) continue;
            // Judge the pass against the hand this seat held at that moment:
            // the current remaining hand plus every card it played afterwards.
            var hand = hands[(int)turn.Seat];
            for (int k = i + 1; k < p.History.Length; k++)
                if (p.History[k].Seat == turn.Seat) hand += p.History[k].Cards;
            int beating = Rules.Legal(hand, patterns).Count(m => !m.Cards.Empty);
            if (beating > 0) log -= PassPenalty * Math.Log(1 + beating);
        }
        return log;
    }
}
