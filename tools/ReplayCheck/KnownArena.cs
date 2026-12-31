// SPDX-License-Identifier: AGPL-3.0-only
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;

namespace ReplayCheck;

public sealed class KnownSearchEvidence
{
    public bool Attempted { get; set; }
    public int? Worlds { get; set; }
    public int? Candidates { get; set; }
    public int[]? PriorMove { get; set; }
    public bool Overridden { get; set; }
    public bool Fallback { get; set; }
}

public sealed class KnownTraceRecord
{
    public string? RequestedPolicy { get; set; }
    public string? ActualPolicy { get; set; }
    public string? FallbackReason { get; set; }
    public string? Source { get; set; }
    public string? Note { get; set; }
    public bool RequestSent { get; set; }
    public int ProcessGeneration { get; set; }
    public int? BudgetMs { get; set; }
    public int? RequestCapMs { get; set; }
    public double? ElapsedMs { get; set; }
    public int? LegalCountEffective { get; set; }
    public bool? FinishPython { get; set; }
    public bool? EgUnknown { get; set; }
    public bool SearchAttempted { get; set; }
    public bool EgTried { get; set; }
    public bool DagTried { get; set; }
    public bool EgOverride { get; set; }
    public bool DagOverride { get; set; }
    public int[]? BpMove { get; set; }
    public double? BpTopP { get; set; }
    public bool KnownMode { get; set; }
    public bool KnownInput { get; set; }
    public bool KnownUsed { get; set; }
    public string? KnownSkip { get; set; }
    public bool? SidecarKnownWorld { get; set; }
    public bool? SidecarKnownWorldUsed { get; set; }
    public string? SidecarKnownSkip { get; set; }
    public int[]? PriorMove { get; set; }
    public int? SearchWorlds { get; set; }
    public int? SearchCandidates { get; set; }
    public bool? SearchFallback { get; set; }
    public bool? Overridden { get; set; }

    public static KnownTraceRecord? From(DecisionTrace? t) => t == null ? null : new KnownTraceRecord
    {
        RequestedPolicy = t.RequestedPolicy,
        ActualPolicy = t.ActualPolicy,
        FallbackReason = t.FallbackReason,
        Source = t.Source,
        Note = t.Note,
        RequestSent = t.RequestSent,
        ProcessGeneration = t.ProcessGeneration,
        BudgetMs = t.BudgetMs,
        RequestCapMs = t.RequestCapMs,
        ElapsedMs = t.ElapsedMs,
        LegalCountEffective = t.LegalCountEffective,
        FinishPython = t.FinishPython,
        EgUnknown = t.EgUnknown,
        SearchAttempted = t.SearchAttempted,
        EgTried = t.EgTried,
        DagTried = t.DagTried,
        EgOverride = t.EgOverride,
        DagOverride = t.DagOverride,
        BpMove = t.BpMove,
        BpTopP = t.BpTopP,
        KnownMode = t.KnownMode,
        KnownInput = t.KnownInput,
        KnownUsed = t.KnownUsed,
        KnownSkip = t.KnownSkip,
        SidecarKnownWorld = t.SidecarKnownWorld,
        SidecarKnownWorldUsed = t.SidecarKnownWorldUsed,
        SidecarKnownSkip = t.SidecarKnownSkip,
        PriorMove = t.PriorMove,
        SearchWorlds = t.SearchWorlds,
        SearchCandidates = t.SearchCandidates,
        SearchFallback = t.SearchFallback,
        Overridden = t.Overridden,
    };
}

public sealed class KnownDecisionRecord
{
    public int Turn { get; set; }
    [JsonPropertyName("seat")]
    public int SeatIndex { get; set; }
    public string Role { get; set; } = "";
    public string Engine { get; set; } = "";
    public string Shortcut { get; set; } = "";
    public double Ms { get; set; }
    public int LegalCountHost { get; set; }
    public bool Unique { get; set; }
    public int[] FinalMove { get; set; } = [];
    public int[]? OracleHand { get; set; }
    public bool OracleValid { get; set; }
    public bool KnownInput { get; set; }
    public bool KnownUsed { get; set; }
    public string? KnownSkip { get; set; }
    public KnownSearchEvidence? Search { get; set; }
    public KnownTraceRecord? Trace { get; set; }
}

