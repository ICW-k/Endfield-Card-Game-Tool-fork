// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using static Endfield.CardGame.Core.Cards;

namespace Endfield.CardGame.Tests;

public class PartnerWatchTests
{
    private static Position Pos(Seat landlord, int landlordCards, params (Seat Seat, string Cards)[] turns)
    {
        var counts = landlord switch
        {
            Seat.Self => new CardCounts(landlordCards, 17, 17),
            Seat.Left => new CardCounts(17, landlordCards, 17),
            _ => new CardCounts(17, 17, landlordCards)
        };
        var start = new DealStart(landlord, Parse("3"), default, counts, Seat.Left);
        var history = turns.Select((t, i) => new Turn(i + 1, t.Seat, Parse(t.Cards), 10, TimeSpan.Zero, Evidence.Vision, 0)).ToArray();
        return new Position(new VersionKey(Guid.NewGuid(), 0), start, default, counts, Seat.Self, null, [], 0, history);
    }

    [Fact]
    public void TwoSmallLeadsIntoLandlordTrigger()
    {
        // Site: landlord Right, partner Left (Left.Next() == Right).
        // Left leads 3 (event), Right beats, two passes, Left leads 5 (event).
        var p = Pos(Seat.Right, 10,
            (Seat.Left, "3"), (Seat.Right, "4"), (Seat.Self, ""), (Seat.Left, ""), (Seat.Left, "5"));
        var w = PartnerWatch.Evaluate(p);
        Assert.True(w.Farmer);
        Assert.Equal(2, w.Count);
        Assert.True(w.Triggered);
        Assert.Equal([1, 5], w.Events.Select(e => e.TurnNumber).ToArray());
    }

    [Fact]
    public void OneLeadOnlyTriggersInEndgame()
    {
        var turns = new (Seat, string)[] { (Seat.Left, "3") };
        Assert.False(PartnerWatch.Evaluate(Pos(Seat.Right, 6, turns)).Triggered);
        var w = PartnerWatch.Evaluate(Pos(Seat.Right, 5, turns));
        Assert.True(w.Triggered);
        Assert.True(w.Endgame);
    }

    [Fact]
    public void BigLeadsAndBombsAreNotSmall()
    {
        // Left leads K (rank 10 > 10-card cap): not counted.
        var k = Pos(Seat.Right, 10, (Seat.Left, "K"));
        Assert.Equal(0, PartnerWatch.Evaluate(k).Count);
        // Left leads 345678 (high 8 > cap): not counted; 34567 is small.
        Assert.Equal(0, PartnerWatch.Evaluate(Pos(Seat.Right, 10, (Seat.Left, "345678"))).Count);
        Assert.Equal(1, PartnerWatch.Evaluate(Pos(Seat.Right, 10, (Seat.Left, "34567"))).Count);
        Assert.Equal(0, PartnerWatch.Evaluate(Pos(Seat.Right, 10, (Seat.Left, "3333"))).Count);
        Assert.Equal(1, PartnerWatch.Evaluate(Pos(Seat.Right, 10, (Seat.Left, "99"))).Count);
    }

    [Fact]
    public void LandlordNeverGetsWarningAndNonNextDoesNotCount()
    {
        Assert.False(PartnerWatch.Evaluate(Pos(Seat.Self, 10, (Seat.Left, "3"), (Seat.Left, "4"))).Farmer);
        // Landlord Left: partner Right.Next() == Self is not the landlord, so no event.
        var p = Pos(Seat.Left, 10, (Seat.Right, "3"), (Seat.Right, "4"));
        Assert.Equal(0, PartnerWatch.Evaluate(p).Count);
    }
}

public class PartnerMemoTests
{
    private static DealStart Start(Seat landlord = Seat.Right) =>
        new(landlord, Parse("3"), default, new CardCounts(17, 17, 20), Seat.Left);

    private static Position Pos(DealStart start, Guid id, int partnerCount, int landlordCount, params (Seat Seat, string Cards)[] turns)
    {
        var counts = new CardCounts(10, partnerCount, landlordCount);
        var history = turns.Select((t, i) => new Turn(i + 1, t.Seat, Parse(t.Cards), 10, TimeSpan.Zero, Evidence.Vision, 0)).ToArray();
        return new Position(new VersionKey(id, 0), start, default, counts, Seat.Self, null, [], 0, history);
    }

