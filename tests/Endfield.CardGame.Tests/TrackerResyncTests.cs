// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using static Endfield.CardGame.Core.Cards;

namespace Endfield.CardGame.Tests;

// The opponent model judges a pass against the hand the seat held at that
// moment (current remaining hand + everything it played afterwards), not the
// later sampled hand. Also covers the tracker's stable-conflict gate before a
// full deal is replaced by a partial resync.
public sealed class TrackerResyncTests
{
    private static readonly Cards FarmerHand = Parse("3445566778899TJQK");
    private static readonly Cards Bonus = Parse("AK2");

    [Fact]
    public void PassWeightUsesTheHandHeldWhenPassing()
    {
        var deal = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        void Play(Seat seat, string cards) => deal.Commit(seat, Parse(cards), TimeSpan.Zero, Evidence.Simulation);
        Play(Seat.Left, "3");    // landlord leads
        Play(Seat.Right, "");    // Right passes while still holding 4
        Play(Seat.Self, "6");
        Play(Seat.Left, "");
        Play(Seat.Right, "");
        Play(Seat.Self, "3");
        Play(Seat.Left, "");
        Play(Seat.Right, "4");   // Right later plays the 4 it held when passing
        var p = deal.Current;
        Assert.Equal(8, p.History.Length);
        Assert.True(p.History[1].Cards.Empty && p.History[7].Seat == Seat.Right && p.History[7].Cards == Parse("4"));

        var hands = new Cards[3];
        hands[(int)Seat.Right] = Parse("3"); // remaining hand no longer contains the 4
        var weight = new OpponentModel().LogWeight(hands, p);
        Assert.Equal(-0.35 * Math.Log(2), weight, 9);
    }

    [Fact]
    public void StableConflictResyncsToPartialAndRecordsTheLostFullDeal()
    {
        var tracker = new Tracker();
        var deal = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        var start = deal.Current;
        long frame = 0;
        foreach (var _ in new[] { 1, 2 })
            tracker.Push(ExecutionTests.See(start, ++frame));
        Assert.NotNull(tracker.Game);
        Assert.True(tracker.Current!.Full);

        // A conflicting, internally stable view: 19 cards left for the landlord
        // while our own hand is unchanged and it is our turn.
        Observation Conflict(long id) => ExecutionTests.See(start, id) with
        {
            Clock = Seat.Self, PlayVisible = true, PlayLit = true,
            Counts = start.Counts with { Left = start.Counts.Left - 1 },
            Desks = [new(DeskKind.Empty), new(DeskKind.Empty), new(DeskKind.Empty)],
            Pass = PassButton.Absent
        };
        frame += 2;
        for (int i = 0; i < 4; i++) tracker.Push(Conflict(++frame));
        Assert.Null(tracker.Resync);
        Assert.True(tracker.Current!.Full);

        // More than 940 ms of consecutive identical conflicting frames triggers the resync.
        for (int i = 0; i < 22; i++) tracker.Push(Conflict(++frame));
        Assert.NotNull(tracker.Resync);
        Assert.Equal(1, tracker.Resync!.Serial);
        Assert.True(tracker.Resync.PreviousFull);
        Assert.Equal(53, tracker.Resync.NewTotal);
        Assert.Equal(54, tracker.Resync.PreviousTotal);
        Assert.False(tracker.Current!.Full);
        Assert.Equal(19, tracker.Current.Counts.Left);
    }

    [Fact]
    public void TransientGlitchesDoNotResyncEvenWhenTheGapWasLong()
    {
        var tracker = new Tracker();
        var deal = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        var start = deal.Current;
        long frame = 0;
        foreach (var _ in new[] { 1, 2 })
            tracker.Push(ExecutionTests.See(start, ++frame));
        Observation Good(long id) => ExecutionTests.See(start, id);
        Observation Conflict(long id) => Good(id) with
        {
            Clock = Seat.Self, PlayVisible = true, PlayLit = true,
            Counts = start.Counts with { Left = start.Counts.Left - 1 },
            Desks = [new(DeskKind.Empty), new(DeskKind.Empty), new(DeskKind.Empty)],
            Pass = PassButton.Absent
        };
        // Each conflicting pair is interrupted by a matching frame, so the stable
        // conflict timer restarts; it must never fire on elapsed wall time alone.
        for (int round = 0; round < 30; round++)
        {
            tracker.Push(Conflict(++frame));
            tracker.Push(Conflict(++frame));
            tracker.Push(Good(++frame));
        }
        Assert.Null(tracker.Resync);
        Assert.True(tracker.Current!.Full);
        Assert.Empty(tracker.Current.History);
    }
    [Fact]
    public void SustainedMismatchResyncsOnAStableOwnTurnEvenWhenTheClockMoved()
    {
        var tracker = new Tracker();
        var deal = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        var start = deal.Current;
        long frame = 0;
        foreach (var _ in new[] { 1, 2 })
            tracker.Push(ExecutionTests.See(start, ++frame));
        Assert.True(tracker.Current!.Full);

        // A misread desk/overflow keeps the counts off without two identical
        // own-turn frames (PlayVisible stays false), so the normal gate cannot fire.
        Observation Off(long id) => ExecutionTests.See(start, id) with
        {
            Clock = Seat.Self, PlayVisible = false,
            Counts = start.Counts with { Left = start.Counts.Left - 2 },
            Desks = [new(DeskKind.Empty), new(DeskKind.Empty), new(DeskKind.Empty)],
            Pass = PassButton.Absent
        };
        for (int i = 0; i < 20; i++) tracker.Push(Off(++frame));
        Assert.Null(tracker.Resync);
        Assert.True(tracker.Current!.Full);

        // Once the mismatch has lasted >1.5 s, a couple of stable readable own
        // turns with a clear target rebuild a partial record instead of stalling.
        Observation Turn(long id) => ExecutionTests.See(start, id) with
        {
            Clock = Seat.Self, PlayVisible = true, PlayLit = true,
            Counts = start.Counts with { Left = start.Counts.Left - 2 },
            Desks = [new(DeskKind.Empty), new(DeskKind.Empty), new(DeskKind.Cards, Parse("A"), .9)],
            Pass = PassButton.Skip
        };
        tracker.Push(Turn(++frame));
        Assert.Null(tracker.Resync);
        tracker.Push(Turn(++frame));
        Assert.NotNull(tracker.Resync);
        Assert.True(tracker.Resync!.PreviousFull);
        Assert.Equal(start.Counts.Left - 2, tracker.Current!.Counts.Left);
        Assert.False(tracker.Current.Full);
        Assert.Equal(Parse("A"), tracker.Current.ToBeat);
    }

}