public sealed class KnownGameRecord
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
    public KnownDecisionRecord[] SelfDecisions { get; set; } = [];
}

public sealed class KnownDealRecord
{
    public string Type { get; set; } = "deal";
    public int Seed { get; set; }
    public int Deal { get; set; }
    public int[] Deck { get; set; } = [];
    public int[] Bottom { get; set; } = [];
    public int[] H0 { get; set; } = [];
    public int[] H1 { get; set; } = [];
    public int[] H2 { get; set; } = [];
    public KnownGameRecord[] Games { get; set; } = [];
}

// Known-partner hand test bed (PLAN_ASSIST_KNOWN_PHASE2.md §3). Same deal/seat
// protocol as AsymArena; two arms (base=net, cand=candidate spec). Only the
// candidate instance in the known-candidate *and* cand arm is ever handed the
// partner's exact remaining hand (oracle), immediately before each non-unique
// Self decision and cleared right afterwards.
public static class KnownArena
{
    public static readonly string[] CandidateSpecs = ["max_wp_known", "tianyi1_known", "max_wp", "tianyi1"];

    public static bool IsKnownSpec(string spec) => spec is "max_wp_known" or "tianyi1_known";

    public static bool IsCandidateSpec(string spec) => CandidateSpecs.Contains(spec);

    public static string[] ModelFilePaths =>
    [
        "hyperdou.onnx",
        "max/max_sidecar.py",
        "max/hyperdou/pub_mmd_dls.py",
        "max/hyperdou/max_player.py",
        "max/doudizhu_rs.pyd",
        "max/weights/hyperdou_net_v1.0_bf16.pt",
        "max/weights/yomi_ftt_v1.0.pt",
        "max/weights/search_value_v1.0.pt",
        "douzero_WP/landlord.onnx",
        "douzero_WP/landlord_up.onnx",
        "douzero_WP/landlord_down.onnx",
    ];

    public static void Run(string folder, int deals, string scenarioRaw, string candidateRaw, string baselineRaw = "hyper")
    {
        string scenario = scenarioRaw.Trim().ToLowerInvariant();
        string candidateSpec = candidateRaw.Trim().ToLowerInvariant();
        string baselineSpec = baselineRaw.Trim().ToLowerInvariant();
        if (!IsCandidateSpec(candidateSpec)) throw new ArgumentException("Unknown known-arena candidate spec: " + candidateSpec);
        if (baselineSpec != "hyper") throw new ArgumentException("arena-known baseline must be hyper");
        var (partnerSpec, landlordSpec) = AsymArena.ScenarioSpecs(scenario);
        if (deals <= 0) throw new ArgumentException("deals must be positive");

        // Frozen environment: reject Tianyi/diagnostic overrides and pin Max/host
        // thread counts (PLAN_ASSIST_KNOWN_PHASE2.md §2.3, §3.1).
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            string key = e.Key?.ToString() ?? "";
            if (key.StartsWith("TIANYI_", StringComparison.Ordinal) || key == "MAX_DEBUG")
                throw new InvalidOperationException("arena-known refuses to run with " + key + " set");
        }
        Environment.SetEnvironmentVariable("HYPERDOU_MAX_BUDGET_MS", "4000");
        Environment.SetEnvironmentVariable("HYPERDOU_THREADS", "5");
        Environment.SetEnvironmentVariable("RAYON_NUM_THREADS", "5");
        Environment.SetEnvironmentVariable("OMP_NUM_THREADS", "5");
        Environment.SetEnvironmentVariable("MAX_DEBUG", null);

        var seedText = Environment.GetEnvironmentVariable("ARENA_SEEDS");
        int[] seeds = string.IsNullOrWhiteSpace(seedText)
            ? [122312]
            : seedText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();
        if (seeds.Length != 1) throw new ArgumentException("arena-known requires exactly one seed per process");
        int seed = seeds[0];
        bool knownCandidate = IsKnownSpec(candidateSpec);