    [Fact]
    public void BoundDerivesHighCardsAndToggleConfirmsInsteadOfZero()
    {
        var memo = new PartnerMemo();
        var outside = Parse("2 2 A K K Q J 10"); // 2:2 A:1 K:2 Q:1 J:1 10:1 = 8
        var view = memo.Compute(outside, 3, 5);
        Assert.Equal(0, view.PartnerKnown);

        memo.SetBound(10); // K
        view = memo.Compute(outside, 3, 5);
        var two = view.Rows.Single(r => r.Rank == 12);
        Assert.Equal(MemoMode.Exact, two.PartnerMode);
        Assert.Equal(0, two.PartnerVal);
        Assert.Equal(MemoFrom.Bound, two.PartnerFrom);
        Assert.Equal(MemoMode.Exact, two.LandlordMode);
        Assert.Equal(2, two.LandlordVal);
        Assert.Equal(MemoFrom.Opp, two.LandlordFrom);
        var k = view.Rows.Single(r => r.Rank == 10);
        Assert.Equal(MemoMode.Min, k.PartnerMode);
        Assert.Equal(1, k.PartnerVal);
        Assert.Equal(MemoFrom.Bound, k.PartnerFrom);
        Assert.Equal(1, k.LandlordUpper);
        Assert.Null(view.Conflict);

        // Tapping the bound-derived ">=1" confirms exact 1 (the old preview bug made it =0).
        Assert.True(memo.Act(10, true, MemoAction.Toggle, outside, 3, 5));
        view = memo.Compute(outside, 3, 5);
        k = view.Rows.Single(r => r.Rank == 10);
        Assert.Equal(MemoMode.Exact, k.PartnerMode);
        Assert.Equal(1, k.PartnerVal);
        Assert.Equal(MemoFrom.User, k.PartnerFrom);
        Assert.Equal(1, k.LandlordVal);
        Assert.Equal(MemoFrom.Opp, k.LandlordFrom);
        Assert.True(k.LandlordLocked);

        // Clearing the bound keeps manual values (deliberate); Clear resets everything.
        memo.ClearBound();
        view = memo.Compute(outside, 3, 5);
        Assert.Equal(MemoMode.Unknown, view.Rows.Single(r => r.Rank == 12).PartnerMode);
        Assert.Equal(MemoMode.Exact, view.Rows.Single(r => r.Rank == 10).PartnerMode);
        memo.ClearAll();
        view = memo.Compute(outside, 3, 5);
        Assert.All(view.Rows, r => Assert.Equal(MemoMode.Unknown, r.PartnerMode));
        Assert.All(view.Rows, r => Assert.Equal(MemoMode.Unknown, r.LandlordMode));
    }

    [Fact]
    public void ExactOneSideDerivesOtherAndClosesHand()
    {
        var memo = new PartnerMemo();
        var outside = Parse("2 2 A K K Q"); // 2:2 A:1 K:2 Q:1 = 6, partner 2, landlord 4
        memo.SetBound(10); // K: partner >=1
        var view = memo.Compute(outside, 2, 4);
        var k = view.Rows.Single(r => r.Rank == 10);
        Assert.Equal(MemoMode.Min, k.PartnerMode);
        // Bound-derived min 1 -> Inc -> reaches Total 2 -> exact 2 from bound (locked, derived).
        Assert.True(memo.Act(10, true, MemoAction.Inc, outside, 2, 4));
        view = memo.Compute(outside, 2, 4);
        k = view.Rows.Single(r => r.Rank == 10);
        Assert.Equal(MemoMode.Exact, k.PartnerMode);
        Assert.Equal(2, k.PartnerVal);
        Assert.Equal(MemoFrom.User, k.PartnerFrom);
        Assert.False(k.PartnerLocked);
        Assert.Equal(0, k.LandlordVal);
        // Partner known 2 == partner remaining 2: other ranks closed to 0 and landlord gets them all.
        var q = view.Rows.Single(r => r.Rank == 9);
        Assert.Equal(MemoMode.Exact, q.LandlordMode);
        Assert.Equal(1, q.LandlordVal);
    }

    [Fact]
    public void MinPlusExactOverTotalConflicts()
    {
        var memo = new PartnerMemo();
        var outside = Parse("2 2"); // 2:2, partner 1, landlord 1
        memo.Compute(outside, 1, 1);
        memo.Act(12, false, MemoAction.Inc, outside, 1, 1); // landlord min 1
        memo.Act(12, false, MemoAction.Inc, outside, 1, 1); // landlord exact 2
        // partner >=1 while the landlord already has exact 2 -> 3 > 2 conflict.
        memo.Act(12, true, MemoAction.Inc, outside, 1, 1); // partner min 1
        var view = memo.Compute(outside, 1, 1);
        Assert.NotNull(view.Conflict);
        // Minimums that sum exactly to the total close both sides without conflict.
        memo.ClearAll();
        memo.Compute(outside, 1, 1);
        memo.Act(12, false, MemoAction.Inc, outside, 1, 1); // landlord min 1
        memo.Act(12, true, MemoAction.Inc, outside, 1, 1);  // partner min 1
        view = memo.Compute(outside, 1, 1);
        Assert.Null(view.Conflict);
        var row = view.Rows.Single();
        Assert.Equal(MemoMode.Exact, row.PartnerMode);
        Assert.Equal(1, row.PartnerVal);
        Assert.Equal(MemoMode.Exact, row.LandlordMode);
        Assert.Equal(1, row.LandlordVal);
    }

