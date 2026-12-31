// SPDX-License-Identifier: AGPL-3.0-only
using System.Text.Json;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using static Endfield.CardGame.Core.Cards;

namespace Endfield.CardGame.Tests;

// Known-partner world construction and the known-mode contract of the two
// experiment engines (PLAN_ASSIST_KNOWN_PHASE2.md §2.1-2.3): exact world
// reconstruction, strict rejection of missing/invalid partner hands, single
// exact search world and plain-mode isolation.
public sealed class KnownHandTests
{
    private static readonly Cards FarmerHand = Parse("3445566778899TJQK");
    private static readonly Cards Bonus = Parse("AK2");

    private static string? ModelsFolder()
    {
        var folder = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../../artifacts/Models"));
        return File.Exists(Path.Combine(folder, "hyperdou.onnx")) ? folder : null;
    }

    // A fully replayed endgame: landlord Left holds SJ BJ 2, partner Right holds
    // 7 8 T and Self leads with 3 4 4 6 9 (five legal moves, no finish).
    private static Position EndgamePosition(out Cards partner)
    {
        var startHand = Parse("34469") + Parse("9") + Parse("AAA") + Parse("222") +
                        Parse("3") + Parse("5") + Parse("6") + Parse("7") + Parse("8");
        Assert.Equal(17, startHand.Count);
        var deal = new Deal(DealStart.New(Seat.Left, startHand, Parse("SJ BJ 2")));
        void Play(Seat seat, string cards) => deal.Commit(seat, Parse(cards), TimeSpan.Zero, Evidence.Simulation);
        void Pass(Seat seat) => deal.Commit(seat, default, TimeSpan.Zero, Evidence.Simulation);
        void LeadAndPasses(string cards)
        {
            var leader = deal.Current.Active;
            Play(leader, cards);
            Pass(leader.Next());
            Pass(leader.Next().Next());
        }
        foreach (var c in new[] { "44", "55", "66", "TT", "JJ", "QQ", "KK", "A" }) LeadAndPasses(c);
        Play(Seat.Left, "33");
        Play(Seat.Right, "77");
        Pass(Seat.Self);
        Pass(Seat.Left);
        Assert.Equal(Seat.Right, deal.Current.Active);
        foreach (var c in new[] { "88", "99", "JJ", "QQ", "KK", "T" }) LeadAndPasses(c);
        Play(Seat.Right, "5");
        Play(Seat.Self, "9");
        Pass(Seat.Left);
        Pass(Seat.Right);
        Assert.Equal(Seat.Self, deal.Current.Active);
        foreach (var c in new[] { "AAA", "222", "3", "5", "6", "7", "8" }) LeadAndPasses(c);

        var p = deal.Current;
        Assert.Equal(Seat.Self, p.Active);
        Assert.Null(p.Leader);
        Assert.Empty(p.Target);
        Assert.Equal(0, p.Passes);
        Assert.Equal(Parse("34469"), p.Hand);
        Assert.Equal(new CardCounts(5, 3, 3), p.Counts);
        Assert.Equal(Parse("SJ BJ 2"), p.Start.Bottom);
        Assert.Equal(43, p.Played.Count);
        partner = Parse("78T");
        return p;
    }

    [Fact]
    public void PartnerSeatIsTheOtherFarmer()
    {
        Assert.Equal(Seat.Right, KnownHands.PartnerSeat(Seat.Left));
        Assert.Equal(Seat.Left, KnownHands.PartnerSeat(Seat.Right));
    }

    [Fact]
    public void TryBuildReconstructsTheWholeWorldFromThePartnerHand()
    {
        var p = EndgamePosition(out var partner);
        Assert.True(KnownHands.TryBuild(p, partner, out var hands, out var error), error);
        Assert.Equal("", error);
        Assert.Equal(p.Hand, hands[(int)Seat.Self]);
        Assert.Equal(partner, hands[(int)Seat.Right]);
        Assert.Equal(Parse("SJ BJ 2"), hands[(int)Seat.Left]);
        Assert.Equal(Deck, hands[0] + hands[1] + hands[2] + p.Played);
        Assert.True(hands[(int)Seat.Left].Contains(p.Start.Bottom));
    }

