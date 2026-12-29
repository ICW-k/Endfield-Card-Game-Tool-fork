// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using static Endfield.CardGame.Core.Cards;

namespace Endfield.CardGame.Tests;

public class TianyiTests
{
    // Self is a farmer with 17 cards; bonus cards do not conflict with our hand.
    private static readonly Cards FarmerHand = Parse("3445566778899TJQK");
    private static readonly Cards Bonus = Parse("AK2");

    private static Deal Start(Seat landlord = Seat.Left) => new(DealStart.New(landlord, FarmerHand, Bonus));

    private static Position Pos(Seat landlord, Cards hand, CardCounts counts, Seat active, Seat? leader, params Move[] target) =>
        new(new VersionKey(Guid.NewGuid(), 0),
            new DealStart(landlord, hand, default, counts, active, null, false, 0),
            hand, counts, active, leader, target, 0, []);

    [Fact]
    public void DeterminizerRespectsCountsAndHiddenBonusCards()
    {
        var deal = Start();
        deal.Commit(Seat.Left, Parse("33"), TimeSpan.Zero, Evidence.Simulation);
        var p = deal.Current;
        var rng = new Random(20261227);
        var seen = new HashSet<string>();
        for (int i = 0; i < 24; i++)
        {
            var hands = Determinizer.Sample(p, rng);
            Assert.Equal(p.Hand, hands[(int)Seat.Self]);
            Assert.Equal(p.Counts.Left, hands[(int)Seat.Left].Count);
            Assert.Equal(p.Counts.Right, hands[(int)Seat.Right].Count);
            // Every unplayed bonus card the landlord has not used must sit in the landlord's hand.
            Assert.True(hands[(int)Seat.Left].Contains(Bonus));
            Assert.Equal(Deck, hands[0] + hands[1] + hands[2] + p.Played);
            seen.Add(hands[(int)Seat.Left].ToString() + "|" + hands[(int)Seat.Right]);
        }
        Assert.True(seen.Count > 1, "Sampling should explore multiple hidden layouts.");
    }

    [Fact]
    public void DeterminizerSplitsBothFarmersWhenSelfIsLandlord()
    {
        var self = FarmerHand + Bonus;
        var deal = new Deal(DealStart.New(Seat.Self, self, Bonus));
        var p = deal.Current;
        var hands = Determinizer.Sample(p, new Random(5), new OpponentModel(), attempts: 3);
        Assert.Equal(self, hands[(int)Seat.Self]);
        Assert.Equal(17, hands[(int)Seat.Left].Count);
        Assert.Equal(17, hands[(int)Seat.Right].Count);
        Assert.Equal(Deck, hands[0] + hands[1] + hands[2]);
    }

    [Fact]
    public void DeterminizerRejectsInconsistentCounts()
    {
        var p = Start().Current with { Counts = new CardCounts(17, 16, 18) };
        Assert.Throws<InvalidOperationException>(() => Determinizer.Sample(p, new Random(1)));
    }

    [Fact]
    public void DingXiangPassRulesRotateAndResetTrick()
    {
        var table = new SimTable
        {
            Landlord = Seat.Left, Active = Seat.Self, Leader = Seat.Left,
            Targets = [new Move(Parse("5"), Kind.Single, 2)], Passes = 0
        };
        table.Hands[0] = Parse("56"); table.Hands[1] = Parse("4"); table.Hands[2] = Parse("6");
        table.Counts[0] = 2; table.Counts[1] = table.Counts[2] = 1;
        Assert.Throws<InvalidOperationException>(() => table.Apply(new Move(Parse("5"), Kind.Single, 2)));

        var beat = table.LegalMoves().Single(m => m.Cards == Parse("6"));
        table.Apply(beat);
        Assert.Equal(Seat.Left, table.Active);
        Assert.Equal(Seat.Self, table.Leader);
        Assert.Equal(1, table.Counts[0]);

        table.Apply(new Move(default, Kind.Pass, 0));
        Assert.Equal(Seat.Right, table.Active);
        Assert.Equal(1, table.Passes);
        table.Apply(new Move(default, Kind.Pass, 0));
        Assert.Equal(Seat.Self, table.Active);
        Assert.Null(table.Leader);
        Assert.Empty(table.Targets);
        Assert.Equal(0, table.Passes);
    }

    [Fact]
    public void DingXiangCannotPassOnLeadAndCloneIsIndependent()
    {
        var lead = new SimTable { Landlord = Seat.Self, Active = Seat.Self };
        lead.Hands[0] = Parse("334"); lead.Hands[1] = Parse("3"); lead.Hands[2] = Parse("4");
        lead.Counts[0] = 3; lead.Counts[1] = lead.Counts[2] = 1;
        Assert.Throws<InvalidOperationException>(() => lead.Apply(new Move(default, Kind.Pass, 0)));

        var copy = lead.Clone();
        copy.Apply(Rules.Legal(Parse("334"), []).First(m => m.Cards == Parse("4")));
        Assert.Equal(Parse("334"), lead.Hands[0]);
        Assert.Equal(Parse("33"), copy.Hands[0]);
        Assert.Equal(1, copy.History.Count);
        Assert.Empty(lead.History);
    }