    [Fact]
    public void SyncSubtractsPlaysAndResetsOnNewDeal()
    {
        var memo = new PartnerMemo();
        var start = Start();
        var id = Guid.NewGuid();
        var p0 = Pos(start, id, 3, 5);
        var outside = Parse("2 2 A K K Q J 10");
        Assert.True(memo.Sync(p0, Seat.Left));
        memo.SetBound(10);
        memo.Compute(outside, 3, 5);
        memo.Act(10, true, MemoAction.Toggle, outside, 3, 5); // bound min -> exact 1 K
        var view = memo.Compute(outside, 3, 5);
        Assert.Equal(MemoMode.Exact, view.Rows.Single(r => r.Rank == 10).PartnerMode);

        // Partner plays one K: total 2 -> 1, partner exact 1 -> 0, landlord derived 1.
        var p1 = Pos(start, id, 2, 5, (Seat.Left, "K"));
        Assert.True(memo.Sync(p1, Seat.Left));
        var outside1 = Parse("2 2 A K Q J 10");
        view = memo.Compute(outside1, 2, 5);
        var k = view.Rows.Single(r => r.Rank == 10);
        Assert.Equal(1, k.Total);
        Assert.Equal(MemoMode.Exact, k.PartnerMode);
        Assert.Equal(0, k.PartnerVal);
        Assert.Equal(1, k.LandlordVal);
        Assert.Null(view.Conflict);

        // New deal id resets every note.
        var p2 = Pos(start, Guid.NewGuid(), 2, 5);
        Assert.True(memo.Sync(p2, Seat.Left));
        Assert.False(memo.HasData);
    }

    [Fact]
    public void StaleNotesWhenPartnerPlaysUnrecordedCards()
    {
        var memo = new PartnerMemo();
        var start = Start();
        var id = Guid.NewGuid();
        var p0 = Pos(start, id, 3, 5);
        var outside = Parse("3 3 3 4");
        memo.Sync(p0, Seat.Left);
        memo.Compute(outside, 2, 2);
        memo.Act(0, true, MemoAction.Dec, outside, 2, 2); // partner has exact 0 threes
        var p1 = Pos(start, id, 1, 2, (Seat.Left, "3"));
        memo.Sync(p1, Seat.Left);
        var view = memo.Compute(Parse("3 3 4"), 1, 2);
        Assert.NotNull(view.Conflict);
        memo.ClearAll();
        Assert.Null(memo.Compute(Parse("3 3 4"), 1, 2).Conflict);
    }
}

public class HyperDouHintTests
{
    private static string? ModelPath()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 10 && dir != null; i++, dir = dir.Parent)
        {
            var p = Path.Combine(dir.FullName, "artifacts", "Models", "hyperdou.onnx");
            if (File.Exists(p)) return p;
        }
        return null;
    }

    [Fact]
    public void HintDecisionsStayLegalAndConsistent()
    {
        var path = ModelPath();
        if (path == null) return;
        using var policy = new HyperDouPolicy(path, jointDecode: false);
        var hand = Parse("2 2 A K Q J 10 10 9 8 7 6 5 4 3 3 3");
        var bottom = Parse("SJ BJ 3");
        var deal = new Deal(DealStart.New(Seat.Right, hand, bottom));
        deal.Commit(Seat.Right, Parse("9"), TimeSpan.Zero, Evidence.Vision);
        var p = deal.Current;
        Assert.Equal(Seat.Self, p.Active);
        var moves = p.Legal();
        Assert.Contains(moves, m => m.Kind == Kind.Pass);
        Assert.True(moves.Length > 3);

        var normal = policy.Choose(p, moves, CancellationToken.None);
        var basic = policy.ChooseHint(p, moves, CancellationToken.None, active: false);
        Assert.Equal(normal, basic.Move);
        Assert.Contains(basic.Move, moves);
        Assert.InRange(basic.PassProbability, 0, 1.0000001);
        Assert.InRange(basic.MoveProbability, 0, 1.0000001);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var active = policy.ChooseHint(p, moves, CancellationToken.None, active: true);
        sw.Stop();
        Assert.Contains(active.Move, moves);
        Assert.InRange(active.Ranked.Length, 1, 3);
        Assert.All(active.Ranked, r => Assert.Contains(r.Move, moves));
        Assert.All(active.Ranked, r => Assert.NotEqual(Kind.Pass, r.Move.Kind));
        Assert.All(active.Ranked, r => Assert.InRange(r.Probability, 0, 1.0000001));
        Assert.True(active.Ranked[0].Probability >= active.Ranked[^1].Probability);
        if (active.PassPreferred)
        {
            Assert.False(active.Move.Cards.Empty);
            Assert.Equal(active.Ranked[0].Move, active.Move);
            Assert.True(active.Ranked[0].Probability > active.PassProbability);
        }
        double total = active.PassProbability + active.Ranked.Sum(r => r.Probability);
        Assert.InRange(total, 0, 1.0001);
        Assert.True(sw.ElapsedMilliseconds < 1500, $"active hint took {sw.ElapsedMilliseconds} ms");
    }
}