    [Fact]
    public void TryBuildWorksWhenTheLandlordSitsOnTheRight()
    {
        var deal = new Deal(DealStart.New(Seat.Right, FarmerHand, Bonus));
        deal.Commit(Seat.Right, Parse("33"), TimeSpan.Zero, Evidence.Simulation);
        deal.Commit(Seat.Self, Parse("44"), TimeSpan.Zero, Evidence.Simulation);
        deal.Commit(Seat.Left, default, TimeSpan.Zero, Evidence.Simulation);
        deal.Commit(Seat.Right, default, TimeSpan.Zero, Evidence.Simulation);
        var p = deal.Current;
        Assert.Equal(Seat.Self, p.Active);
        Assert.Empty(p.Target);
        var partner = Parse("44 55 66 77 88 99 TT JJ Q");
        Assert.Equal(17, partner.Count);
        Assert.True(KnownHands.TryBuild(p, partner, out var hands, out var error), error);
        Assert.Equal(p.Hand, hands[(int)Seat.Self]);
        Assert.Equal(partner, hands[(int)Seat.Left]);
        Assert.Equal(18, hands[(int)Seat.Right].Count);
        Assert.True(hands[(int)Seat.Right].Contains(Bonus));
        Assert.Equal(Deck, hands[0] + hands[1] + hands[2] + p.Played);
    }

    [Fact]
    public void TryBuildRejectsEveryInconsistentInput()
    {
        var p = EndgamePosition(out var partner);

        Assert.False(KnownHands.TryBuild(p, Parse("78"), out _, out var error));
        Assert.Equal("count-mismatch", error);

        Assert.False(KnownHands.TryBuild(p, Parse("778"), out _, out error));
        Assert.Equal("outside-conflict", error);

        Assert.False(KnownHands.TryBuild(p, Parse("7 8 2"), out _, out error));
        Assert.Equal("bottom-conflict", error);

        Assert.False(KnownHands.TryBuild(p, Parse("7 8 9 9"), out _, out error));
        Assert.Equal("count-mismatch", error);

        var self = new Deal(DealStart.New(Seat.Self, FarmerHand + Bonus, Bonus)).Current;
        Assert.False(KnownHands.TryBuild(self, Parse("789"), out _, out error));
        Assert.Equal("not-farmer", error);

        var partial = new Position(new VersionKey(Guid.NewGuid(), 0),
            new DealStart(Seat.Left, FarmerHand, Bonus, new CardCounts(17, 17, 17), Seat.Self, null, false, 0),
            FarmerHand, new CardCounts(17, 17, 17), Seat.Self, null, [], 0, []);
        Assert.False(KnownHands.TryBuild(partial, Parse("789"), out _, out error));
        Assert.Equal("partial-history", error);
    }

    [Fact]
    public void TryBuildRejectsAPartnerHoldingAnUnplayedBonusCard()
    {
        var deal = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        deal.Commit(Seat.Left, Parse("33"), TimeSpan.Zero, Evidence.Simulation);
        deal.Commit(Seat.Right, Parse("44"), TimeSpan.Zero, Evidence.Simulation);
        var p = deal.Current;
        Assert.Equal(new CardCounts(17, 18, 15), p.Counts);
        var overlappingPlayed = Parse("33 55 66 77 88 99 TT J");
        Assert.Equal(15, overlappingPlayed.Count);
        Assert.False(KnownHands.TryBuild(p, overlappingPlayed, out _, out var error));
        Assert.Equal("outside-conflict", error);
        var touchesBottom = Parse("AAAA 55 66 77 88 99 T");
        Assert.Equal(15, touchesBottom.Count);
        Assert.False(KnownHands.TryBuild(p, touchesBottom, out _, out error));
        Assert.Equal("bottom-conflict", error);
    }

