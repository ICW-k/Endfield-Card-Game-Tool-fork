// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using static Endfield.CardGame.Core.Cards;

namespace Endfield.CardGame.Tests;

// PLAN_PARTIAL_CARRY.md: re-anchoring a full record to a partial one carries
// the old deal's cumulative statistics (cards played by each seat, bombs,
// turns) so the pure-play encoder keeps real aggregate inputs instead of
// restarting from the cut. The table target must be counted exactly once.
public sealed class PartialCarryTests
{
    private static readonly Cards FarmerHand = Parse("3445566778899TJQK");
    private static readonly Cards Bonus = Parse("AK2");

    [Fact]
    public void CarryAggregatesOldHistoryAndCountsTheTargetOnce()
    {
        var deal = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        void Play(Seat seat, string cards) => deal.Commit(seat, Parse(cards), TimeSpan.Zero, Evidence.Simulation);
        Play(Seat.Left, "3");
        Play(Seat.Right, "4");
        var p = deal.Current;
        Assert.Equal(Seat.Self, p.Active);
        Assert.Equal(Parse("4"), p.ToBeat);

        // The old record's latest play is the current target: it is removed from
        // the carried totals because Trace.RestoreTarget re-adds it.
        var carried = Tracker.Carry(p, new Play(Seat.Right, ["4"]))!;
        Assert.Equal(default(Cards), carried.Self);
        Assert.Equal(Parse("3"), carried.Left);
        Assert.Equal(default(Cards), carried.Right);
        Assert.Equal(0, carried.Bombs(Seat.Right));
        Assert.Equal(2, carried.Turns);

        // If the recorded latest play differs from the desk target and Right's
        // count dropped, it is a missed new play: nothing is removed, RestoreTarget
        // adds the target on top, and its turn is counted too.
        var stale = Tracker.Carry(p, new Play(Seat.Right, ["5"]), p.Counts with { Right = p.Counts.Right - 1 })!;
        Assert.Equal(Parse("4"), stale.Right);
        Assert.Equal(3, stale.Turns);
        Assert.Equal(0, stale.Bombs(Seat.Right));

        // Same seat and changed cards without a count drop is a corrected
        // misread of the recorded play: the old cards are swapped out, the turn
        // and bomb count are kept as recorded.
        var corrected = Tracker.Carry(p, new Play(Seat.Right, ["5"]), p.Counts)!;
        Assert.Equal(default(Cards), corrected.Right);
        Assert.Equal(2, corrected.Turns);

        // A missed bomb target by another seat contributes its bomb and turn.
        var bomb = Tracker.Carry(p, new Play(Seat.Left, ["SJ", "BJ"]), p.Counts with { Left = p.Counts.Left - 2 })!;
        Assert.Equal(Parse("3"), bomb.Left);
        Assert.Equal(1, bomb.Bombs(Seat.Left));
        Assert.Equal(3, bomb.Turns);
    }

    [Fact]
    public void CarryCountsBombsAndChainsAnEarlierPartialDeal()
    {
        var landlordHand = Parse("44446666777788889");
        var deal = new Deal(DealStart.New(Seat.Left, landlordHand, Bonus));
        void Play(Seat seat, string cards) => deal.Commit(seat, Parse(cards), TimeSpan.Zero, Evidence.Simulation);
        Play(Seat.Left, "3333");
        Play(Seat.Right, "5555");
        var carried = Tracker.Carry(deal.Current, null)!;
        Assert.Equal(Parse("3333"), carried.Left);
        Assert.Equal(Parse("5555"), carried.Right);
        Assert.Equal(1, carried.Bombs(Seat.Left));
        Assert.Equal(1, carried.Bombs(Seat.Right));
        Assert.Equal(2, carried.Turns);

        // A partial deal that is re-anchored again keeps what it already carried.
        var counts = new CardCounts(Self: 17, Left: 19, Right: 16);
        var start = new DealStart(Seat.Left, FarmerHand, Bonus, counts, Seat.Self, null, Full: false, Passes: 0,
            Carried: new CarriedStats(default, Parse("3"), default, Turns: 2));
        var partial = new Deal(start);
        partial.Commit(Seat.Self, Parse("4"), TimeSpan.Zero, Evidence.Simulation);
        var chained = Tracker.Carry(partial.Current, null)!;
        Assert.Equal(Parse("4"), chained.Self);
        Assert.Equal(Parse("3"), chained.Left);
        Assert.Equal(default(Cards), chained.Right);
        Assert.Equal(3, chained.Turns);
    }