        using var partner = Arena.Create(folder, partnerSpec);
        using var landlord = Arena.Create(folder, landlordSpec);
        using var candidate = Arena.Create(folder, candidateSpec);
        using var baseline = Arena.Create(folder, baselineSpec);
        Arena.Verify(partnerSpec, partner, "partner");
        Arena.Verify(landlordSpec, landlord, "landlord");
        Arena.Verify(candidateSpec, candidate, "candidate");
        Arena.Verify(baselineSpec, baseline, "baseline");
        if (baseline is MaxPolicy or TianyiPolicy) throw new InvalidOperationException("baseline must not be a search engine");

        var selfBudget = TimeSpan.FromMilliseconds(4000);
        Console.WriteLine($"Known {scenario}: partner={partner.Name} landlord={landlord.Name} candidate={candidate.Name} ({candidateSpec}, known={knownCandidate}) baseline={baseline.Name} seed={seed} dealsPerSeed={deals}");

        var latencies = new Dictionary<string, List<double>>();
        var totalWatch = Stopwatch.StartNew();
        int baseWins = 0, candWins = 0, gamesTotal = 0;

        var jsonlPath = Environment.GetEnvironmentVariable("ARENA_JSONL");
        using var jsonl = string.IsNullOrWhiteSpace(jsonlPath) ? null : new JsonlWriter(jsonlPath);
        jsonl?.Write(new Dictionary<string, object?>
        {
            ["type"] = "meta", ["version"] = 1, ["command"] = "arena-known", ["scenario"] = scenario,
            ["candidate"] = candidateSpec, ["baseline"] = baselineSpec, ["knownCandidate"] = knownCandidate,
            ["candidateName"] = candidate.Name, ["baselineName"] = baseline.Name,
            ["candidateIdentity"] = Arena.IdentityOf(candidate), ["baselineIdentity"] = Arena.IdentityOf(baseline),
            ["partner"] = partnerSpec, ["landlord"] = landlordSpec,
            ["partnerIdentity"] = Arena.IdentityOf(partner), ["landlordIdentity"] = Arena.IdentityOf(landlord),
            ["seeds"] = seeds, ["dealsPerSeed"] = deals, ["totalDeals"] = deals,
            ["env"] = new Dictionary<string, object?>
            {
                ["maxBudgetMs"] = Environment.GetEnvironmentVariable("HYPERDOU_MAX_BUDGET_MS"),
                ["hyperdouThreads"] = Environment.GetEnvironmentVariable("HYPERDOU_THREADS"),
                ["rayonThreads"] = Environment.GetEnvironmentVariable("RAYON_NUM_THREADS"),
                ["ompThreads"] = Environment.GetEnvironmentVariable("OMP_NUM_THREADS"),
                ["onnxIntraOpThreads"] = 2,
            },
            ["resolved"] = new Dictionary<string, object?>
            {
                ["max"] = candidate is MaxPolicy max ? ResolvedMax(max) : null,
                ["tianyi"] = candidate is TianyiPolicy tianyi ? ResolvedTianyi(tianyi) : null,
                ["modelFiles"] = ModelFiles(folder),
            },
            ["encoding"] = new Dictionary<string, object?>
            {
                ["cards"] = "rank codes 0..14 (0=3 .. 12=2, 13=SJ, 14=BJ); actions descending (Ranks descending:true); pass=[]",
                ["blocks"] = "deck[0..17]=H0 (Self), deck[17..34]=H1 (partner), deck[34..51]=H2 (landlord base), deck[51..54]=bottom (added to landlord)",
                ["orientations"] = "L: landlord=Left(H2+bottom), partner=Right(H1), Self=Self(H0), play order Left->Right->Self; R: landlord=Right(H2+bottom), partner=Left(H1), Self=Self(H0), play order Right->Self->Left",
                ["seats"] = "actual Seat enum: 0=Self, 1=Left, 2=Right; seatHands indexed by actual Seat enum, cards descending",
                ["arms"] = "2 arms [base,cand] x 2 orientations [L,R] = 4 games per deal; base is always HyperDou-Net without oracle; cand is the candidate spec",
                ["oracle"] = "cand known arm only: oracleHand = H1 - partner played before the decision; injected as KnownPartnerHand immediately before Choose and cleared after; unique decisions never call the engine",
                ["rules"] = "endfield-v1",
            },
            ["startedAt"] = DateTimeOffset.UtcNow.ToString("o"),
        });