    [Fact]
    public void DeterminizerWithKnownPartnerIsExactAndIgnoresRngAndModel()
    {
        var p = EndgamePosition(out var partner);
        var first = Determinizer.Sample(p, new Random(1), null, 1, partner);
        var second = Determinizer.Sample(p, new Random(987654321), new OpponentModel(), 5, partner);
        Assert.Equal(first, second);
        Assert.Equal(p.Hand, first[(int)Seat.Self]);
        Assert.Equal(partner, first[(int)Seat.Right]);
        Assert.Equal(Parse("SJ BJ 2"), first[(int)Seat.Left]);
        Assert.Equal(Deck, first[0] + first[1] + first[2] + p.Played);
    }

    [Fact]
    public void DeterminizerWithoutKnownPartnerKeepsTheOrdinarySampling()
    {
        var deal = new Deal(DealStart.New(Seat.Left, FarmerHand, Bonus));
        deal.Commit(Seat.Left, Parse("33"), TimeSpan.Zero, Evidence.Simulation);
        deal.Commit(Seat.Right, Parse("44"), TimeSpan.Zero, Evidence.Simulation);
        var p = deal.Current;
        var implicitNull = Determinizer.Sample(p, new Random(20261227));
        var explicitNull = Determinizer.Sample(p, new Random(20261227), null, 1, null);
        Assert.Equal(implicitNull, explicitNull);
        Assert.Equal(p.Hand, implicitNull[(int)Seat.Self]);
        Assert.Equal(18, implicitNull[(int)Seat.Left].Count);
        Assert.Equal(15, implicitNull[(int)Seat.Right].Count);
        Assert.True(implicitNull[(int)Seat.Left].Contains(Bonus));
        Assert.Equal(Deck, implicitNull[0] + implicitNull[1] + implicitNull[2] + p.Played);
    }

    [Fact]
    public void DeterminizerRejectsAnInvalidKnownPartnerHand()
    {
        var p = EndgamePosition(out _);
        var ex = Assert.Throws<InvalidOperationException>(() => Determinizer.Sample(p, new Random(1), null, 1, Parse("78")));
        Assert.Contains("known partner hand invalid: count-mismatch", ex.Message);
    }

    [Fact]
    public void TianyiKnownModeHasDistinctIdentityAndWorldBudget()
    {
        var folder = ModelsFolder();
        if (folder == null) return;
        using var plain = new TianyiPolicy(folder, TianyiMode.Balanced);
        Assert.Equal("Tianyi-Balanced", plain.Identity);
        Assert.False(plain.KnownPartnerMode);
        Assert.Equal(0, plain.KnownWorlds);
        using var known = new TianyiPolicy(folder, TianyiMode.Balanced, knownPartnerMode: true);
        Assert.Equal("Tianyi-Balanced|known=partner", known.Identity);
        Assert.True(known.KnownPartnerMode);
        Assert.Equal(1, known.KnownWorlds);
        using var multi = new TianyiPolicy(folder, TianyiMode.Balanced, knownPartnerMode: true, knownWorldsForTest: 3);
        Assert.Equal(3, multi.KnownWorlds);
    }