    [Fact]
    public void StableConflictResyncCarriesOldHistoryIntoThePartialStart()
    {
        var deal = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        deal.Commit(Seat.Left, Parse("3"), TimeSpan.Zero, Evidence.Simulation);
        deal.Commit(Seat.Right, Parse("4"), TimeSpan.Zero, Evidence.Simulation);
        var tracker = new Tracker();
        tracker.Revise(deal.Current.Start, deal.Current.History);
        var p = tracker.Current!;
        Assert.Equal(2, p.History.Length);
        Assert.True(p.Full);

        long frame = 0;
        tracker.Push(ExecutionTests.See(p, ++frame));
        Observation Conflict(long id) => ExecutionTests.See(p, id) with
        {
            Counts = p.Counts with { Left = p.Counts.Left - 1 },
        };
        for (int i = 0; i < 20 && tracker.Resync == null; i++) tracker.Push(Conflict(++frame));
        Assert.NotNull(tracker.Resync);
        Assert.False(tracker.Current!.Full);
        Assert.Equal(Parse("4"), tracker.Current.ToBeat);
        var carried = tracker.Current.Start.Carried;
        Assert.NotNull(carried);
        Assert.Equal(Parse("3"), carried!.Left);
        Assert.Equal(default(Cards), carried.Right); // the target 4 is restored by Trace.RestoreTarget
        Assert.Equal(default(Cards), carried.Self);
        Assert.Equal(2, carried.Turns);
    }

    [Fact]
    public void CarriedPartialMatchesFullTraceAggregateFeaturesAtTheCutAndLater()
    {
        var deal = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        void Play(Seat seat, string cards) => deal.Commit(seat, Parse(cards), TimeSpan.Zero, Evidence.Simulation);
        Play(Seat.Left, "3");
        Play(Seat.Right, "4");
        Play(Seat.Self, "6");
        Play(Seat.Left, "8");
        Play(Seat.Right, "10");
        var cut = deal.Current;
        Assert.Equal(Seat.Self, cut.Active);
        int cutHistory = cut.History.Length;
        var target = new Play(cut.Leader!.Value, cut.ToBeat.Tokens());
        var carried = Tracker.Carry(cut, target)!;
        var start = new DealStart(cut.Landlord, cut.Hand, cut.Start.Bottom, cut.Counts, Seat.Self,
            target, Full: false, Passes: cut.Passes, Carried: carried);
        var partial = cut with { Start = start, History = [] };

        var fullCut = HyperDouPolicy.RootFeatures(cut);
        var carriedCut = HyperDouPolicy.RootFeatures(partial);
        static string Decode(byte[] a)
        {
            var rows = new List<string>();
            for (int r = 0; r < 15; r++)
                rows.Add($"{r}[{a[8 * r]},{a[8 * r + 1]},{a[8 * r + 2]},{a[8 * r + 3]},riv{a[8 * r + 6]},un{a[8 * r + 7]}]");
            return string.Join(" ", rows);
        }
        Assert.True(fullCut.Ranks.SequenceEqual(carriedCut.Ranks),
            "full " + Decode(fullCut.Ranks) + " || carried " + Decode(carriedCut.Ranks));
        Assert.True(fullCut.State.SequenceEqual(carriedCut.State),
            "full " + string.Join(",", fullCut.State) + " | carried " + string.Join(",", carriedCut.State));

        // Without the carried statistics the same partial position is far off.
        var noCarry = cut with { Start = start with { Carried = null }, History = [] };
        var lost = HyperDouPolicy.RootFeatures(noCarry);
        Assert.NotEqual(fullCut.Ranks, lost.Ranks);

        // Continue playing: carried + in-deal history must still match the full trace.
        Play(Seat.Self, "J");
        Play(Seat.Left, "A");
        Play(Seat.Right, "2");
        Play(Seat.Self, "pass");
        Play(Seat.Left, "pass");
        Play(Seat.Right, "5");
        var later = deal.Current;
        Assert.Equal(Seat.Self, later.Active);
        var partialLater = later with { Start = start, History = later.History[cutHistory..] };
        var fullLater = HyperDouPolicy.RootFeatures(later);
        var carriedLater = HyperDouPolicy.RootFeatures(partialLater);
        Assert.Equal(fullLater.Ranks, carriedLater.Ranks);
        Assert.True(fullLater.State.SequenceEqual(carriedLater.State),
            "full " + string.Join(",", fullLater.State) + " | carried " + string.Join(",", carriedLater.State));
    }

