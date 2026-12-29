// SPDX-License-Identifier: AGPL-3.0-only
using System.Diagnostics;
using System.Text.Json;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;

namespace ReplayCheck;

// Symmetric fork attribution for a real first divergence between two arms
// (candidate file vs reference file, same seed/deal/variant/baseline).
//
// For the first turn where the two arms' action sequences differ, run two
// counterfactual continuations with the same policies and identical cold/warm
// conditions (each branch gets fresh policy instances, ready awaited before the
// clock starts): A' forces the candidate's move at that turn, B' forces the
// reference arm's move; afterwards both use the same assignment (candidate
// policy on candidate seats, baseline policy on the other seats). This yields
// the single-decision local effect A' - B'. The logged actual continuation A_log
// and reference continuation R_log stay untouched in the JSONL to measure
// replay drift (A_log - A'). See PLAN_TOP23_REVIEW.md Q5.
public static class ArenaFork
{
    private sealed class DealLine
    {
        public required string[] CandidateSpecs { get; init; }
        public required int[][][] DeckVariantActions { get; init; }
        public required int[] Deck { get; init; }
        public required int[] LoggedSeatScoresA { get; init; }
        public required int[] LoggedSeatScoresR { get; init; }
    }

    public static int Run(string folder, string candPath, string refPath, int seed, int deal, int variant, int repeats)
    {
        if (variant == 1) throw new ArgumentException("fork only applies to single-seat variants 0/2/3");
        var (metaA, rowA) = Load(candPath, seed, deal);
        var (metaR, rowR) = Load(refPath, seed, deal);
        if (metaA.baseline != metaR.baseline) throw new InvalidDataException("arms have different baselines");
        if (!rowA.Deck.SequenceEqual(rowR.Deck)) throw new InvalidDataException("arms have different decks for the same seed/deal");
        var actionsA = rowA.DeckVariantActions[variant];
        var actionsR = rowR.DeckVariantActions[variant];
        int t = 0;
        while (t < actionsA.Length && t < actionsR.Length && actionsA[t].SequenceEqual(actionsR[t])) t++;
        if (t == actionsA.Length && t == actionsR.Length)
        {
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                type = "fork", status = "no-divergence", seed, deal, variant,
                candidate = metaA.candidate, reference = metaR.candidate
            }, JsonlWriter.Options));
            return 2;
        }
        if (t >= actionsA.Length || t >= actionsR.Length)
            throw new InvalidDataException("arms diverge only by game length; cannot force a move");
        int actor = t % 3;
        var candSeats = Scoring.CandidateSeats(variant);
        if (!candSeats.Contains(actor))
            throw new InvalidDataException($"first divergence at non-candidate seat {actor} (turn {t})");
        int[] forcedA = actionsA[t], forcedR = actionsR[t];
        int[][] prefix = actionsA[..t];

        for (int r = 0; r < Math.Max(1, repeats); r++)
        {
            bool aFirst = r % 2 == 0;
            ForkRun a, b;
            if (aFirst)
            {
                a = RunBranch(folder, metaA, rowA.Deck, variant, t, forcedA, prefix);
                b = RunBranch(folder, metaA, rowA.Deck, variant, t, forcedR, prefix);
            }
            else
            {
                b = RunBranch(folder, metaA, rowA.Deck, variant, t, forcedR, prefix);
                a = RunBranch(folder, metaA, rowA.Deck, variant, t, forcedA, prefix);
            }
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                type = "fork", status = "ok", repeat = r, order = aFirst ? "A-first" : "B-first",
                seed, deal, variant, turn = t, actor,
                candidate = metaA.candidate, reference = metaR.candidate, baseline = metaA.baseline,
                candidateMove = forcedA, referenceMove = forcedR,
                loggedSeatScoreA = rowA.LoggedSeatScoresA[variant],
                loggedSeatScoreR = rowR.LoggedSeatScoresR[variant],
                branchA = a, branchB = b,
                localDelta = a.SeatScore - b.SeatScore,
                driftA = rowA.LoggedSeatScoresA[variant] - a.SeatScore,
                driftB = rowA.LoggedSeatScoresA[variant] - b.SeatScore,
                loggedDelta = rowA.LoggedSeatScoresA[variant] - rowR.LoggedSeatScoresR[variant],
            }, JsonlWriter.Options));
        }
        return 0;
    }

    private sealed record ForkRun(int SeatScore, int Bombs, int Mult, bool LandlordWon, bool CandidateWon, int Turns, double Ms, int[][] Tail);

    private static ForkRun RunBranch(string folder, (string candidate, string baseline) meta, int[] deck, int variant, int turn,
        int[] forcedMove, int[][] prefix)
    {
        using var candidate = Arena.Create(folder, meta.candidate);
        Arena.Verify(meta.candidate, candidate, "candidate");
        using var baseline = Arena.Create(folder, meta.baseline);
        Arena.Verify(meta.baseline, baseline, "baseline");
        var candSeats = Scoring.CandidateSeats(variant);
        var ranks = deck;
        var bottom = Cards.From(ranks[51..]);
        Cards[] initial =
        [
            Cards.From(ranks[..17]) + bottom,
            Cards.From(ranks[17..34]),
            Cards.From(ranks[34..51])
        ];
        var views = initial.Select((h, i) => new Deal(DealStart.New((Seat)((3 - i) % 3), h, bottom))).ToArray();
        var watch = Stopwatch.StartNew();
        var tail = new List<int[]>();
        void Commit(int n, Cards cards)
        {
            for (int i = 0; i < 3; i++)
            {
                var state = views[i].Current;
                views[i].Commit(state.Active, cards, TimeSpan.FromSeconds(n), Evidence.Simulation);
            }
        }
        int n = 0;
        for (; n < turn; n++)
        {
            int index = n % 3;
            var pos = views[index].Current;
            var legal = pos.Legal();
            var cards = Cards.From(prefix[n]);
            if (!legal.Any(m => m.Cards == cards)) throw new InvalidDataException($"prefix move illegal at turn {n}");
            Commit(n, cards);
        }
        {
            int index = n % 3;
            var pos = views[index].Current;
            var legal = pos.Legal();
            var cards = Cards.From(forcedMove);
            if (!legal.Any(m => m.Cards == cards)) throw new InvalidDataException($"forced move illegal at turn {n}");
            Commit(n, cards);
            tail.Add(forcedMove);
            n++;
        }
        for (; ; n++)
        {
            int index = n % 3;
            var pos = views[index].Current;
            if (pos.Finished) break;
            var legal = pos.Legal();
            var engine = candSeats.Contains(index) ? candidate : baseline;
            var selected = legal.Length == 1 ? legal[0] : engine.Choose(pos, legal, CancellationToken.None);
            if (!legal.Contains(selected)) throw new InvalidOperationException("Illegal move: " + engine.Name);
            tail.Add(selected.Cards.Ranks(descending: true).ToArray());
            Commit(n, selected.Cards);
            if (views[index].Current.Finished) { n++; break; }
        }
        if (!views[0].Current.Finished) throw new InvalidOperationException("fork branch did not finish");
        double ms = watch.Elapsed.TotalMilliseconds;
        bool landlordWon = views[0].Current.Won == true;
        int bombs = SimTable.BombCount(views[0].Current.History);
        int mult = 1 << Math.Min(bombs, 5);
        bool candidateWon = variant == 0 ? landlordWon : !landlordWon;
        int unit = (candidateWon ? 1 : -1) * mult;
        int seatScore = variant == 0 ? 2 * unit : unit;
        return new ForkRun(seatScore, bombs, mult, landlordWon, candidateWon, tail.Count, ms, tail.ToArray());
    }

    private static ((string candidate, string baseline) meta, DealLine row) Load(string path, int seed, int deal)
    {
        string? candSpec = null, baseSpec = null;
        DealLine? row = null;
        foreach (var line in File.ReadLines(path))
        {
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            var type = root.TryGetProperty("type", out var t) ? t.GetString() : null;
            if (type == "meta")
            {
                candSpec = root.GetProperty("candidate").GetString() ?? throw new InvalidDataException("meta candidate missing");
                baseSpec = root.GetProperty("baseline").GetString() ?? throw new InvalidDataException("meta baseline missing");
                continue;
            }
            if (type != "deal") continue;
            if (root.GetProperty("seed").GetInt32() != seed || root.GetProperty("deal").GetInt32() != deal) continue;
            int[] deck = root.GetProperty("deck").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            var actions = new int[4][][];
            var seatScores = new int[4];
            foreach (var g in root.GetProperty("games").EnumerateArray())
            {
                int v = g.GetProperty("variant").GetInt32();
                actions[v] = g.GetProperty("actions").EnumerateArray().Select(a => a.EnumerateArray().Select(x => x.GetInt32()).ToArray()).ToArray();
                seatScores[v] = g.GetProperty("seatScore").ValueKind == JsonValueKind.Number ? g.GetProperty("seatScore").GetInt32() : 0;
            }
            row = new DealLine { CandidateSpecs = [candSpec!], DeckVariantActions = actions, Deck = deck, LoggedSeatScoresA = seatScores, LoggedSeatScoresR = seatScores };
            break;
        }
        if (candSpec == null || baseSpec == null) throw new InvalidDataException("meta not found in " + path);
        if (row == null) throw new InvalidDataException($"deal seed={seed} deal={deal} not found in {path}");
        row.CandidateSpecs[0] = candSpec;
        return ((candSpec, baseSpec), row);
    }
}
