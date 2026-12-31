// SPDX-License-Identifier: AGPL-3.0-only
using System.Diagnostics;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;

namespace ReplayCheck;

public sealed class AsymGameRecord
{
    public string Arm { get; set; } = "";
    public string Orientation { get; set; } = "";
    public int LandlordSeat { get; set; }
    public int PartnerSeat { get; set; }
    public int SelfSeat { get; set; }
    public int[][] SeatHands { get; set; } = [];
    public int WinnerSeat { get; set; }
    public bool LandlordWon { get; set; }
    public bool FarmerTeamWon { get; set; }
    public int Bombs { get; set; }
    public int Mult { get; set; }
    public int UnitScore { get; set; }
    public int FarmPayoff { get; set; }
    public int Turns { get; set; }
    public int[][] Actions { get; set; } = [];
    public DecisionRecord[] SelfDecisions { get; set; } = [];
}

public sealed class AsymDealRecord
{
    public string Type { get; set; } = "deal";
    public int Seed { get; set; }
    public int Deal { get; set; }
    public int[] Deck { get; set; } = [];
    public int[] Bottom { get; set; } = [];
    public int[] H0 { get; set; } = [];
    public int[] H1 { get; set; } = [];
    public int[] H2 { get; set; } = [];
    public AsymGameRecord[] Games { get; set; } = [];
}

// Asymmetric partner test bed (PLAN_WEAK_PARTNER.md v2). Only Self's seat policy
// is swapped between base (hyper) and candidate (hyper_pa); partner and landlord
// are fixed by the scenario. Self always is a farmer holding H0, landlord holds
// H2+bottom, partner holds H1, in two orientations (landlord Left or Right).
public static class AsymArena
{
    public static (string Partner, string Landlord) ScenarioSpecs(string scenario) => scenario switch
    {
        "s1" => ("heuristic", "heuristic"),
        "s2" => ("heuristic", "hyper"),
        "s3" => ("proxy_naive", "proxy_naive"),
        "s4" => ("proxy_naive", "hyper"),
        "s5" => ("hyper", "hyper"),
        _ => throw new ArgumentException("Unknown scenario: " + scenario)
    };