    [Fact]
    public void ChainedResyncKeepsThePreviousPartialTarget()
    {
        var deal = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        deal.Commit(Seat.Left, Parse("3"), TimeSpan.Zero, Evidence.Simulation);
        deal.Commit(Seat.Right, Parse("4"), TimeSpan.Zero, Evidence.Simulation);
        var cut = deal.Current;
        var firstTarget = new Play(Seat.Right, ["4"]);
        var first = Tracker.Carry(cut, firstTarget)!;
        Assert.Equal(default(Cards), first.Right); // deducted, restored by Trace.RestoreTarget

        var start = new DealStart(cut.Landlord, cut.Hand, cut.Start.Bottom, cut.Counts, Seat.Self,
            firstTarget, Full: false, Passes: 0, Carried: first);
        var partial = new Deal(start);
        partial.Commit(Seat.Self, Parse("6"), TimeSpan.Zero, Evidence.Simulation);
        partial.Commit(Seat.Left, Parse("7"), TimeSpan.Zero, Evidence.Simulation);
        partial.Commit(Seat.Right, Parse("8"), TimeSpan.Zero, Evidence.Simulation);
        var second = Tracker.Carry(partial.Current, new Play(Seat.Right, ["8"]), partial.Current.Counts)!;
        // The old table target (4) left the carried totals and never sat in the
        // partial History; a chained re-anchor must put it back.
        Assert.Equal(Parse("6"), second.Self);
        Assert.Equal(Parse("37"), second.Left);
        Assert.Equal(Parse("4"), second.Right);
        Assert.Equal(5, second.Turns);
    }

    [Fact]
    public void CarryDeduplicatesOnlyWhenTheTargetSeatHasNotPlayedAgain()
    {
        var deal = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        deal.Commit(Seat.Left, Parse("3"), TimeSpan.Zero, Evidence.Simulation);
        deal.Commit(Seat.Right, Parse("4"), TimeSpan.Zero, Evidence.Simulation);
        var p = deal.Current;
        // Same desk target and no count change: it is the recorded play itself.
        var same = Tracker.Carry(p, new Play(Seat.Right, ["4"]), p.Counts)!;
        Assert.Equal(default(Cards), same.Right);
        // Same seat and cards but Right has played once more since the record:
        // the desk target is a new card, so the recorded 4 stays.
        var again = Tracker.Carry(p, new Play(Seat.Right, ["4"]), p.Counts with { Right = p.Counts.Right - 1 })!;
        Assert.Equal(Parse("4"), again.Right);
    }

    [Fact]
    public void CarryClampsDirtyRecordedStatsInsteadOfThrowing()
    {
        // An old (misread) record already holding four 3s of Right plus another
        // recorded 3 must clamp, not overflow the per-rank deck limit.
        var counts = new CardCounts(Self: 17, Left: 17, Right: 16);
        var start = new DealStart(Seat.Left, FarmerHand, Bonus, counts, Seat.Right, null, Full: false, Passes: 0,
            Carried: new CarriedStats(default, default, Parse("3333")));
        var partial = new Deal(start);
        partial.Commit(Seat.Right, Parse("3"), TimeSpan.Zero, Evidence.Simulation);
        var carried = Tracker.Carry(partial.Current, null)!;
        Assert.Equal(Parse("3333"), carried.Right);
        Assert.Equal(1, carried.Turns);
    }