    [Fact]
    public void TianyiKnownModeRejectsMissingOrInvalidPartnerHand()
    {
        var folder = ModelsFolder();
        if (folder == null) return;
        var p = EndgamePosition(out _);
        var moves = p.Legal();
        Assert.Equal(5, moves.Length);
        using var tianyi = new TianyiPolicy(folder, TianyiMode.Balanced, knownPartnerMode: true);

        var missing = Assert.Throws<InvalidOperationException>(() => tianyi.Choose(p, moves, CancellationToken.None));
        Assert.Equal("known partner hand missing", missing.Message);
        var missingTrace = tianyi.LastTrace;
        Assert.NotNull(missingTrace);
        Assert.True(missingTrace!.KnownMode);
        Assert.False(missingTrace.KnownInput);
        Assert.Equal("invalid-known", missingTrace.KnownSkip);
        Assert.Equal("invalid-known", missingTrace.Source);
        Assert.Equal(0, tianyi.Searches);

        tianyi.KnownPartnerHand = Parse("77");
        var invalid = Assert.Throws<InvalidOperationException>(() => tianyi.Choose(p, moves, CancellationToken.None));
        Assert.Contains("count-mismatch", invalid.Message);
        var invalidTrace = tianyi.LastTrace;
        Assert.NotNull(invalidTrace);
        Assert.True(invalidTrace!.KnownMode);
        Assert.True(invalidTrace.KnownInput);
        Assert.Equal("invalid-known", invalidTrace.KnownSkip);
        Assert.Equal(0, tianyi.Searches);
    }

    [Fact]
    public void TianyiKnownModeSearchesTheSingleExactWorld()
    {
        var folder = ModelsFolder();
        if (folder == null) return;
        var p = EndgamePosition(out var partner);
        var moves = p.Legal();
        Assert.Equal(5, moves.Length);

        using var single = new TianyiPolicy(folder, TianyiMode.Balanced, knownPartnerMode: true, knownWorldsForTest: 1);
        single.KnownPartnerHand = partner;
        var chosen = single.Choose(p, moves, CancellationToken.None);
        var report = single.LastReport;
        Assert.NotNull(report);
        Assert.Equal("pimc", report!.Note);
        Assert.Equal(1, report.Worlds);
        Assert.False(report.Fallback);
        Assert.Equal(chosen, report.Chosen);
        Assert.Equal(chosen.Cards != report.Prior.Cards, report.Overridden);
        Assert.Equal(1, single.Searches);
        Assert.Equal(0, single.Fallbacks);
        Assert.Equal(report.Candidates.Length, single.SimulatedWorlds);
        var trace = single.LastTrace;
        Assert.NotNull(trace);
        Assert.True(trace!.KnownMode);
        Assert.True(trace.KnownInput);
        Assert.True(trace.KnownUsed);
        Assert.Null(trace.KnownSkip);
        Assert.Equal("pimc", trace.Source);
        Assert.True(trace.SearchAttempted);
        Assert.False(trace.SearchFallback);
        Assert.Equal(1, trace.SearchWorlds);
        Assert.Equal(report.Prior.Cards.Ranks(descending: true).ToArray(), trace.PriorMove);
        Assert.Equal(chosen.Cards != report.Prior.Cards, trace.Overridden);

        using var multi = new TianyiPolicy(folder, TianyiMode.Balanced, knownPartnerMode: true, knownWorldsForTest: 4);
        multi.KnownPartnerHand = partner;
        var chosen4 = multi.Choose(p, moves, CancellationToken.None);
        var report4 = multi.LastReport!;
        Assert.Equal("pimc", report4.Note);
        Assert.Equal(4, report4.Worlds);
        Assert.Equal(chosen, chosen4);
        Assert.Equal(report.Scores, report4.Scores);
        Assert.Equal(4 * report.Candidates.Length, multi.SimulatedWorlds);
        Assert.True(multi.LastTrace!.KnownUsed);
    }

    [Fact]
    public void TianyiKnownModeRecordsPriorOnlyWhenTheBudgetIsTooSmall()
    {
        var folder = ModelsFolder();
        if (folder == null) return;
        var p = EndgamePosition(out var partner);
        using var tianyi = new TianyiPolicy(folder, TianyiMode.Balanced, knownPartnerMode: true, knownWorldsForTest: 1);
        tianyi.KnownPartnerHand = partner;
        var moves = p.Legal();
        var chosen = tianyi.Choose(p, moves, CancellationToken.None, TimeSpan.FromMilliseconds(100));
        Assert.Contains(chosen, moves);
        var trace = tianyi.LastTrace!;
        Assert.True(trace.KnownMode);
        Assert.True(trace.KnownInput);
        Assert.False(trace.KnownUsed);
        Assert.Equal("prior-only", trace.KnownSkip);
        Assert.Equal("prior", trace.Source);
        Assert.False(trace.SearchAttempted);
        Assert.False(trace.SearchFallback);
        Assert.Equal(0, tianyi.Searches);
    }

