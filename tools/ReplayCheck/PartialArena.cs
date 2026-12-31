// SPDX-License-Identifier: AGPL-3.0-only
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;

namespace ReplayCheck;

// PLAN_PARTIAL_TAKEOVER.md: after k completed tricks (and at the user's next
// turn), compare the same Net playing on with the real full record versus the
// partial record the Tracker would build after a lost history (Full=false,
// Start set to the cut table, History only after the cut).
public sealed class PartialArmRecord
{
    public bool FarmerWon { get; set; }
    public bool LandlordWon { get; set; }
    public int Turns { get; set; }
    public int Bombs { get; set; }
    public int Decisions { get; set; }
    public int UserDecisions { get; set; }
    public bool FirstUnique { get; set; }
    public int FirstTurn { get; set; }
    public int FirstLegal { get; set; }
    public int[] FirstMove { get; set; } = [];
    public double FirstMs { get; set; }
    public bool FirstFull { get; set; }
    public int FirstHistory { get; set; }
    public bool FirstHasOutside { get; set; }
}

public sealed class PartialPairRecord
{
    public int K { get; set; }
    public int UserPlayer { get; set; }
    public string Role { get; set; } = "farmer";
    public bool Skipped { get; set; }
    public int CutActions { get; set; }
    public int CutHistory { get; set; }
    public int PreCutCards { get; set; }
    public string PrefixHash { get; set; } = "";
    public PartialArmRecord? Full { get; set; }
    public PartialArmRecord? Partial { get; set; }
}

public static class PartialArena
{
    public static readonly int[] Cuts = [1, 2, 3, 5];
    public static readonly int[] UserPlayers = [1, 2];

