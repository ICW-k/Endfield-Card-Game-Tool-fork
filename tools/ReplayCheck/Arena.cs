// SPDX-License-Identifier: AGPL-3.0-only
using System.Diagnostics;
using System.Text.Json;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;

namespace ReplayCheck;

// Matched-deal arena for comparing local policies without video input.
// Four games per deal: candidate as landlord, candidate as both farmers,
// candidate as either single farmer with the baseline as partner.
//
// v2 (after PLAN_TOP23_REVIEW): every candidate decision is recorded with a
// structured trace, every game stores its full action sequence, and ARENA_JSONL
// writes one self-contained line per deal (deck + 4 games + per-deal scores)
// plus a meta line and a summary footer. Single-seat scoring follows Scoring:
// Td = 2*u0 + u2 + u3, Yd = Td/3 (landlord weight applied exactly once).
public static class Arena
{
    public static readonly string[] DeterministicSpecs = ["hyper", "heuristic", "douzero_wp", "douzero_adp"];

    public static void Run(string folder, int deals, string candidateSpec, string baselineSpec = "hyper")
    {
        var candSpec = candidateSpec.Trim().ToLowerInvariant();
        var baseSpec = baselineSpec.Trim().ToLowerInvariant();
        using var candidate = Create(folder, candSpec);
        using var baseline = Create(folder, baseSpec);
        Verify(candSpec, candidate, "candidate");
        Verify(baseSpec, baseline, "baseline");

        var seedText = Environment.GetEnvironmentVariable("ARENA_SEEDS");
        int[] seeds = string.IsNullOrWhiteSpace(seedText)
            ? [122312]
            : seedText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();
        int total = deals * seeds.Length;
        int done = 0;
        Console.WriteLine($"Candidate: {candidate.Name} vs baseline: {baseline.Name}  seeds=[{string.Join(",", seeds)}] dealsPerSeed={deals}");

        int[] wins = new int[4], games = new int[4];
        double[] adp = new double[4], bombWins = new double[4];
        var latencies = new Dictionary<string, List<double>>();
        var totalWatch = Stopwatch.StartNew();

        var jsonlPath = Environment.GetEnvironmentVariable("ARENA_JSONL");
        using var jsonl = string.IsNullOrWhiteSpace(jsonlPath) ? null : new JsonlWriter(jsonlPath);
        jsonl?.Write(new Dictionary<string, object?>
        {
            ["type"] = "meta", ["version"] = 2, ["scoring"] = Scoring.Version,
            ["candidate"] = candSpec, ["baseline"] = baseSpec,
            ["candidateName"] = candidate.Name, ["baselineName"] = baseline.Name,
            ["candidateIdentity"] = IdentityOf(candidate), ["baselineIdentity"] = IdentityOf(baseline),
            ["seeds"] = seeds, ["dealsPerSeed"] = deals, ["totalDeals"] = total,
            ["env"] = new Dictionary<string, object?>
            {
                ["maxBudgetMs"] = Environment.GetEnvironmentVariable("HYPERDOU_MAX_BUDGET_MS"),
                ["hyperdouThreads"] = Environment.GetEnvironmentVariable("HYPERDOU_THREADS"),
                ["rayonThreads"] = Environment.GetEnvironmentVariable("RAYON_NUM_THREADS"),
                ["ompThreads"] = Environment.GetEnvironmentVariable("OMP_NUM_THREADS"),
                ["onnxIntraOpThreads"] = 2,
            },
            ["encoding"] = new Dictionary<string, object?>
            {
                ["cards"] = "rank codes 0..14 (0=3 .. 12=2, 13=SJ, 14=BJ); actions descending (Ranks descending:true); pass=[]",
                ["order"] = "turn index i acts at player i%3; player 0 is landlord; hands=[deck[0..17],deck[17..34],deck[34..51]]; bottom=deck[51..54] (added to player 0 only)",
                ["rules"] = "endfield-v1",
            },
            ["sidecars"] = new Dictionary<string, object?> { ["candidate"] = ReadyOf(candidate), ["baseline"] = ReadyOf(baseline) },
            ["startedAt"] = DateTimeOffset.UtcNow.ToString("o"),
        });

        long tdSum = 0;
        bool deterministicControl = candSpec == baseSpec && DeterministicSpecs.Contains(candSpec);
        foreach (int seed in seeds)
        {
            var rand = new Random(seed);
            for (int local = 0; local < deals; local++)
            {
                var deckRanks = Cards.Deck.Ranks().ToArray();
                rand.Shuffle(deckRanks);
                var bottom = Cards.From(deckRanks[51..]);
                Cards[] initial =
                [
                    Cards.From(deckRanks[..17]) + bottom,
                    Cards.From(deckRanks[17..34]),
                    Cards.From(deckRanks[34..51])
                ];
                var gameRecords = new GameRecord[4];
                int td = 0;
                for (int variant = 0; variant < 4; variant++)
                {
                    ILocalPolicy[] players = variant switch
                    {
                        0 => [candidate, baseline, baseline],
                        1 => [baseline, candidate, candidate],
                        2 => [baseline, candidate, baseline],
                        _ => [baseline, baseline, candidate]
                    };
                    bool[] isCandidate = variant switch
                    {
                        0 => [true, false, false],
                        1 => [false, true, true],
                        2 => [false, true, false],
                        _ => [false, false, true]
                    };
                    var gr = PlayGame(players, isCandidate, initial, bottom, variant, latencies);
                    gameRecords[variant] = gr;

                    games[variant]++;
                    if (gr.CandidateWon) wins[variant]++;
                    adp[variant] += gr.CandidateWon ? gr.Mult : -gr.Mult;
                    if (gr.Bombs > 0 && gr.CandidateWon) bombWins[variant]++;
                    td += variant switch { 0 => 2 * gr.UnitScore, 2 => gr.UnitScore, 3 => gr.UnitScore, _ => 0 };
                }
                if (deterministicControl)
                    CheckDeterministicControl(gameRecords, seed, local);

                jsonl?.Write(new DealRecord
                {
                    Seed = seed, Deal = local, Deck = deckRanks, Bottom = deckRanks[51..],
                    Hands = [deckRanks[..17], deckRanks[17..34], deckRanks[34..51]],
                    Td = td, Yd = td / 3.0, Games = gameRecords,
                });
                jsonl?.Flush();
                tdSum += td;
                done++;
                if (done % 5 == 0 || done == total)
                    Console.WriteLine($"Deals {done}/{total} seed={seed} deal={local}  elapsed {totalWatch.Elapsed.TotalSeconds:F1}s  " +
                        $"wins L={wins[0]}/{games[0]} F2={wins[1]}/{games[1]} F1={wins[2] + wins[3]}/{games[2] + games[3]}");
            }
        }
        jsonl?.Write(new Dictionary<string, object?>
        {
            ["type"] = "summary", ["totalDeals"] = done, ["finished"] = true,
            ["wins"] = wins, ["games"] = games,
            ["legacyTeamAdp"] = adp, ["tdSum"] = tdSum, ["ydMean"] = tdSum / (3.0 * Math.Max(1, done)),
        });
        jsonl?.Flush();

        Console.WriteLine($"Candidate: {candidate.Name} vs baseline: {baseline.Name}");
        Console.WriteLine($"Total candidate team wins: {wins.Sum()}/{games.Sum()} = {100.0 * wins.Sum() / Math.Max(1, games.Sum()):F2}%");
        Console.WriteLine($"  As landlord            : {wins[0]}/{games[0]} = {100.0 * wins[0] / Math.Max(1, games[0]):F2}%  ADP/game {adp[0] / Math.Max(1, games[0]):F3}");
        Console.WriteLine($"  As both farmers        : {wins[1]}/{games[1]} = {100.0 * wins[1] / Math.Max(1, games[1]):F2}%  ADP/game {adp[1] / Math.Max(1, games[1]):F3}");
        Console.WriteLine($"  As single farmer (L/R) : {wins[2]}/{games[2]} + {wins[3]}/{games[3]} = {100.0 * (wins[2] + wins[3]) / Math.Max(1, games[2] + games[3]):F2}%  ADP/game {(adp[2] + adp[3]) / Math.Max(1, games[2] + games[3]):F3}");
        Console.WriteLine($"  Bomb games won         : {bombWins.Sum():F0}  overall ADP/game {adp.Sum() / Math.Max(1, games.Sum()):F3}");
        Console.WriteLine($"  Seat proxy             : TdSum={tdSum}  mean(Yd)={tdSum / (3.0 * Math.Max(1, done)):F4}  deals={done}");
        if (candidate is TianyiPolicy tianyi)
            Console.WriteLine($"  Search: calls={tianyi.Searches} overrides={tianyi.Overrides} fallbacks={tianyi.Fallbacks} evaluatedWorlds={tianyi.SimulatedWorlds}");
        if (candidate is MaxPolicy max)
            Console.WriteLine($"  Max: calls={max.Calls} unique={max.Unique} finish={max.FinishShortcuts} lazy={max.LazySpinShortcuts} requests={max.Requests} ok={max.Successes} failures={max.Failures} fallbacks={max.Fallbacks} decisions={max.Decisions} endgameSearch={max.EndgameSearches} dagSearch={max.DagSearches} overrides={max.Overrides}");
        if (candidate is HybridMaxPolicy hybrid)
        {
            var m = hybrid.InnerMax;
            Console.WriteLine($"  Hybrid: decisions={hybrid.Decisions} delegated={hybrid.Delegated} gateNotLandlord={hybrid.GateNotLandlord} gateOverCards={hybrid.GateOverCards} gateLowBudget={hybrid.GateLowBudget} gateIncomplete={hybrid.GateIncomplete} gateUnique={hybrid.GateUnique} maxSuccess={hybrid.MaxSuccess} maxFallback={hybrid.MaxFallback} " +
                              $"innerRequests={m.Requests} innerSuccesses={m.Successes} innerFailures={m.Failures} innerFallbacks={m.Fallbacks} innerEndgame={m.EndgameSearches} innerDag={m.DagSearches} innerOverrides={m.Overrides}");
        }
        foreach (var (key, times) in latencies.OrderBy(k => k.Key))
        {
            times.Sort();
            Console.WriteLine($"  {key,-34} n={times.Count,5} p50={times[times.Count / 2],7:F1}ms p95={times[Math.Min(times.Count - 1, (int)(times.Count * 0.95))],7:F1}ms max={times[^1],7:F1}ms");
        }
        Console.WriteLine($"Total wall time: {totalWatch.Elapsed.TotalSeconds:F1}s");
    }