    [Fact]
    public void TianyiPlainModeIgnoresAKnownPartnerHand()
    {
        var folder = ModelsFolder();
        if (folder == null) return;
        var p = EndgamePosition(out _);
        using var tianyi = new TianyiPolicy(folder, TianyiMode.Balanced);
        tianyi.KnownPartnerHand = Parse("77"); // invalid on purpose: plain mode must never read it
        var moves = p.Legal();
        var chosen = tianyi.Choose(p, moves, CancellationToken.None, TimeSpan.FromMilliseconds(100));
        Assert.Contains(chosen, moves);
        var trace = tianyi.LastTrace!;
        Assert.False(trace.KnownMode);
        Assert.False(trace.KnownInput);
        Assert.False(trace.KnownUsed);
        Assert.Null(trace.KnownSkip);
        Assert.Equal("prior", trace.Source);
    }

    [Fact]
    public void MaxPayloadWithKnownPartnerPinsThePartnerAndTheLandlord()
    {
        var p = EndgamePosition(out var partner);
        var payload = MaxPolicy.Build(p, partner);
        Assert.Equal(MaxPolicy.HeroSeat(p), payload.Seat);
        Assert.Equal(2, payload.Seat);
        Assert.Equal(p.Hand, MaxPolicy.Decode(payload.Hand));
        var leftPlayed = p.History.Where(t => t.Seat == Seat.Left).Aggregate(default(Cards), (a, t) => a + t.Cards);
        var rightPlayed = p.History.Where(t => t.Seat == Seat.Right).Aggregate(default(Cards), (a, t) => a + t.Cards);
        var selfPlayed = p.History.Where(t => t.Seat == Seat.Self).Aggregate(default(Cards), (a, t) => a + t.Cards);
        Assert.Equal(partner, MaxPolicy.Decode(payload.Second) - rightPlayed);
        Assert.Equal(p.Hand, MaxPolicy.Decode(payload.Third) - selfPlayed);
        Assert.Equal(leftPlayed, MaxPolicy.Decode(payload.First));
        Assert.Equal(new[] { 3, 3, 5 }, payload.Counts);

        var again = MaxPolicy.Build(p, partner);
        Assert.Equal(JsonSerializer.Serialize(payload), JsonSerializer.Serialize(again));

        var ex = Assert.Throws<InvalidOperationException>(() => MaxPolicy.Build(p, Parse("78")));
        Assert.Contains("known partner hand invalid: count-mismatch", ex.Message);
    }

    [Fact]
    public void MaxKnownModeIdentityAppendsTheKnownTag()
    {
        var folder = FakeFolder();
        if (folder == null) return;
        try
        {
            using var plain = new MaxPolicy(folder, adp: false);
            Assert.False(plain.KnownPartnerMode);
            Assert.DoesNotContain("known=partner", plain.Identity);
            using var known = new MaxPolicy(folder, adp: false, knownPartnerMode: true);
            Assert.True(known.KnownPartnerMode);
            Assert.EndsWith("|known=partner", known.Identity);
        }
        finally { CleanupFolder(folder); }
    }