    public static void Run(string folder, int dealsPerSeed, string prefixMode, string variant = "partial")
    {
        if (prefixMode is not ("net" or "random"))
            throw new ArgumentException("prefix must be net or random");
        if (!PartialVariantPolicy.Variants.Contains(variant))
            throw new ArgumentException("unknown variant " + variant);
        using var net = new HyperDouPolicy(Path.Combine(folder, "hyperdou.onnx"));
        using var attr = variant == "partial" ? null : new PartialVariantPolicy(Path.Combine(folder, "hyperdou.onnx"), variant);
        Arena.Verify("hyper", net, "candidate");
        var seedText = Environment.GetEnvironmentVariable("ARENA_SEEDS");
        if (string.IsNullOrWhiteSpace(seedText))
            throw new InvalidOperationException("ARENA_SEEDS is required (single seed per process recommended)");
        int[] seeds = seedText.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(int.Parse).ToArray();
        var jsonlPath = Environment.GetEnvironmentVariable("ARENA_JSONL");
        if (string.IsNullOrWhiteSpace(jsonlPath))
            throw new InvalidOperationException("ARENA_JSONL is required");
        int total = dealsPerSeed * seeds.Length;
        int done = 0, available = 0, skipped = 0;
        using var jsonl = new JsonlWriter(jsonlPath);
        jsonl.Write(new Dictionary<string, object?>
        {
            ["type"] = "meta", ["version"] = 1, ["command"] = "arena-partial", ["prefix"] = prefixMode,
            ["variant"] = variant, ["candidate"] = "hyper", ["candidateIdentity"] = Arena.IdentityOf(net),
            ["seeds"] = seeds, ["dealsPerSeed"] = dealsPerSeed, ["totalDeals"] = total,
            ["cuts"] = Cuts, ["userPlayers"] = UserPlayers,
            ["env"] = new Dictionary<string, object?>
            {
                ["hyperdouThreads"] = Environment.GetEnvironmentVariable("HYPERDOU_THREADS"),
                ["rayonThreads"] = Environment.GetEnvironmentVariable("RAYON_NUM_THREADS"),
                ["ompThreads"] = Environment.GetEnvironmentVariable("OMP_NUM_THREADS"),
            },
            ["startedAt"] = DateTimeOffset.UtcNow.ToString("o"),
        });
        var totalWatch = Stopwatch.StartNew();
        foreach (int seed in seeds)
        {
            var rand = new Random(seed);
            for (int local = 0; local < dealsPerSeed; local++)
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
                var pairs = new List<PartialPairRecord>();
                foreach (int userIndex in UserPlayers)
                    RunDeal(net, attr, variant, seed, local, initial, bottom, userIndex, prefixMode, pairs);
                jsonl.Write(new Dictionary<string, object?>
                {
                    ["type"] = "deal", ["seed"] = seed, ["deal"] = local, ["deck"] = deckRanks,
                    ["bottom"] = deckRanks[51..],
                    ["hands"] = new[] { deckRanks[..17], deckRanks[17..34], deckRanks[34..51] },
                    ["pairs"] = pairs,
                });
                jsonl.Flush();
                done++;
                available += pairs.Count(p => !p.Skipped);
                skipped += pairs.Count(p => p.Skipped);
                if (done % 5 == 0 || done == total)
                    Console.WriteLine($"Partial deals {done}/{total} seed={seed} deal={local} pairs={available} skipped={skipped} elapsed {totalWatch.Elapsed.TotalSeconds:F1}s");
            }
        }
        jsonl.Write(new Dictionary<string, object?>
        {
            ["type"] = "summary", ["totalDeals"] = done, ["finished"] = true,
            ["pairsAvailable"] = available, ["pairsSkipped"] = skipped,
            ["invalid"] = 0, ["elapsedSeconds"] = Math.Round(totalWatch.Elapsed.TotalSeconds, 1),
        });
        jsonl.Flush();
        Console.WriteLine($"Partial prefix={prefixMode} deals={done} pairs={available} skipped={skipped} wall={totalWatch.Elapsed.TotalSeconds:F1}s");
    }

    private static Deal[] MakeViews(Cards[] initial, Cards bottom) =>
        initial.Select((h, i) => new Deal(DealStart.New((Seat)((3 - i) % 3), h, bottom))).ToArray();

    private static void CommitAll(Deal[] views, Cards cards, int n)
    {
        for (int i = 0; i < 3; i++)
        {
            var state = views[i].Current;
            views[i].Commit(state.Active, cards, TimeSpan.FromSeconds(n), Evidence.Simulation);
        }
    }

    private static string PrefixHash(IEnumerable<Cards> actions)
    {
        var text = string.Join(",", actions.Select(c => c.ToString()));
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant()[..16];
    }

    private static Position PartialPosition(Position truth, Position cut, int cutHistory, int revision)
    {
        var target = cut.Leader is { } leader && !cut.ToBeat.Empty ? new Play(leader, cut.ToBeat.Tokens()) : null;
        var start = new DealStart(cut.Landlord, cut.Hand, cut.Start.Bottom, cut.Counts, cut.Active, target,
            Full: false, Passes: target == null ? 0 : cut.Passes);
        return truth with
        {
            Version = new VersionKey(cut.Version.Id, cut.Version.Revision + revision),
            Start = start,
            History = truth.History[cutHistory..],
        };
    }

    private static void RunDeal(HyperDouPolicy net, PartialVariantPolicy? attr, string variant, int seed, int dealIndex,
        Cards[] initial, Cards bottom, int userIndex, string prefixMode, List<PartialPairRecord> pairs)
    {
        var views = MakeViews(initial, bottom);
        var actions = new List<Cards>();
        var cuts = new Dictionary<int, int>();
        var prefixRng = new Random(unchecked(seed * 31 + dealIndex * 7919 + userIndex * 104729));
        int tricks = 0;
        for (int n = 0; ; n++)
        {
            // Cut at the user's first turn after each completed trick.
            if (!views[0].Current.Finished && tricks >= Cuts[0] && n % 3 == userIndex)
                foreach (int k in Cuts)
                    if (k <= tricks && !cuts.ContainsKey(k)) cuts[k] = n;
            if (views[0].Current.Finished || Cuts.All(cuts.ContainsKey)) break;

            int idx = n % 3;
            var pos = views[idx].Current;
            var legal = pos.Legal();
            Cards chosen;
            if (legal.Length == 1) chosen = legal[0].Cards;
            else if (prefixMode == "random" && idx == userIndex) chosen = legal[prefixRng.Next(legal.Length)].Cards;
            else chosen = net.Choose(pos, legal, CancellationToken.None).Cards;
            CommitAll(views, chosen, n);
            actions.Add(chosen);
            if (!views[0].Current.Finished && views[0].Current.Leader == null) tricks++;
        }

        foreach (int k in Cuts)
        {
            var rec = new PartialPairRecord { K = k, UserPlayer = userIndex };
            if (!cuts.TryGetValue(k, out int cut))
            {
                rec.Skipped = true;
                pairs.Add(rec);
                continue;
            }
            rec.CutActions = cut;
            rec.CutHistory = cut;
            rec.PreCutCards = actions.Take(cut).Sum(c => c.Count);
            rec.PrefixHash = PrefixHash(actions.Take(cut));
            rec.Full = ReplayArm(net, attr, variant, initial, bottom, actions, cut, userIndex, false);
            rec.Partial = ReplayArm(net, attr, variant, initial, bottom, actions, cut, userIndex, true);
            pairs.Add(rec);
        }
    }

    private static PartialArmRecord ReplayArm(HyperDouPolicy net, PartialVariantPolicy? attr, string variant, Cards[] initial,
        Cards bottom, List<Cards> prefixActions, int cut, int userIndex, bool partial)
    {
        var views = MakeViews(initial, bottom);
        for (int n = 0; n < cut; n++) CommitAll(views, prefixActions[n], n);
        var cutPos = views[userIndex].Current;
        int cutHistory = cutPos.History.Length;
        int revision = 0;
        var rec = new PartialArmRecord();
        bool first = true;
        for (int n = cut; ; n++)
        {
            int idx = n % 3;
            var truth = views[idx].Current;
            var legal = truth.Legal();
            Move selected;
            double ms = 0;
            bool unique = legal.Length == 1;
            if (idx == userIndex)
            {
                var passed = partial ? PartialPosition(truth, cutPos, cutHistory, ++revision) : truth;
                if (unique) selected = legal[0];
                else
                {
                    var now = Stopwatch.GetTimestamp();
                    selected = partial && attr != null
                        ? attr.Choose(passed, legal, truth)
                        : net.Choose(passed, legal, CancellationToken.None);
                    ms = Stopwatch.GetElapsedTime(now).TotalMilliseconds;
                }
                if (!legal.Contains(selected)) throw new InvalidOperationException("Illegal move in partial arena");
                rec.Decisions++;
                rec.UserDecisions++;
                if (first)
                {
                    first = false;
                    rec.FirstUnique = unique;
                    rec.FirstTurn = n;
                    rec.FirstLegal = legal.Length;
                    rec.FirstMove = selected.Cards.Ranks(descending: true).ToArray();
                    rec.FirstMs = ms;
                    rec.FirstFull = passed.Full;
                    rec.FirstHistory = passed.History.Length;
                    rec.FirstHasOutside = passed.Outside != null;
                }
            }
            else
            {
                selected = unique ? legal[0] : net.Choose(truth, legal, CancellationToken.None);
            }
            CommitAll(views, selected.Cards, n);
            if (views[0].Current.Finished)
            {
                rec.LandlordWon = views[0].Current.Won == true;
                rec.FarmerWon = !rec.LandlordWon;
                rec.Turns = n + 1;
                rec.Bombs = SimTable.BombCount(views[0].Current.History);
                break;
            }
        }
        return rec;
    }
}