    public static void Run(string folder, int deals, string scenarioRaw)
    {
        string scenario = scenarioRaw.Trim().ToLowerInvariant();
        var (partnerSpec, landlordSpec) = ScenarioSpecs(scenario);
        const string candidateSpec = "hyper_pa";
        const string baselineSpec = "hyper";

        using var partner = Arena.Create(folder, partnerSpec);
        using var landlord = Arena.Create(folder, landlordSpec);
        using var candidate = Arena.Create(folder, candidateSpec);
        using var baseline = Arena.Create(folder, baselineSpec);
        Arena.Verify(partnerSpec, partner, "partner");
        Arena.Verify(landlordSpec, landlord, "landlord");
        Arena.Verify(candidateSpec, candidate, "candidate");
        Arena.Verify(baselineSpec, baseline, "baseline");

        var seedText = Environment.GetEnvironmentVariable("ARENA_SEEDS");
        int[] seeds = string.IsNullOrWhiteSpace(seedText)
            ? [122312]
            : seedText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();
        int total = deals * seeds.Length;
        int done = 0;
        int paN = PartnerAwareHyperPolicy.ResolveN();
        int paBudget = PartnerAwareHyperPolicy.ResolveBudgetMs();
        var selfBudget = TimeSpan.FromMilliseconds(paBudget);
        Console.WriteLine($"Asym {scenario}: partner={partner.Name} landlord={landlord.Name} candidate={candidate.Name} baseline={baseline.Name} seeds=[{string.Join(",", seeds)}] dealsPerSeed={deals} N={paN} budget={paBudget}ms");

        var latencies = new Dictionary<string, List<double>>();
        var totalWatch = Stopwatch.StartNew();
        int baseWins = 0, candWins = 0, gamesTotal = 0;

        var jsonlPath = Environment.GetEnvironmentVariable("ARENA_JSONL");
        using var jsonl = string.IsNullOrWhiteSpace(jsonlPath) ? null : new JsonlWriter(jsonlPath);
        jsonl?.Write(new Dictionary<string, object?>
        {
            ["type"] = "meta", ["version"] = 3, ["scenario"] = scenario,
            ["candidate"] = candidateSpec, ["baseline"] = baselineSpec,
            ["partner"] = partnerSpec, ["landlord"] = landlordSpec,
            ["candidateName"] = candidate.Name, ["baselineName"] = baseline.Name,
            ["candidateIdentity"] = Arena.IdentityOf(candidate), ["baselineIdentity"] = Arena.IdentityOf(baseline),
            ["partnerIdentity"] = Arena.IdentityOf(partner), ["landlordIdentity"] = Arena.IdentityOf(landlord),
            ["seeds"] = seeds, ["dealsPerSeed"] = deals, ["totalDeals"] = total,
            ["env"] = new Dictionary<string, object?>
            {
                ["paN"] = paN,
                ["paBudgetMs"] = paBudget,
                ["maxBudgetMs"] = Environment.GetEnvironmentVariable("HYPERDOU_MAX_BUDGET_MS"),
                ["hyperdouThreads"] = Environment.GetEnvironmentVariable("HYPERDOU_THREADS"),
                ["rayonThreads"] = Environment.GetEnvironmentVariable("RAYON_NUM_THREADS"),
                ["ompThreads"] = Environment.GetEnvironmentVariable("OMP_NUM_THREADS"),
                ["onnxIntraOpThreads"] = 2,
            },
            ["encoding"] = new Dictionary<string, object?>
            {
                ["cards"] = "rank codes 0..14 (0=3 .. 12=2, 13=SJ, 14=BJ); actions descending (Ranks descending:true); pass=[]",
                ["blocks"] = "deck[0..17]=H0 (Self), deck[17..34]=H1 (partner), deck[34..51]=H2 (landlord base), deck[51..54]=bottom (added to landlord)",
                ["orientations"] = "L: landlord=Left(H2+bottom), partner=Right(H1), Self=Self(H0), play order Left->Right->Self; R: landlord=Right(H2+bottom), partner=Left(H1), Self=Self(H0), play order Right->Self->Left",
                ["seats"] = "actual Seat enum: 0=Self, 1=Left, 2=Right; seatHands indexed by actual Seat enum, cards descending",
                ["games"] = "2 arms [base,cand] x 2 orientations [L,R] = 4 games per deal",
                ["rules"] = "endfield-v1",
            },
            ["startedAt"] = DateTimeOffset.UtcNow.ToString("o"),
        });

        foreach (int seed in seeds)
        {
            var rand = new Random(seed);
            for (int local = 0; local < deals; local++)
            {
                var deckRanks = Cards.Deck.Ranks().ToArray();
                rand.Shuffle(deckRanks);
                var bottomRanks = deckRanks[51..];
                Cards bottom = Cards.From(bottomRanks);
                Cards h0 = Cards.From(deckRanks[..17]);
                Cards h1 = Cards.From(deckRanks[17..34]);
                Cards h2 = Cards.From(deckRanks[34..51]);
                var games = new List<AsymGameRecord>(4);
                string[] arms = ["base", "cand"];
                string[] orientations = ["L", "R"];
                foreach (var arm in arms)
                {
                    var selfPolicy = arm == "base" ? baseline : candidate;
                    foreach (var orientation in orientations)
                    {
                        var gr = PlayGame(selfPolicy, partner, landlord, arm == "cand", h0, h1, h2, bottom,
                            arm, orientation, selfBudget, latencies);
                        games.Add(gr);
                        gamesTotal++;
                        if (arm == "base") { if (gr.FarmerTeamWon) baseWins++; }
                        else { if (gr.FarmerTeamWon) candWins++; }
                    }
                }
                jsonl?.Write(new AsymDealRecord
                {
                    Seed = seed, Deal = local, Deck = deckRanks, Bottom = bottomRanks,
                    H0 = deckRanks[..17], H1 = deckRanks[17..34], H2 = deckRanks[34..51],
                    Games = games.ToArray(),
                });
                jsonl?.Flush();
                done++;
                if (done % 5 == 0 || done == total)
                    Console.WriteLine($"Deals {done}/{total} seed={seed} deal={local} elapsed {totalWatch.Elapsed.TotalSeconds:F1}s baseWins={baseWins}/{gamesTotal / 2} candWins={candWins}/{gamesTotal / 2}");
            }
        }

        jsonl?.Write(new Dictionary<string, object?>
        {
            ["type"] = "summary", ["totalDeals"] = done, ["finished"] = true,
            ["scenario"] = scenario, ["games"] = gamesTotal,
            ["baseFarmerWins"] = baseWins, ["candFarmerWins"] = candWins,
        });
        jsonl?.Flush();

        Console.WriteLine($"Asym {scenario} done: deals={done} games={gamesTotal} base farmer wins={baseWins} cand farmer wins={candWins}");
        foreach (var (key, times) in latencies.OrderBy(k => k.Key))
        {
            times.Sort();
            Console.WriteLine($"  {key,-44} n={times.Count,5} p50={times[times.Count / 2],7:F1}ms p95={times[Math.Min(times.Count - 1, (int)(times.Count * 0.95))],7:F1}ms p99={times[Math.Min(times.Count - 1, (int)(times.Count * 0.99))],7:F1}ms max={times[^1],7:F1}ms");
        }
        Console.WriteLine($"Total wall time: {totalWatch.Elapsed.TotalSeconds:F1}s");
    }

