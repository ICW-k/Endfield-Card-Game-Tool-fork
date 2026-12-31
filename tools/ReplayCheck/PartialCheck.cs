// SPDX-License-Identifier: AGPL-3.0-only
using System.Text.Json;

namespace ReplayCheck;

// Schema and contract checks for arena-partial JSONL (see PLAN_PARTIAL_TAKEOVER.md).
public static class PartialCheck
{
    public static int Run(string path)
    {
        try
        {
            var counts = Verify(path);
            Console.WriteLine($"PARTIAL_CHECK_OK deals={counts.deals} pairs={counts.pairs} skipped={counts.skipped} " +
                $"net_prefix={counts.netPrefix} random_prefix={counts.randomPrefix}");
            return 0;
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException)
        {
            Console.Error.WriteLine("INVALID: " + ex.Message);
            return 1;
        }
    }

    public static (int deals, int pairs, int skipped, int netPrefix, int randomPrefix) Verify(string path)
    {
        var lines = File.ReadAllLines(path);
        if (lines.Length < 2) throw new InvalidDataException("file is empty");
        using var meta = JsonDocument.Parse(lines[0]);
        var mr = meta.RootElement;
        if (Str(mr, "type") != "meta" || Str(mr, "command") != "arena-partial") throw new InvalidDataException("bad meta");
        string prefix = Str(mr, "prefix");
        if (prefix is not ("net" or "random")) throw new InvalidDataException("bad prefix mode");
        if (Str(mr, "candidate") != "hyper" || Str(mr, "candidateIdentity") != "HyperDou-Net") throw new InvalidDataException("bad candidate");
        int dealsPerSeed = Int(mr, "dealsPerSeed");
        var seeds = mr.GetProperty("seeds").EnumerateArray().Select(x => x.GetInt32()).ToArray();
        var cuts = mr.GetProperty("cuts").EnumerateArray().Select(x => x.GetInt32()).ToHashSet();
        if (dealsPerSeed <= 0 || seeds.Length == 0) throw new InvalidDataException("bad meta sizes");

        int deals = 0, pairs = 0, skipped = 0;
        bool summarySeen = false;
        for (int i = 1; i < lines.Length; i++)
        {
            using var doc = JsonDocument.Parse(lines[i]);
            var r = doc.RootElement;
            string type = Str(r, "type");
            if (type == "summary")
            {
                if (r.GetProperty("finished").GetBoolean() != true) throw new InvalidDataException("summary not finished");
                if (r.GetProperty("totalDeals").GetInt32() != deals) throw new InvalidDataException("summary totalDeals mismatch");
                if (r.GetProperty("pairsAvailable").GetInt32() != pairs || r.GetProperty("pairsSkipped").GetInt32() != skipped)
                    throw new InvalidDataException("summary pair counts mismatch");
                summarySeen = true;
                continue;
            }
            if (type != "deal") throw new InvalidDataException($"line {i + 1}: unknown type {type}");
            if (!seeds.Contains(Int(r, "seed"))) throw new InvalidDataException("unknown seed");
            var deck = r.GetProperty("deck").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            var bottom = r.GetProperty("bottom").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            var hands = r.GetProperty("hands").EnumerateArray().Select(h => h.EnumerateArray().ToArray()).ToArray();
            if (deck.Length != 54 || bottom.Length != 3 || hands.Length != 3 || hands.Any(h => h.Length != 17))
                throw new InvalidDataException($"deal {i}: bad deck/hands shape");
            var all = deck.OrderBy(x => x).ToArray();
            var standard = Enumerable.Range(0, 13).SelectMany(r => Enumerable.Repeat(r, 4)).Concat([13, 14]).OrderBy(x => x).ToArray();
            if (!all.SequenceEqual(standard))
                throw new InvalidDataException($"deal {i}: deck is not a standard deck");
            var pr = r.GetProperty("pairs");
            if (pr.GetArrayLength() != cuts.Count * 2) throw new InvalidDataException($"deal {i}: pair count");
            var seen = new HashSet<(int, int)>();
            foreach (var pair in pr.EnumerateArray())
            {
                int k = Int(pair, "k"), u = Int(pair, "userPlayer");
                if (!cuts.Contains(k) || u is not (1 or 2)) throw new InvalidDataException("bad k/userPlayer");
                if (!seen.Add((k, u))) throw new InvalidDataException("duplicate k/userPlayer pair");
                if (Str(pair, "role") != "farmer") throw new InvalidDataException("role must be farmer");
                if (pair.GetProperty("skipped").GetBoolean()) { skipped++; continue; }
                pairs++;
                int cutActions = Int(pair, "cutActions");
                if (cutActions < 1 || Int(pair, "cutHistory") != cutActions || Int(pair, "preCutCards") < 1)
                    throw new InvalidDataException("bad cut metadata");
                if (Str(pair, "prefixHash").Length != 16) throw new InvalidDataException("bad prefixHash");
                var full = pair.GetProperty("full");
                var part = pair.GetProperty("partial");
                CheckArm(full, "full", expectFull: true, cut: cutActions);
                CheckArm(part, "partial", expectFull: false, cut: cutActions);
                if (Int(full, "firstLegal") != Int(part, "firstLegal")) throw new InvalidDataException("arms disagree on first legal count");
                if (Int(full, "firstTurn") != cutActions || Int(part, "firstTurn") != cutActions)
                    throw new InvalidDataException("first decision must be the first action after the cut");
                if (Int(full, "firstHistory") < cutActions) throw new InvalidDataException("full arm lost history");
                if (Int(part, "firstHistory") != 0) throw new InvalidDataException("partial arm first history must be empty");
            }
            deals++;
        }
        if (!summarySeen) throw new InvalidDataException("missing summary");
        if (deals != dealsPerSeed * seeds.Length) throw new InvalidDataException($"deal count {deals} != {dealsPerSeed * seeds.Length}");
        return (deals, pairs, skipped, prefix == "net" ? 1 : 0, prefix == "random" ? 1 : 0);
    }

    private static void CheckArm(JsonElement arm, string name, bool expectFull, int cut)
    {
        bool full = arm.GetProperty("firstFull").GetBoolean();
        bool outside = arm.GetProperty("firstHasOutside").GetBoolean();
        if (full != expectFull) throw new InvalidDataException($"{name}: firstFull={full}");
        if (outside != expectFull) throw new InvalidDataException($"{name}: firstHasOutside={outside}");
        if (!arm.TryGetProperty("firstMove", out var fm) || fm.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"{name}: firstMove missing");
        int legal = Int(arm, "firstLegal"), decisions = Int(arm, "decisions"), user = Int(arm, "userDecisions");
        if (legal < 1 || decisions < 1 || user < 1 || user > decisions) throw new InvalidDataException($"{name}: decision counts");
        if (Int(arm, "firstTurn") != cut) throw new InvalidDataException($"{name}: firstTurn");
        if (arm.GetProperty("firstUnique").GetBoolean() && fm.GetArrayLength() == 0 && legal != 1)
            throw new InvalidDataException($"{name}: unique flag with multiple legal moves");
    }

    private static string Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
    private static int Int(JsonElement e, string name) => e.GetProperty(name).GetInt32();
}