    [Fact]
    public void RolloutViewRotatesEverySeatIntoTheActiveSeat()
    {
        var full = Parse("33344455566677788899");
        var bottom = Parse("889");
        var left = Parse("34567899TTJJQQKKA");
        var right = Parse("TTJJQQKKAAA2222SJBJ");
        Assert.Equal(Deck, full + left + right);
        var deal = new Deal(DealStart.New(Seat.Self, full, bottom));
        deal.Commit(Seat.Self, Parse("345678"), TimeSpan.Zero, Evidence.Simulation);
        var table = SimTable.From(deal.Current, [full - Parse("345678"), left, right]);
        Assert.Equal(Seat.Left, table.Active);
        var view = table.ToPositionForRollout(Seat.Left);

        // The same position built independently with the old Left player as Self.
        var expected = new Deal(DealStart.New(Seat.Right, left, bottom));
        expected.Commit(Seat.Right, Parse("345678"), TimeSpan.Zero, Evidence.Simulation);
        var want = expected.Current;
        Assert.Equal(want.Active, view.Active);
        Assert.Equal(want.Landlord, view.Landlord);
        Assert.Equal(want.Hand, view.Hand);
        Assert.Equal(want.Counts, view.Counts);
        Assert.Equal(want.Leader, view.Leader);
        Assert.Equal(want.ToBeat, view.ToBeat);
        Assert.Equal(want.History.Select(t => (t.Seat, t.Cards, t.Remaining)), view.History.Select(t => (t.Seat, t.Cards, t.Remaining)));
        Assert.Equal(DouZeroPolicy.Model(want.Landlord), DouZeroPolicy.Model(view.Landlord));
        Assert.Equal(Seat.Self, view.Active);
        Assert.Equal(7, view.Legal().Length);
        Assert.Equal(14, view.Counts.Right);
    }

    [Fact]
    public void RolloutTerminatesAndConservesCards()
    {
        var deal = Start();
        deal.Commit(Seat.Left, Parse("33"), TimeSpan.Zero, Evidence.Simulation);
        var p = deal.Current;
        var hands = Determinizer.Sample(p, new Random(11));
        var table = SimTable.From(p, hands);
        var result = Rollout.PlayOut(table, new HeuristicPolicy(), CancellationToken.None);
        Assert.NotNull(result.Winner);
        Assert.Equal(0, table.Counts[(int)result.Winner.Value]);
        int remaining = table.Counts[0] + table.Counts[1] + table.Counts[2];
        int played = table.History.Sum(t => t.Cards.Count);
        Assert.Equal(54, remaining + played);
    }

    [Fact]
    public void HeuristicFinishesHandInsteadOfPlayingOneCard()
    {
        var p = Pos(Seat.Self, Parse("33"), new CardCounts(2, 5, 5), Seat.Self, null);
        var moves = Rules.Legal(p.Hand, p.Target);
        var chosen = new HeuristicPolicy().Choose(p, moves, CancellationToken.None);
        Assert.Equal(Parse("33"), chosen.Cards);
    }

    [Fact]
    public void HeuristicYieldsToPartnerButBeatsLandlord()
    {
        var partnerLead = new Move(Parse("4"), Kind.Single, 1);
        // Landlord is Right with a large hand; partner Left leads. Holding a high
        // single we should stand aside; when the landlord leads the same card we beat it.
        var cooperate = Pos(Seat.Right, Parse("A2"), new CardCounts(2, 2, 5), Seat.Self, Seat.Left, partnerLead);
        var against = Pos(Seat.Right, Parse("A2"), new CardCounts(2, 5, 2), Seat.Self, Seat.Right, partnerLead);
        var policy = new HeuristicPolicy();
        Assert.True(policy.Choose(cooperate, Rules.Legal(cooperate.Hand, cooperate.Target), CancellationToken.None).Cards.Empty);
        Assert.Equal(Parse("A"), policy.Choose(against, Rules.Legal(against.Hand, against.Target), CancellationToken.None).Cards);
    }

    [Fact]
    public void HandEvaluatorCountsBombsAndEstimatesTurns()
    {
        Assert.Equal(1, HandEvaluator.BombCount(Parse("3333")));
        Assert.Equal(1, HandEvaluator.BombCount(Parse("SJBJ")));
        Assert.Equal(0, HandEvaluator.BombCount(Parse("3334")));
        Assert.Equal(1, HandEvaluator.EstimateTurns(Parse("34567")));
        Assert.Equal(2, HandEvaluator.EstimateTurns(Parse("3456789TJQKA2")));
        Assert.Equal(2, HandEvaluator.EstimateTurns(Parse("33SJBJ")));
    }

    [Fact]
    public void TianyiWithoutSearchableBudgetKeepsPrior()
    {
        var folder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../artifacts/Models"));
        if (!File.Exists(Path.Combine(folder, "hyperdou.onnx"))) return; // optional local model bundle
        using var tianyi = new TianyiPolicy(folder, TianyiMode.Balanced);
        var p = new Deal(DealStart.New(Seat.Self, FarmerHand + Bonus, Bonus)).Current;
        var moves = p.Legal();
        var chosen = tianyi.Choose(p, moves, CancellationToken.None, TimeSpan.FromSeconds(1));
        Assert.Contains(chosen, moves);
        Assert.NotNull(tianyi.LastReport);
        Assert.Equal("prior", tianyi.LastReport!.Note);
        Assert.Equal(0, tianyi.Searches);
        Assert.Equal(chosen, tianyi.LastReport.Chosen);
    }
}