    private static AsymGameRecord PlayGame(
        ILocalPolicy selfPolicy, ILocalPolicy partnerPolicy, ILocalPolicy landlordPolicy,
        bool isCandidateArm, Cards h0, Cards h1, Cards h2, Cards bottom,
        string arm, string orientation, TimeSpan selfBudget,
        Dictionary<string, List<double>> latencies)
    {
        Seat landlordSeat = orientation == "L" ? Seat.Left : Seat.Right;
        Seat partnerSeat = orientation == "L" ? Seat.Right : Seat.Left;
        Seat[] slots = [landlordSeat, landlordSeat.Next(), landlordSeat.Next().Next()];
        var players = new ILocalPolicy[3];
        var initial = new Cards[3];
        int selfSlot = -1;
        for (int i = 0; i < 3; i++)
        {
            Seat s = slots[i];
            if (s == landlordSeat) { players[i] = landlordPolicy; initial[i] = h2 + bottom; }
            else if (s == partnerSeat) { players[i] = partnerPolicy; initial[i] = h1; }
            else { players[i] = selfPolicy; initial[i] = h0; selfSlot = i; }
        }
        if (selfSlot < 0) throw new InvalidOperationException("Self slot missing");

        var views = initial.Select((h, i) => new Deal(DealStart.New((Seat)((3 - i) % 3), h, bottom))).ToArray();
        var actions = new List<int[]>();
        var decisions = new List<DecisionRecord>();
        bool landlordWon;
        int winnerSlot;
        int n = 0;
        for (; ; n++)
        {
            int index = n % 3;
            var pos = views[index].Current;
            if (pos.Finished) throw new InvalidOperationException("Action after finish");
            var legal = pos.Legal();
            if (legal.Length == 0) throw new InvalidOperationException("No legal move");
            var engine = players[index];
            bool unique = legal.Length == 1;
            Move selected;
            double ms = 0;
            DecisionTrace? trace = null;
            if (unique)
            {
                selected = legal[0];
            }
            else
            {
                bool isSelf = index == selfSlot;
                var now = Stopwatch.GetTimestamp();
                selected = engine.Choose(pos, legal, CancellationToken.None, isSelf ? selfBudget : null);
                ms = Stopwatch.GetElapsedTime(now).TotalMilliseconds;
                if (!latencies.TryGetValue($"{arm}/{engine.Name}/{index}", out var times))
                    latencies[$"{arm}/{engine.Name}/{index}"] = times = [];
                times.Add(ms);
                if (isSelf && isCandidateArm) trace = (engine as ITraceablePolicy)?.LastTrace;
            }
            if (!legal.Contains(selected)) throw new InvalidOperationException("Illegal move: " + engine.Name);
            if (index == selfSlot)
                decisions.Add(DecisionRecord.From(n, index, pos, legal, selected, ms, unique, engine, trace));
            actions.Add(selected.Cards.Ranks(descending: true).ToArray());
            for (int i = 0; i < 3; i++)
            {
                var state = views[i].Current;
                views[i].Commit(state.Active, selected.Cards, TimeSpan.FromSeconds(n), Evidence.Simulation);
            }
            if (views[index].Current.Finished)
            {
                landlordWon = views[0].Current.Won == true;
                var c = views[0].Current.Counts;
                winnerSlot = c.Self == 0 ? 0 : c.Left == 0 ? 1 : 2;
                n++;
                break;
            }
        }
        int bombs = SimTable.BombCount(views[0].Current.History);
        int mult = 1 << Math.Min(bombs, 5);
        bool farmerWon = !landlordWon;
        int payoff = farmerWon ? mult : -mult;
        Cards landlordHand = h2 + bottom;
        int[][] seatHands =
        [
            h0.Ranks(descending: true).ToArray(),
            (orientation == "L" ? landlordHand : h1).Ranks(descending: true).ToArray(),
            (orientation == "L" ? h1 : landlordHand).Ranks(descending: true).ToArray(),
        ];
        return new AsymGameRecord
        {
            Arm = arm,
            Orientation = orientation,
            LandlordSeat = (int)landlordSeat,
            PartnerSeat = (int)partnerSeat,
            SelfSeat = (int)Seat.Self,
            SeatHands = seatHands,
            WinnerSeat = (int)slots[winnerSlot],
            LandlordWon = landlordWon,
            FarmerTeamWon = farmerWon,
            Bombs = bombs,
            Mult = mult,
            UnitScore = payoff,
            FarmPayoff = payoff,
            Turns = n,
            Actions = actions.ToArray(),
            SelfDecisions = decisions.ToArray(),
        };
    }
}