    [Fact]
    public void MaxKnownModeRejectsMissingOrInvalidPartnerHandWithoutLosingTheMove()
    {
        var folder = FakeFolder();
        if (folder == null) return;
        try
        {
            var p = EndgamePosition(out var partner);
            var moves = p.Legal();
            using var missing = new MaxPolicy(folder, adp: false, knownPartnerMode: true);
            var move = missing.Choose(p, moves, CancellationToken.None);
            Assert.Contains(move, moves);
            Assert.Equal(1, missing.Failures);
            Assert.Equal(1, missing.Fallbacks);
            Assert.Equal(0, missing.Successes);
            var trace = missing.LastTrace!;
            Assert.True(trace.KnownMode);
            Assert.False(trace.KnownInput);
            Assert.False(trace.KnownUsed);
            Assert.Equal("invalid-known", trace.KnownSkip);
            Assert.Equal("net", trace.ActualPolicy);
            Assert.Equal("net_fallback", trace.Source);
            Assert.True(trace.SearchFallback);
            Assert.Contains("known partner hand missing", trace.FallbackReason);
        }
        finally { CleanupFolder(folder); }

        folder = FakeFolder();
        if (folder == null) return;
        try
        {
            var p = EndgamePosition(out _);
            var moves = p.Legal();
            using var invalid = new MaxPolicy(folder, adp: false, knownPartnerMode: true);
            invalid.KnownPartnerHand = Parse("77");
            var move = invalid.Choose(p, moves, CancellationToken.None);
            Assert.Contains(move, moves);
            Assert.Equal(1, invalid.Failures);
            Assert.Equal(1, invalid.Fallbacks);
            var trace = invalid.LastTrace!;
            Assert.True(trace.KnownMode);
            Assert.True(trace.KnownInput);
            Assert.False(trace.KnownUsed);
            Assert.Equal("invalid-known", trace.KnownSkip);
            Assert.Equal("net", trace.ActualPolicy);
            Assert.Contains("known partner hand invalid: count-mismatch", trace.FallbackReason);
        }
        finally { CleanupFolder(folder); }
    }

    // Minimal sidecar folder mirroring MaxPolicyLifecycleTests: real HyperDou-Net
    // ONNX plus a fake Python sidecar that only answers the ready handshake.
    private static string? FakeFolder()
    {
        var folder = ModelsFolder();
        if (folder == null) return null;
        var note = Path.Combine(folder, "max/python.txt");
        var python = File.Exists(note)
            ? File.ReadLines(note).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'))
            : null;
        if (python == null || !File.Exists(python)) return null;
        var root = Path.Combine(Path.GetTempPath(), "known-hand-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "max/hyperdou"));
        Directory.CreateDirectory(Path.Combine(root, "max/weights"));
        File.Copy(Path.Combine(folder, "hyperdou.onnx"), Path.Combine(root, "hyperdou.onnx"));
        File.WriteAllText(Path.Combine(root, "max/python.txt"), python + "\n");
        foreach (var f in new[] { "doudizhu_rs.pyd", "hyperdou/__init__.py", "weights/hyperdou_net_v1.0_bf16.pt",
                     "weights/yomi_ftt_v1.0.pt", "weights/search_value_v1.0.pt" })
            File.WriteAllText(Path.Combine(root, "max", f), "");
        File.WriteAllText(Path.Combine(root, "max/max_sidecar.py"), ReadyOnlyScript);
        return root;
    }

    private static void CleanupFolder(string folder)
    {
        try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string ReadyOnlyScript = """
        import json, sys
        print(json.dumps({"ok": True, "ready": True, "protocol": 2, "objective": "wp",
            "farmer_mode": "strict_eg16", "force_search": False, "blueprint_only": False,
            "midgame_dag_requested": False, "midgame_dag_effective": False, "endgame_cards": 24,
            "conf_landlord": 0.80, "conf_farmer": 0.68, "node_budget": 30000,
            "threads_torch": 0, "threads_rayon": None, "python": "fake", "torch": "fake", "load_ms": 1.0}), flush=True)
        for line in sys.stdin:
            line = line.strip()
            if not line:
                continue
            req = json.loads(line)
            if req.get("cmd") == "quit":
                break
            if req.get("cmd") == "ping":
                print(json.dumps({"ok": True}), flush=True)
                continue
            print(json.dumps({"ok": True, "action": (req.get("legal") or [[]])[0], "stats": {"fast_bp": 1}}), flush=True)
        """;
}