        var acc = new FlagCounts();
        foreach (var _ in new[] { seed })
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
                var games = new List<KnownGameRecord>(4);
                foreach (var arm in new[] { "base", "cand" })
                {
                    var selfPolicy = arm == "base" ? baseline : candidate;
                    foreach (var orientation in new[] { "L", "R" })
                    {
                        var gr = PlayGame(selfPolicy, partner, landlord, arm == "cand" && knownCandidate,
                            h0, h1, h2, bottom, arm, orientation, selfBudget, latencies);
                        games.Add(gr);
                        gamesTotal++;
                        if (arm == "base") { if (gr.FarmerTeamWon) baseWins++; }
                        else { if (gr.FarmerTeamWon) candWins++; }
                        acc.Add(gr);
                    }
                }
                jsonl?.Write(new KnownDealRecord
                {
                    Seed = seed, Deal = local, Deck = deckRanks, Bottom = bottomRanks,
                    H0 = deckRanks[..17], H1 = deckRanks[17..34], H2 = deckRanks[34..51],
                    Games = games.ToArray(),
                });
                jsonl?.Flush();
                if ((local + 1) % 5 == 0 || local + 1 == deals)
                    Console.WriteLine($"Deals {local + 1}/{deals} seed={seed} deal={local} elapsed {totalWatch.Elapsed.TotalSeconds:F1}s baseWins={baseWins}/{gamesTotal / 2} candWins={candWins}/{gamesTotal / 2}");
            }
        }

        var reconcile = acc.ToDictionary(candidate);
        jsonl?.Write(new Dictionary<string, object?>
        {
            ["type"] = "summary", ["totalDeals"] = deals, ["finished"] = true,
            ["scenario"] = scenario, ["games"] = gamesTotal,
            ["baseFarmerWins"] = baseWins, ["candFarmerWins"] = candWins,
            ["reconcile"] = reconcile,
        });
        jsonl?.Flush();

        Console.WriteLine($"Known {scenario} done: deals={deals} games={gamesTotal} base farmer wins={baseWins} cand farmer wins={candWins}");
        Console.WriteLine($"  knownUsed={acc.CandKnownUsed} knownNonUnique={acc.CandKnownNonUnique} oracleValid={acc.CandOracleValid} fallback={acc.CandKnownSkipFallback} invalid={acc.CandKnownSkipInvalid}");
        if (candidate is MaxPolicy maxPolicy)
            Console.WriteLine($"  Max: calls={maxPolicy.Calls} unique={maxPolicy.Unique} finish={maxPolicy.FinishShortcuts} lazy={maxPolicy.LazySpinShortcuts} requests={maxPolicy.Requests} ok={maxPolicy.Successes} failures={maxPolicy.Failures} fallbacks={maxPolicy.Fallbacks} decisions={maxPolicy.Decisions} endgameSearch={maxPolicy.EndgameSearches} dagSearch={maxPolicy.DagSearches} overrides={maxPolicy.Overrides}");
        if (candidate is TianyiPolicy tianyiPolicy)
            Console.WriteLine($"  Search: calls={tianyiPolicy.Searches} overrides={tianyiPolicy.Overrides} fallbacks={tianyiPolicy.Fallbacks} evaluatedWorlds={tianyiPolicy.SimulatedWorlds}");
        foreach (var (key, times) in latencies.OrderBy(k => k.Key))
        {
            times.Sort();
            Console.WriteLine($"  {key,-44} n={times.Count,5} p50={times[times.Count / 2],7:F1}ms p95={times[Math.Min(times.Count - 1, (int)(times.Count * 0.95))],7:F1}ms p99={times[Math.Min(times.Count - 1, (int)(times.Count * 0.99))],7:F1}ms max={times[^1],7:F1}ms");
        }
        Console.WriteLine($"Total wall time: {totalWatch.Elapsed.TotalSeconds:F1}s");
    }

    private static Dictionary<string, object?> ResolvedMax(MaxPolicy m)
    {
        if (string.IsNullOrEmpty(m.ReadyInfoJson)) throw new InvalidOperationException("Max ready info missing");
        using var doc = JsonDocument.Parse(m.ReadyInfoJson);
        var r = doc.RootElement;
        Dictionary<string, string?>? digests = null;
        if (r.TryGetProperty("digests", out var dg) && dg.ValueKind == JsonValueKind.Object)
        {
            digests = [];
            foreach (var p in dg.EnumerateObject())
                digests[p.Name] = p.Value.ValueKind == JsonValueKind.String ? p.Value.GetString() : null;
        }
        return new Dictionary<string, object?>
        {
            ["knownMode"] = m.KnownPartnerMode,
            ["objective"] = r.GetProperty("objective").GetString(),
            ["blueprint_only"] = r.GetProperty("blueprint_only").GetBoolean(),
            ["force_search"] = r.GetProperty("force_search").GetBoolean(),
            ["midgame_dag_requested"] = r.GetProperty("midgame_dag_requested").GetBoolean(),
            ["midgame_dag_effective"] = r.GetProperty("midgame_dag_effective").GetBoolean(),
            ["farmer_mode"] = r.GetProperty("farmer_mode").GetString(),
            ["endgame_cards"] = r.GetProperty("endgame_cards").GetInt32(),
            ["conf_landlord"] = r.GetProperty("conf_landlord").GetDouble(),
            ["conf_farmer"] = r.GetProperty("conf_farmer").GetDouble(),
            ["node_budget"] = r.GetProperty("node_budget").GetInt32(),
            ["threads_torch"] = r.GetProperty("threads_torch").GetInt32(),
            ["threads_rayon"] = r.TryGetProperty("threads_rayon", out var tr) && tr.ValueKind == JsonValueKind.String ? tr.GetString() : null,
            ["digests"] = digests,
        };
    }

    private static Dictionary<string, object?> ResolvedTianyi(TianyiPolicy t) => new()
    {
        ["mode"] = t.Name,
        ["worlds"] = t.Worlds,
        ["candidateLimit"] = t.CandidateLimit,
        ["priorBonus"] = t.PriorBonus,
        ["margin"] = t.Margin,
        ["capMs"] = t.CapMs,
        ["endgameAll"] = t.EndgameAll,
        ["maxTotal"] = t.MaxTotal,
        ["opponentEnabled"] = t.OpponentEnabled,
        ["rolloutVariant"] = t.RolloutVariant,
        ["rolloutAvailable"] = t.RolloutAvailable,
        ["threads"] = t.Threads,
        ["knownMode"] = t.KnownPartnerMode,
        ["knownWorlds"] = t.KnownWorlds,
    };

    private static List<Dictionary<string, object?>> ModelFiles(string folder)
    {
        var list = new List<Dictionary<string, object?>>();
        foreach (var rel in ModelFilePaths)
        {
            var full = Path.Combine(Path.GetFullPath(folder), rel.Replace('/', Path.DirectorySeparatorChar));
            long size = File.Exists(full) ? new FileInfo(full).Length : -1;
            list.Add(new Dictionary<string, object?> { ["path"] = rel, ["size"] = size });
        }
        return list;
    }

    private static KnownGameRecord PlayGame(
        ILocalPolicy selfPolicy, ILocalPolicy partnerPolicy, ILocalPolicy landlordPolicy,
        bool oracleCandidateArm, Cards h0, Cards h1, Cards h2, Cards bottom,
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
        var decisions = new List<KnownDecisionRecord>();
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
            bool isSelf = index == selfSlot;
            Cards oracle = default;
            bool oracleValid = false;
            bool injected = false;
            if (unique)
            {
                selected = legal[0];
            }
            else
            {
                if (isSelf && oracleCandidateArm)
                {
                    // Exact oracle: partner's true remaining hand = H1 - partner played.
                    var played = default(Cards);
                    foreach (var t in pos.History) if (t.Seat == partnerSeat) played += t.Cards;
                    oracle = h1 - played;
                    oracleValid = KnownHands.TryBuild(pos, oracle, out _, out var oracleError);
                    if (!oracleValid)
                        throw new InvalidOperationException(
                            $"oracle invalid at n={n} orientation={orientation}: {oracleError}; land={pos.Landlord} hand={pos.Hand} counts={pos.Counts} bottom={pos.Start.Bottom} oracle={oracle} played={played}");
                    if (engine is MaxPolicy mp)
                    {
                        if (!mp.KnownPartnerMode) throw new InvalidOperationException("known candidate Max not in known mode");
                        mp.KnownPartnerHand = oracle;
                    }
                    else if (engine is TianyiPolicy tp)
                    {
                        if (!tp.KnownPartnerMode) throw new InvalidOperationException("known candidate Tianyi not in known mode");
                        tp.KnownPartnerHand = oracle;
                    }
                    else throw new InvalidOperationException("known candidate is not a known-capable policy");
                    injected = true;
                }
                var now = Stopwatch.GetTimestamp();
                try
                {
                    selected = engine.Choose(pos, legal, CancellationToken.None, isSelf ? selfBudget : null);
                }
                finally
                {
                    if (injected)
                    {
                        if (engine is MaxPolicy mp2) mp2.KnownPartnerHand = null;
                        else if (engine is TianyiPolicy tp2) tp2.KnownPartnerHand = null;
                    }
                }
                ms = Stopwatch.GetElapsedTime(now).TotalMilliseconds;
                if (!latencies.TryGetValue($"{arm}/{engine.Name}/{index}", out var times))
                    latencies[$"{arm}/{engine.Name}/{index}"] = times = [];
                times.Add(ms);
                if (isSelf && arm == "cand") trace = (engine as ITraceablePolicy)?.LastTrace;
            }
            if (!legal.Contains(selected)) throw new InvalidOperationException("Illegal move: " + engine.Name);
            if (isSelf)
            {
                var rec = new KnownDecisionRecord
                {
                    Turn = n,
                    SeatIndex = index,
                    Role = pos.Landlord == Seat.Self ? "landlord" : "farmer",
                    Engine = engine.Name,
                    Shortcut = unique ? "unique_host" : "",
                    Ms = ms,
                    LegalCountHost = legal.Length,
                    Unique = unique,
                    FinalMove = selected.Cards.Ranks(descending: true).ToArray(),
                };
                if (unique)
                {
                    rec.KnownSkip = "unique";
                }
                else if (arm == "base")
                {
                    // Baseline never touches the known-hand path.
                }
                else
                {
                    rec.Trace = KnownTraceRecord.From(trace);
                    rec.Search = trace == null ? null : new KnownSearchEvidence
                    {
                        Attempted = trace.SearchAttempted,
                        Worlds = trace.SearchWorlds,
                        Candidates = trace.SearchCandidates,
                        PriorMove = trace.PriorMove,
                        Overridden = trace.Overridden ?? false,
                        Fallback = trace.SearchFallback ?? trace.KnownSkip == "fallback",
                    };
                    if (oracleCandidateArm)
                    {
                        rec.OracleHand = oracle.Ranks(descending: true).ToArray();
                        rec.OracleValid = oracleValid;
                        rec.KnownInput = trace?.KnownInput ?? false;
                        rec.KnownUsed = trace?.KnownUsed ?? false;
                        rec.KnownSkip = trace?.KnownSkip ?? (trace == null ? "missing-trace" : null);
                    }
                }
                decisions.Add(rec);
            }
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
        return new KnownGameRecord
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

    private sealed class FlagCounts
    {
        public int BaseSelfDecisions, CandSelfDecisions;
        public int CandUnique, CandNonUnique, CandKnownNonUnique, CandKnownInput, CandKnownUsed, CandOracleValid;
        public int CandKnownSkipNull, CandKnownSkipPriorOnly, CandKnownSkipFinish, CandKnownSkipFallback;
        public int CandKnownSkipInvalid, CandKnownSkipUnsupportedDag, CandKnownSkipBudget, CandKnownSkipOther;

        public void Add(KnownGameRecord game)
        {
            bool isCand = game.Arm == "cand";
            foreach (var d in game.SelfDecisions)
            {
                if (!isCand)
                {
                    BaseSelfDecisions++;
                    continue;
                }
                CandSelfDecisions++;
                if (d.Unique)
                {
                    CandUnique++;
                    continue;
                }
                CandNonUnique++;
                if (d.OracleHand != null)
                {
                    CandKnownNonUnique++;
                    if (d.OracleValid) CandOracleValid++;
                    if (d.KnownInput) CandKnownInput++;
                    if (d.KnownUsed) CandKnownUsed++;
                    switch (d.KnownSkip)
                    {
                        case null: CandKnownSkipNull++; break;
                        case "prior-only": CandKnownSkipPriorOnly++; break;
                        case "finish": CandKnownSkipFinish++; break;
                        case "fallback": CandKnownSkipFallback++; break;
                        case "invalid-known": CandKnownSkipInvalid++; break;
                        case "unsupported-dag": CandKnownSkipUnsupportedDag++; break;
                        case "budget": CandKnownSkipBudget++; break;
                        default: CandKnownSkipOther++; break;
                    }
                }
            }
        }

        public Dictionary<string, object?> ToDictionary(ILocalPolicy candidate)
        {
            Dictionary<string, object?> engine;
            if (candidate is MaxPolicy m)
            {
                engine = new Dictionary<string, object?>
                {
                    ["kind"] = "max",
                    ["calls"] = m.Calls,
                    ["unique"] = m.Unique,
                    ["finishShortcuts"] = m.FinishShortcuts,
                    ["lazySpinShortcuts"] = m.LazySpinShortcuts,
                    ["requests"] = m.Requests,
                    ["successes"] = m.Successes,
                    ["failures"] = m.Failures,
                    ["fallbacks"] = m.Fallbacks,
                    ["decisions"] = m.Decisions,
                    ["endgameSearches"] = m.EndgameSearches,
                    ["dagSearches"] = m.DagSearches,
                    ["overrides"] = m.Overrides,
                };
            }
            else if (candidate is TianyiPolicy t)
            {
                engine = new Dictionary<string, object?>
                {
                    ["kind"] = "tianyi",
                    ["searches"] = t.Searches,
                    ["overrides"] = t.Overrides,
                    ["fallbacks"] = t.Fallbacks,
                    ["simulatedWorlds"] = t.SimulatedWorlds,
                };
            }
            else
            {
                engine = new Dictionary<string, object?> { ["kind"] = "other" };
            }
            return new Dictionary<string, object?>
            {
                ["baseSelfDecisions"] = BaseSelfDecisions,
                ["candSelfDecisions"] = CandSelfDecisions,
                ["candUnique"] = CandUnique,
                ["candNonUnique"] = CandNonUnique,
                ["candKnownNonUnique"] = CandKnownNonUnique,
                ["candKnownInput"] = CandKnownInput,
                ["candKnownUsed"] = CandKnownUsed,
                ["candKnownSkipNull"] = CandKnownSkipNull,
                ["candKnownSkipPriorOnly"] = CandKnownSkipPriorOnly,
                ["candKnownSkipFinish"] = CandKnownSkipFinish,
                ["candKnownSkipFallback"] = CandKnownSkipFallback,
                ["candKnownSkipInvalid"] = CandKnownSkipInvalid,
                ["candKnownSkipUnsupportedDag"] = CandKnownSkipUnsupportedDag,
                ["candKnownSkipBudget"] = CandKnownSkipBudget,
                ["candKnownSkipOther"] = CandKnownSkipOther,
                ["candOracleValid"] = CandOracleValid,
                ["engine"] = engine,
            };
        }
    }
}
