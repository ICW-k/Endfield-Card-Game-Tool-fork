// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using static Endfield.CardGame.Core.Cards;

namespace Endfield.CardGame.Tests;

public class MaxPolicyTests
{
    private static readonly Cards FarmerHand = Parse("3445566778899TJQK");
    private static readonly Cards Bonus = Parse("AK2");

    [Fact]
    public void RankEncodingRoundTrips()
    {
        for (int rank = 0; rank < 15; rank++)
        {
            var cards = Cards.Of(rank, Deck[rank]);
            var encoded = MaxPolicy.Encode(cards);
            Assert.Equal(new[] { MaxPolicy.EnvRank(rank) }, encoded.Distinct());
            Assert.Equal(cards, MaxPolicy.Decode(encoded));
        }
        Assert.Equal(17, MaxPolicy.EnvRank(12));
        Assert.Equal(20, MaxPolicy.EnvRank(13));
        Assert.Equal(30, MaxPolicy.EnvRank(14));
        Assert.Equal(12, MaxPolicy.LocalRank(17));
        Assert.Equal(13, MaxPolicy.LocalRank(20));
        Assert.Equal(14, MaxPolicy.LocalRank(30));
        Assert.Null(MaxPolicy.Decode([16]));
        Assert.Equal(default(Cards), MaxPolicy.Decode([])!.Value);
    }

    [Fact]
    public void PayloadIsACompleteDealStartingWithTheLandlord()
    {
        var deal = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        deal.Commit(Seat.Left, Parse("33"), TimeSpan.Zero, Evidence.Simulation);
        deal.Commit(Seat.Right, Parse("44"), TimeSpan.Zero, Evidence.Simulation);
        var p = deal.Current;
        var payload = MaxPolicy.Build(p);
        Assert.Equal(17, payload.First.Length);
        Assert.Equal(17, payload.Second.Length);
        Assert.Equal(17, payload.Third.Length);
        Assert.Equal(3, payload.Bottom.Length);
        var all = payload.First.Concat(payload.Second).Concat(payload.Third).Concat(payload.Bottom).OrderBy(x => x).ToArray();
        Assert.Equal(MaxPolicy.Encode(Deck).OrderBy(x => x).ToArray(), all);
        // History preserves passes as empty arrays and keeps the political order: landlord, down, up.
        Assert.Equal(2, payload.History.Length);
        Assert.Equal(new[] { 3, 3 }, payload.History[0]);
        Assert.Equal(new[] { 4, 4 }, payload.History[1]);
        // The landlord's 17 cards plus the bonus cards must be a subset of its 20-card starting hand.
        var landlordStart = Cards.From(payload.First.Concat(payload.Bottom).Select(MaxPolicy.LocalRank));
        Assert.Equal(20, landlordStart.Count);
        // The sidecar cross-checks the hero's environment seat against history parity.
        Assert.Equal(MaxPolicy.HeroSeat(p), payload.Seat);
        Assert.Equal(payload.History.Length % 3, payload.Seat);
        Assert.Equal(Seat.Left, p.Landlord);
        Assert.Equal(2, MaxPolicy.HeroSeat(p));
    }

    [Fact]
    public void HeroSeatRotatesWithTheLandlord()
    {
        var p = new Position(new VersionKey(Guid.NewGuid(), 0),
            new DealStart(Seat.Self, FarmerHand + Bonus, Bonus, new CardCounts(20, 17, 17), Seat.Self, null, true, 0),
            FarmerHand + Bonus, new CardCounts(20, 17, 17), Seat.Self, null, [], 0, []);
        Assert.Equal(0, MaxPolicy.HeroSeat(p));
        Assert.Equal(2, MaxPolicy.HeroSeat(p with { Start = p.Start with { Landlord = Seat.Left } }));
        Assert.Equal(1, MaxPolicy.HeroSeat(p with { Start = p.Start with { Landlord = Seat.Right } }));
    }

    [Fact]
    public void PayloadRequiresFullHistory()
    {
        var p = new Position(new VersionKey(Guid.NewGuid(), 0),
            new DealStart(Seat.Left, FarmerHand, Bonus, new CardCounts(17, 17, 17), Seat.Self, null, false, 0),
            FarmerHand, new CardCounts(17, 17, 17), Seat.Self, null, [], 0, []);
        Assert.Throws<InvalidDataException>(() => MaxPolicy.Build(p));
    }

    [Fact]
    public void MissingRuntimeIsReportedNotThrown()
    {
        var folder = Path.Combine(Path.GetTempPath(), "max-missing-" + Guid.NewGuid().ToString("N"));
        Assert.False(MaxPolicy.Available(folder, out var reason));
        Assert.False(string.IsNullOrWhiteSpace(reason));
    }
}
