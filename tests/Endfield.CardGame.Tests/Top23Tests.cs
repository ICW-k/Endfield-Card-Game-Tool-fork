// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using static Endfield.CardGame.Core.Cards;

namespace Endfield.CardGame.Tests;

// Pure-function checks for the Top-2 scoring fields (seat-v2) and the Top-3
// hybrid gate boundaries (24/25 cards, 699/700/null ms, landlord/farmer,
// unique/non-unique, incomplete state). No sidecar or model is loaded.
public sealed class Top23Tests
{
    private static Position Pos(Seat landlord, int self, int left, int right, int moveCountUnused = 0,
        bool full = true, Seat active = Seat.Self)
    {
        var hand = Parse("3456789TJQ");
        var bottom = Parse("AK2");
        var counts = new CardCounts(self, left, right);
        var start = new DealStart(landlord, hand, bottom, counts, landlord, null, full, 0);
        return new Position(new VersionKey(Guid.Empty, 0), start, hand, counts, active, null, [], 0, []);
    }

    [Fact]
    public void ScoringExampleMatchesReview()
    {
        // Landlord wins with one bomb (+2), the two single-farmer games lose with no bomb (-1 each).
        int u0 = Scoring.Unit(true, 1);
        int u2 = Scoring.Unit(false, 0);
        Assert.Equal(2, u0);
        Assert.Equal(-1, u2);
        Assert.Equal(4, Scoring.SeatScore(0, u0));       // landlord weight applied exactly once
        Assert.Equal(-1, Scoring.SeatScore(2, u2));
        Assert.Null(Scoring.SeatScore(1, u2));
        Assert.Equal(2, Scoring.Td(u0, u2, u2));          // T = 2*u0 + u2 + u3 = 2
        Assert.Equal(2.0 / 3.0, Scoring.Yd(2), 12);       // Y = T/3
        Assert.Equal(4, Scoring.ControlledScore(0, u0));
        Assert.Equal(-2, Scoring.ControlledScore(1, u2)); // both-farmers variant
    }

    [Fact]
    public void ZeroSumHoldsPerGameForAnyBombsAndWinner()
    {
        for (int bombs = 0; bombs <= 6; bombs++)
        {
            int mult = 1 << Math.Min(bombs, 5);
            // landlord wins: landlord +2m, each farmer -m
            int landWin = 2 * Scoring.Unit(true, bombs);
            int farmerLoss = Scoring.Unit(false, bombs);
            Assert.Equal(0, landWin + 2 * farmerLoss);
            // landlord loses: landlord -2m, each farmer +m
            int landLose = 2 * Scoring.Unit(false, bombs);
            int farmerWin = Scoring.Unit(true, bombs);
            Assert.Equal(0, landLose + 2 * farmerWin);
            Assert.Equal(2 * mult, landWin);
            Assert.Equal(-mult, farmerLoss);
        }
    }

    [Fact]
    public void GateDelegatesOnlyLandlordEndgameWithinBudget()
    {
        // total = 24, landlord, no budget given -> delegate
        var p24 = Pos(Seat.Self, 8, 8, 8);
        Assert.Equal("landlord-endgame", HybridGate.Evaluate(p24, moveCount: 3, budget: null));
        // total = 25 -> over cards
        var p25 = Pos(Seat.Self, 9, 8, 8);
        Assert.Equal("cards>24", HybridGate.Evaluate(p25, moveCount: 3, budget: null));
        // farmer -> never delegate
        var pFarmer = Pos(Seat.Left, 8, 8, 8);
        Assert.Equal("not-landlord", HybridGate.Evaluate(pFarmer, 3, null));
        // unique move -> shortcut before the landlord check
        Assert.Equal("unique", HybridGate.Evaluate(p24, moveCount: 1, budget: null));
        Assert.Equal("unique", HybridGate.Evaluate(pFarmer, 1, null));
        // budget boundary: 699 -> Net, 700 -> Max window (about 600 ms after MaxPolicy margin), null -> Max
        Assert.Equal("budget-low", HybridGate.Evaluate(p24, 3, TimeSpan.FromMilliseconds(699)));
        Assert.Equal("landlord-endgame", HybridGate.Evaluate(p24, 3, TimeSpan.FromMilliseconds(700)));
        Assert.Equal("landlord-endgame", HybridGate.Evaluate(p24, 3, null));
        // custom threshold sizes are honoured
        Assert.Equal("cards>20", HybridGate.Evaluate(p24, 3, null, maxCards: 20));
        // incomplete/inactive views go to Net
        Assert.Equal("incomplete-state", HybridGate.Evaluate(Pos(Seat.Self, 8, 8, 8, full: false), 3, null));
        Assert.Equal("incomplete-state", HybridGate.Evaluate(Pos(Seat.Self, 8, 8, 8, active: Seat.Left), 3, null));
    }
}