    private static GameRecord PlayGame(ILocalPolicy[] players, bool[] isCandidate, Cards[] initial, Cards bottom, int variant,
        Dictionary<string, List<double>> latencies)
    {
        var views = initial.Select((h, i) => new Deal(DealStart.New((Seat)((3 - i) % 3), h, bottom))).ToArray();
        var actions = new List<int[]>();
        var decisions = new List<DecisionRecord>();
        bool landlordWon = false;
        int n = 0;
        for (; ; n++)
        {
            int index = n % 3;
            var pos = views[index].Current;
            var legal = pos.Legal();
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
                var now = Stopwatch.GetTimestamp();
                selected = engine.Choose(pos, legal, CancellationToken.None);
                ms = Stopwatch.GetElapsedTime(now).TotalMilliseconds;
                if (!latencies.TryGetValue($"{engine.Name} / {index}", out var times)) latencies[$"{engine.Name} / {index}"] = times = [];
                times.Add(ms);
                if (isCandidate[index]) trace = (engine as ITraceablePolicy)?.LastTrace;
            }
            if (!legal.Contains(selected)) throw new InvalidOperationException("Illegal move: " + engine.Name);
            if (isCandidate[index])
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
                break;
            }
        }
        int bombs = SimTable.BombCount(views[0].Current.History);
        int mult = 1 << Math.Min(bombs, 5);
        bool candidateWon = variant == 0 ? landlordWon : !landlordWon;
        int unit = Scoring.Unit(candidateWon, bombs);
        int? seatScore = Scoring.SeatScore(variant, unit);
        int controlled = Scoring.ControlledScore(variant, unit);
        return new GameRecord
        {
            Variant = variant,
            CandidateSeats = Scoring.CandidateSeats(variant),
            CandidateWon = candidateWon,
            LandlordWon = landlordWon,
            Bombs = bombs,
            Mult = mult,
            UnitScore = unit,
            SeatScore = seatScore,
            ControlledScore = controlled,
            Turns = n + 1,
            Actions = actions.ToArray(),
            CandidateDecisions = decisions.ToArray(),
        };
    }

    private static void CheckDeterministicControl(GameRecord[] games, int seed, int deal)
    {
        var a0 = games[0].Actions;
        for (int v = 1; v < 4; v++)
        {
            var g = games[v];
            if (g.Bombs != games[0].Bombs || g.LandlordWon != games[0].LandlordWon || !ActionsEqual(a0, g.Actions))
                throw new InvalidOperationException($"Deterministic control mismatch at seed={seed} deal={deal} variant={v}");
        }
    }

    public static bool ActionsEqual(int[][] a, int[][] b)
    {
        if (a.Length != b.Length) return false;
        for (int i = 0; i < a.Length; i++)
        {
            if (a[i].Length != b[i].Length) return false;
            for (int j = 0; j < a[i].Length; j++) if (a[i][j] != b[i][j]) return false;
        }
        return true;
    }

    public static string IdentityOf(ILocalPolicy p) => p is IVerifiedPolicy v ? v.Identity : p.Name;

    public static object? ReadyOf(ILocalPolicy p)
    {
        if (p is not IVerifiedPolicy v || string.IsNullOrEmpty(v.ReadyInfoJson)) return null;
        using var doc = JsonDocument.Parse(v.ReadyInfoJson);
        return doc.RootElement.Clone();
    }

    private static string MaxId(string objective, int bp, int force, string farmer, int dag) =>
        $"HyperDou-Max|objective={objective}|bp={bp}|force={force}|farmer={farmer}|dag={dag}|eg=24|conf=0.80/0.68|nodes=30000";

    private static string HybridId(string inner) => $"Hybrid-Max|inner={inner}|maxCards=24|minBudgetMs=700";

    public static string ExpectedIdentity(string spec)
    {
        string wp = MaxId("wp", 0, 0, "strict_eg16", 0), wpBp = MaxId("wp", 1, 0, "strict_eg16", 0);
        string wpFull = MaxId("wp", 0, 0, "full", 0);
        string adp = MaxId("adp", 0, 0, "strict_eg16", 0), adpBp = MaxId("adp", 1, 0, "strict_eg16", 0);
        string adpFull = MaxId("adp", 0, 0, "full", 0);
        return spec switch
        {
            "hyper" => "HyperDou-Net",
            "hyper_joint" => "HyperDou-Net|decode=joint",
            "hyper_pa" => PartnerAwareHyperPolicy.ExpectedIdentityFromEnv(),
            "heuristic" => "Heuristic",
            "proxy_naive" => "Proxy-Naive",
            "douzero_wp" => "DouZero-WP",
            "douzero_adp" => "DouZero-ADP",
            "tianyi1" => "Tianyi-Balanced",
            "tianyi1_known" => "Tianyi-Balanced|known=partner",
            "tianyi2" => "Tianyi-Strong",
            "tianyi3" => "Tianyi-Score",
            "max_wp" => wp,
            "max_wp_known" => wp + "|known=partner",
            "max_wp_full" => wpFull,
            "max_wp_force" => MaxId("wp", 0, 1, "full", 0),
            "max_wp_dag" => MaxId("wp", 0, 1, "full", 1),
            "max_bp" => wpBp,
            "max_adp" => adp,
            "max_adp_full" => adpFull,
            "max_adp_force" => MaxId("adp", 0, 1, "full", 0),
            "max_adp_bp" => adpBp,
            "max_wp_hybrid" => HybridId(wp),
            "max_adp_hybrid" => HybridId(adp),
            "max_wp_hybrid_bp" => HybridId(wpBp),
            "max_adp_hybrid_bp" => HybridId(adpBp),
            _ => throw new ArgumentException("Unknown policy spec: " + spec)
        };
    }

    public static void Verify(string spec, ILocalPolicy policy, string role)
    {
        var expected = ExpectedIdentity(spec);
        var actual = IdentityOf(policy);
        if (!string.Equals(expected, actual, StringComparison.Ordinal))
            throw new InvalidOperationException($"{role} spec '{spec}' resolved to identity '{actual}', expected '{expected}'.");
    }

    public static ILocalPolicy Create(string folder, string spec) => spec switch
    {
        "hyper" => new HyperDouPolicy(Path.Combine(folder, "hyperdou.onnx")),
        "hyper_joint" => new HyperDouPolicy(Path.Combine(folder, "hyperdou.onnx"), jointDecode: true),
        "hyper_pa" => new PartnerAwareHyperPolicy(new HyperDouPolicy(Path.Combine(folder, "hyperdou.onnx"))),
        "heuristic" => new HeuristicPolicy(),
        "proxy_naive" => new ProxyNaivePolicy(),
        "douzero_wp" => new DouZeroPolicy(folder, "douzero_WP"),
        "douzero_adp" => new DouZeroPolicy(folder, "douzero_ADP"),
        "tianyi1" => new TianyiPolicy(folder, TianyiMode.Balanced),
        "tianyi1_known" => new TianyiPolicy(folder, TianyiMode.Balanced, knownPartnerMode: true),
        "tianyi2" => new TianyiPolicy(folder, TianyiMode.Strong),
        "tianyi3" => new TianyiPolicy(folder, TianyiMode.Score),
        "max_wp" => new MaxPolicy(folder, adp: false),
        "max_wp_known" => new MaxPolicy(folder, adp: false, knownPartnerMode: true),
        "max_adp" => new MaxPolicy(folder, adp: true),
        // Experiment variants: farmers also search (official "full" mode), and optionally every
        // decision is searched instead of short-circuiting on blueprint confidence.
        "max_wp_full" => new MaxPolicy(folder, adp: false, "--farmer-mode full"),
        "max_adp_full" => new MaxPolicy(folder, adp: true, "--farmer-mode full"),
        "max_wp_force" => new MaxPolicy(folder, adp: false, "--farmer-mode full --force-search"),
        "max_adp_force" => new MaxPolicy(folder, adp: true, "--farmer-mode full --force-search"),
        "max_wp_dag" => new MaxPolicy(folder, adp: false, "--farmer-mode full --force-search --midgame-dag"),
        // Blueprint-only dry runs: isolate history-replay + chain decoding without any search.
        "max_bp" => new MaxPolicy(folder, adp: false, "--blueprint-only"),
        "max_adp_bp" => new MaxPolicy(folder, adp: true, "--blueprint-only"),
        // Top-3 gate: resident Net, Max only for the landlord with <=24 cards left.
        "max_wp_hybrid" => new HybridMaxPolicy(folder, adp: false),
        "max_adp_hybrid" => new HybridMaxPolicy(folder, adp: true),
        "max_wp_hybrid_bp" => new HybridMaxPolicy(folder, adp: false, maxExtraArgs: "--blueprint-only"),
        "max_adp_hybrid_bp" => new HybridMaxPolicy(folder, adp: true, maxExtraArgs: "--blueprint-only"),
        _ => throw new ArgumentException("Unknown policy spec: " + spec)
    };
}