    [Fact]
    public void MissedBombTargetReachesTheTraceState()
    {
        var deal = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        deal.Commit(Seat.Left, Parse("3"), TimeSpan.Zero, Evidence.Simulation);
        deal.Commit(Seat.Right, Parse("4"), TimeSpan.Zero, Evidence.Simulation);
        var p = deal.Current;
        // Neither the farmer hand nor the bonus holds a joker, so the landlord
        // can legally play a rocket as the target after Right's 4 (with one pass).
        var target = new Play(Seat.Left, ["SJ", "BJ"]);
        var next = p.Counts with { Left = p.Counts.Left - 2 };
        var carried = Tracker.Carry(p, target, next)!;
        Assert.Equal(1, carried.Bombs(Seat.Left));
        Assert.Equal(3, carried.Turns);
        var start = new DealStart(p.Landlord, p.Hand, p.Start.Bottom, next, Seat.Self, target,
            Full: false, Passes: 1, Carried: carried);
        var partial = new Deal(start).Current;
        var (_, state) = HyperDouPolicy.RootFeatures(partial);
        Assert.Equal(2, state[13]); // 1 + total bombs
        Assert.Equal(1, state[18]); // Left's bombs
        Assert.Equal(1, state[29]); // turns / 3
    }

    [Fact]
    public void FirstMidGameJoinCountsTheDeskTargetTurnAndBomb()
    {
        var plain = Tracker.Carry(null, new Play(Seat.Right, ["4"]))!;
        Assert.Equal(1, plain.Turns);
        Assert.Equal(0, plain.Bombs(Seat.Right));
        var rocket = Tracker.Carry(null, new Play(Seat.Left, ["SJ", "BJ"]))!;
        Assert.Equal(1, rocket.Turns);
        Assert.Equal(1, rocket.Bombs(Seat.Left));
        Assert.Null(Tracker.Carry(null, null));
    }

    [Fact]
    public void CorrectedMisreadSwapsCardsAndBombCounts()
    {
        // Recorded rocket misread; desk shows a single 5 by the same seat.
        var a = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        a.Commit(Seat.Left, Parse("3"), TimeSpan.Zero, Evidence.Simulation);
        a.Commit(Seat.Right, Parse("SJ BJ"), TimeSpan.Zero, Evidence.Simulation);
        var pa = a.Current;
        var toSingle = Tracker.Carry(pa, new Play(Seat.Right, ["5"]), pa.Counts)!;
        Assert.Equal(default(Cards), toSingle.Right);
        Assert.Equal(0, toSingle.Bombs(Seat.Right));
        Assert.Equal(2, toSingle.Turns);

        // Recorded single misread; desk shows a rocket by the same seat.
        var b = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        b.Commit(Seat.Left, Parse("3"), TimeSpan.Zero, Evidence.Simulation);
        b.Commit(Seat.Right, Parse("4"), TimeSpan.Zero, Evidence.Simulation);
        var pb = b.Current;
        var toBomb = Tracker.Carry(pb, new Play(Seat.Right, ["SJ", "BJ"]), pb.Counts)!;
        Assert.Equal(default(Cards), toBomb.Right);
        Assert.Equal(1, toBomb.Bombs(Seat.Right));
        Assert.Equal(2, toBomb.Turns);

        // First mid-game join on a rocket target, then a chained re-anchor with
        // the same target keeps its bomb/turn and does not duplicate the cards.
        var target = new Play(Seat.Left, ["SJ", "BJ"]);
        var first = Tracker.Carry(null, target)!;
        var counts = new CardCounts(Self: 17, Left: 18, Right: 17);
        var start = new DealStart(Seat.Left, FarmerHand, Bonus, counts, Seat.Self, target,
            Full: false, Passes: 1, Carried: first);
        var partial = new Deal(start).Current;
        var chained = Tracker.Carry(partial, target, partial.Counts)!;
        Assert.Equal(default(Cards), chained.Left);
        Assert.Equal(1, chained.Bombs(Seat.Left));
        Assert.Equal(1, chained.Turns);
    }

    [Fact]
    public void RestoringATargetNeverOverflowsCarriedStats()
    {
        // Carried already has four 3s of Right (dirty old record) and the desk
        // target is Right's 3: RestoreTarget must clamp instead of throwing.
        var counts = new CardCounts(Self: 17, Left: 17, Right: 16);
        var start = new DealStart(Seat.Left, FarmerHand, Bonus, counts, Seat.Self,
            new Play(Seat.Right, ["3"]), Full: false, Passes: 0,
            Carried: new CarriedStats(default, default, Parse("3333")));
        var partial = new Position(new(Guid.NewGuid(), 0), start, FarmerHand, counts, Seat.Self, null, [], 0, []);
        var (ranks, _) = HyperDouPolicy.RootFeatures(partial);
        Assert.Equal(4, ranks[3]); // Right's played count for 3s, channel 3
    }
}
