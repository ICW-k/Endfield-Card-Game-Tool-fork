// SPDX-License-Identifier: AGPL-3.0-only
// Small one-shot probes for the win/loss Net finish guard and the joint decoder.
using System.Text.Json;
using Endfield.CardGame.Core;
using Endfield.CardGame.Cloud;

namespace ReplayCheck;

public static class FinishProbe
{
    private static string Root(string models) =>
        Path.GetFullPath(Path.Combine(models, "..", "..", ".."));

    private static JsonElement LoadDeal(string path, int deal)
    {
        foreach (var line in File.ReadLines(path))
        {
            using var doc = JsonDocument.Parse(line);
            var e = doc.RootElement;
            if (e.TryGetProperty("type", out var t) && t.GetString() == "deal" && e.GetProperty("deal").GetInt32() == deal)
                return e.Clone();
        }
        throw new InvalidDataException($"deal {deal} not found in {path}");
    }

    private static Position Replay(JsonElement row, int variant, int turn, out int[][] actions, out Cards logged)
    {
        var game = row.GetProperty("games").EnumerateArray().First(g => g.GetProperty("variant").GetInt32() == variant);
        actions = game.GetProperty("actions").Deserialize<int[][]>()!;
        int seat = turn % 3;
        var bottom = Cards.From(row.GetProperty("bottom").Deserialize<int[]>()!);
        var hand = Cards.From(row.GetProperty("hands")[seat].Deserialize<int[]>()!) + (seat == 0 ? bottom : default);
        var deal = new Deal(DealStart.New((Seat)((3 - seat) % 3), hand, bottom));
        for (int i = 0; i < turn; i++)
            deal.Commit(deal.Current.Active, Cards.From(actions[i]), TimeSpan.FromSeconds(i), Evidence.Simulation);
        logged = Cards.From(actions[turn]);
        return deal.Current;
    }

    public static int Run(string models)
    {
        var root = Root(models);
        using var net = new HyperDouPolicy(Path.Combine(models, "hyperdou.onnx"));
        bool ok = true;

        // 1) Old missed win: hyper_wp seed 2026122912 deal 31 variant 3 turn 29 (0-based).
        var missedPath = Path.Combine(root, "bench", "top2", "multi", "hyper_wp__s2026122912.jsonl");
        var row1 = LoadDeal(missedPath, 31);
        var pos1 = Replay(row1, 3, 29, out _, out _);
        var moves1 = pos1.Legal();
        bool finish1 = moves1.Any(m => !m.Cards.Empty && m.Cards == pos1.Hand);
        var chosen1 = net.Choose(pos1, moves1, CancellationToken.None);
        bool win1 = chosen1.Cards == pos1.Hand;
        if (win1)
        {
            var d = new Deal(pos1.Start);
            foreach (var h in pos1.History) d.Commit(h.Seat, h.Cards, h.Time, h.Source);
            d.Commit(d.Current.Active, chosen1.Cards, TimeSpan.FromSeconds(29), Evidence.Simulation);
            win1 = d.Current.Finished && d.Current.Won == true;
        }
        ok &= finish1 && win1;
        Console.WriteLine($"finish-check-1 missed-win: hand={pos1.Hand} legal={moves1.Length} finishAvailable={finish1} chosen={(chosen1.Cards.Empty ? "PASS" : chosen1.Cards.ToString())} kind={chosen1.Kind} finishedAndWon={win1}");

        // 2) Ordinary position with no legal whole-hand finish: old Net action must be unchanged.
        var normalPath = Path.Combine(root, "bench", "top2", "confirm", "control__s2026122931.jsonl");
        var row2 = LoadDeal(normalPath, 0);
        var pos2 = Replay(row2, 0, 0, out _, out var logged2);
        var moves2 = pos2.Legal();
        bool finish2 = moves2.Any(m => !m.Cards.Empty && m.Cards == pos2.Hand);
        var chosen2 = net.Choose(pos2, moves2, CancellationToken.None);
        bool same2 = chosen2.Cards == logged2;
        ok &= !finish2 && same2;
        Console.WriteLine($"finish-check-2 normal: hand={pos2.Hand} legal={moves2.Length} finishAvailable={finish2} chosen={chosen2.Cards} logged={logged2} same={same2}");

        return ok ? 0 : 1;
    }

    public static int RunJoint(string models)
    {
        var root = Root(models);
        using var joint = new HyperDouPolicy(Path.Combine(models, "hyperdou.onnx"), jointDecode: true);
        var sets = new[]
        {
            ("run1", 901, 905, "max_adp_bp", "control"),
            ("multi", 911, 912, "max_adp_bp_wp", "hyper_wp"),
            ("multi", 911, 912, "max_adp_bp_adp", "hyper_adp"),
        };
        int totalTested = 0, totalMatch = 0;
        foreach (var (dir, start, end, candLabel, refLabel) in sets)
        {
            int tested = 0, match = 0;
            for (int seed = start; seed <= end; seed++)
            {
                var candPath = Path.Combine(root, "bench", "top2", dir, $"{candLabel}__s2026122{seed}.jsonl");
                var refPath = Path.Combine(root, "bench", "top2", dir, $"{refLabel}__s2026122{seed}.jsonl");
                var candLines = File.ReadAllLines(candPath);
                var refLines = File.ReadAllLines(refPath);
                for (int i = 1; i < candLines.Length - 1 && i < refLines.Length - 1; i++)
                {
                    using var cd = JsonDocument.Parse(candLines[i]);
                    using var rd = JsonDocument.Parse(refLines[i]);
                    var c = cd.RootElement;
                    var r = rd.RootElement;
                    if (!c.TryGetProperty("type", out var type) || type.GetString() != "deal") continue;
                    int dealNo = c.GetProperty("deal").GetInt32();
                    int seedNo = c.GetProperty("seed").GetInt32();
                    foreach (int v in new[] { 0, 2, 3 })
                    {
                        var gc = c.GetProperty("games").EnumerateArray().First(g => g.GetProperty("variant").GetInt32() == v);
                        var gr = r.GetProperty("games").EnumerateArray().First(g => g.GetProperty("variant").GetInt32() == v);
                        var ac = gc.GetProperty("actions").Deserialize<int[][]>()!;
                        var ar = gr.GetProperty("actions").Deserialize<int[][]>()!;
                        int t = 0;
                        while (t < ac.Length && t < ar.Length && ac[t].SequenceEqual(ar[t])) t++;
                        if (t >= ac.Length || t >= ar.Length) continue;
                        JsonElement? dec = null;
                        foreach (var d in gc.GetProperty("candidateDecisions").EnumerateArray())
                            if (d.GetProperty("turn").GetInt32() == t) { dec = d.Clone(); break; }
                        if (dec is not { } rec) continue;
                        if (!rec.TryGetProperty("source", out var src) || src.GetString() != "blueprint_only") continue;
                        var pos = Replay(c, v, t, out _, out var target);
                        var legal = pos.Legal();
                        var chosen = joint.Choose(pos, legal, CancellationToken.None);
                        bool ok = chosen.Cards == target;
                        tested++;
                        if (ok) match++;
                        if (!ok)
                            Console.WriteLine($"  joint-miss seed={seedNo} deal={dealNo} v={v} t={t} joint={chosen.Cards} target={target}");
                    }
                }
            }
            totalTested += tested;
            totalMatch += match;
            Console.WriteLine($"joint-check {dir} {candLabel} vs {refLabel}: matched={match}/{tested}");
        }
        Console.WriteLine($"joint-check total: matched={totalMatch}/{totalTested}");
        return totalMatch == totalTested && totalTested > 0 ? 0 : 1;
    }
}
