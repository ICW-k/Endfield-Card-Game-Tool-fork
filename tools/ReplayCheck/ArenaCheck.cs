// SPDX-License-Identifier: AGPL-3.0-only
using System.Text.Json;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;

namespace ReplayCheck;

// Offline verifier for Arena v2 JSONL: structural checks, full rule replay
// (using the real Deal/Rules implementation), scores, action/decision
// consistency, deterministic-control invariants and footer/totals. Any
// corruption (deleted pass, wrong bottom, truncated footer, duplicate deal,
// tampered variant, illegal move) must fail with a non-zero exit code.
public static class ArenaCheck
{
    public static int Run(string path)
    {
        try
        {
            Verify(path);
            Console.WriteLine("OK " + path);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("INVALID " + path + ": " + ex.Message);
            return 1;
        }
    }

    public static void Verify(string path)
    {
        var lines = File.ReadAllLines(path);
        if (lines.Length < 3) throw new InvalidDataException("too few lines");
        using var metaDoc = JsonDocument.Parse(lines[0]);
        var meta = metaDoc.RootElement;
        if (Str(meta, "type") != "meta") throw new InvalidDataException("first line is not meta");
        if (meta.GetProperty("version").GetInt32() != 2) throw new InvalidDataException("meta version is not 2");
        if (Str(meta, "scoring") != Scoring.Version) throw new InvalidDataException("unexpected scoring version");
        var seeds = meta.GetProperty("seeds").EnumerateArray().Select(x => x.GetInt32()).ToArray();
        int dealsPerSeed = meta.GetProperty("dealsPerSeed").GetInt32();
        int totalExpected = seeds.Length * dealsPerSeed;
        if (meta.TryGetProperty("totalDeals", out var tdMeta) && tdMeta.GetInt32() != totalExpected)
            throw new InvalidDataException("meta totalDeals mismatch");
        string candSpec = Str(meta, "candidate") ?? throw new InvalidDataException("meta candidate missing");
        bool bpArm = candSpec.Contains("_bp", StringComparison.Ordinal) || candSpec.EndsWith("bp", StringComparison.Ordinal);

        using var footerDoc = JsonDocument.Parse(lines[^1]);
        var footer = footerDoc.RootElement;
        if (Str(footer, "type") != "summary" || !footer.GetProperty("finished").GetBoolean())
            throw new InvalidDataException("missing finished summary footer");

        int expectedIndex = 0;
        int[] winCounts = new int[4];
        long tdSum = 0;
        for (int lineNo = 1; lineNo < lines.Length - 1; lineNo++)
        {
            using var dealDoc = JsonDocument.Parse(lines[lineNo]);
            var deal = dealDoc.RootElement;
            if (Str(deal, "type") != "deal") throw new InvalidDataException($"line {lineNo} is not a deal");
            int seed = deal.GetProperty("seed").GetInt32();
            int local = deal.GetProperty("deal").GetInt32();
            int expectSeed = seeds[expectedIndex / dealsPerSeed];
            int expectLocal = expectedIndex % dealsPerSeed;
            if (seed != expectSeed || local != expectLocal)
                throw new InvalidDataException($"deal order mismatch at line {lineNo}: got ({seed},{local}) expected ({expectSeed},{expectLocal})");
            int[] deck = deal.GetProperty("deck").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            ValidateDeck(deck);
            int[] bottom = deal.GetProperty("bottom").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            if (!bottom.SequenceEqual(deck[51..])) throw new InvalidDataException($"line {lineNo}: bottom != deck[51..]");
            var hands = deal.GetProperty("hands").EnumerateArray().Select(a => a.EnumerateArray().Select(x => x.GetInt32()).ToArray()).ToArray();
            if (hands.Length != 3 || hands[0].Length != 17 || hands[1].Length != 17 || hands[2].Length != 17)
                throw new InvalidDataException($"line {lineNo}: hands must be three 17-card slices");
            for (int h = 0; h < 3; h++)
                if (!hands[h].SequenceEqual(deck[(h * 17)..((h + 1) * 17)]))
                    throw new InvalidDataException($"line {lineNo}: hands[{h}] does not match deck slice");

            var gamesEl = deal.GetProperty("games");
            if (gamesEl.GetArrayLength() != 4) throw new InvalidDataException($"line {lineNo}: expected 4 games");
            int[] units = new int[4];
            var bottomCards = Cards.From(bottom);
            Cards[] initial =
            [
                Cards.From(deck[..17]) + bottomCards, Cards.From(deck[17..34]), Cards.From(deck[34..51])
            ];
            bool[] seen = new bool[4];
            double td = 0;
            foreach (var game in gamesEl.EnumerateArray())
            {
                int variant = game.GetProperty("variant").GetInt32();
                if (variant is < 0 or > 3 || seen[variant]) throw new InvalidDataException($"line {lineNo}: bad/duplicate variant {variant}");
                seen[variant] = true;
                var expectSeats = Scoring.CandidateSeats(variant);
                var candSeats = game.GetProperty("candidateSeats").EnumerateArray().Select(x => x.GetInt32()).ToArray();
                if (!candSeats.SequenceEqual(expectSeats)) throw new InvalidDataException($"line {lineNo}: candidateSeats wrong for variant {variant}");
                int[][] actions = game.GetProperty("actions").EnumerateArray().Select(a => a.EnumerateArray().Select(x => x.GetInt32()).ToArray()).ToArray();
                if (game.GetProperty("turns").GetInt32() != actions.Length) throw new InvalidDataException($"line {lineNo}: turns != actions length (v{variant})");

                // Replay with the authoritative rules.
                var views = initial.Select((h, i) => new Deal(DealStart.New((Seat)((3 - i) % 3), h, bottomCards))).ToArray();
                var decisionsByTurn = new Dictionary<int, JsonElement>();
                foreach (var dec in game.GetProperty("candidateDecisions").EnumerateArray())
                {
                    int turn = dec.GetProperty("turn").GetInt32();
                    if (!decisionsByTurn.TryAdd(turn, dec)) throw new InvalidDataException($"line {lineNo}: duplicate decision turn {turn}");
                }
                int n = 0;
                for (; n < actions.Length; n++)
                {
                    int index = n % 3;
                    var pos = views[index].Current;
                    if (pos.Finished) throw new InvalidDataException($"line {lineNo}: action after finish (v{variant} turn {n})");
                    var legal = pos.Legal();
                    foreach (var rank in actions[n])
                        if (rank is < 0 or > 14) throw new InvalidDataException($"line {lineNo}: rank out of range {rank}");
                    Cards cards;
                    try { cards = Cards.From(actions[n]); }
                    catch (Exception ex) { throw new InvalidDataException($"line {lineNo}: bad cards in action (v{variant} turn {n}): {ex.Message}"); }
                    Move? selected = null;
                    foreach (var m in legal)
                        if (m.Cards == cards) { selected = m; break; }
                    if (selected == null)
                        throw new InvalidDataException($"line {lineNo}: illegal move v{variant} turn {n} index {index} cards [{string.Join(",", actions[n])}]");
                    bool isCand = expectSeats.Contains(index);
                    if (isCand)
                    {
                        if (!decisionsByTurn.TryGetValue(n, out var dec))
                            throw new InvalidDataException($"line {lineNo}: missing candidate decision v{variant} turn {n}");
                        var fm = dec.GetProperty("finalMove").EnumerateArray().Select(x => x.GetInt32()).ToArray();
                        if (!fm.SequenceEqual(actions[n]))
                            throw new InvalidDataException($"line {lineNo}: decision finalMove != action v{variant} turn {n}");
                        int legalHost = dec.GetProperty("legalCountHost").GetInt32();
                        if (legalHost != legal.Length)
                            throw new InvalidDataException($"line {lineNo}: legalCountHost {legalHost} != {legal.Length} v{variant} turn {n}");
                        string shortcut = dec.GetProperty("shortcut").GetString() ?? "";
                        if ((shortcut == "unique_host") != (legal.Length == 1))
                            throw new InvalidDataException($"line {lineNo}: unique_host shortcut inconsistent v{variant} turn {n}");
                        string role = dec.GetProperty("role").GetString() ?? "";
                        if (role != (index == 0 ? "landlord" : "farmer"))
                            throw new InvalidDataException($"line {lineNo}: role mismatch v{variant} turn {n}");
                        if (bpArm)
                        {
                            if (dec.TryGetProperty("searchAttempted", out var sa) && sa.ValueKind == JsonValueKind.True)
                                throw new InvalidDataException($"line {lineNo}: blueprint-only arm searched v{variant} turn {n}");
                            if (dec.TryGetProperty("egOverride", out var eo) && eo.ValueKind == JsonValueKind.True ||
                                dec.TryGetProperty("dagOverride", out var doo) && doo.ValueKind == JsonValueKind.True)
                                throw new InvalidDataException($"line {lineNo}: blueprint-only arm overrode v{variant} turn {n}");
                        }
                    }
                    else if (decisionsByTurn.ContainsKey(n))
                        throw new InvalidDataException($"line {lineNo}: decision recorded for non-candidate seat v{variant} turn {n}");

                    for (int i = 0; i < 3; i++)
                    {
                        var state = views[i].Current;
                        views[i].Commit(state.Active, cards, TimeSpan.FromSeconds(n), Evidence.Simulation);
                    }
                    if (views[index].Current.Finished) { n++; break; }
                }
                if (n != actions.Length) throw new InvalidDataException($"line {lineNo}: actions continue after game finished v{variant}");
                if (!views[0].Current.Finished) throw new InvalidDataException($"line {lineNo}: game did not finish v{variant}");
                foreach (var turn in decisionsByTurn.Keys)
                    if (turn >= actions.Length) throw new InvalidDataException($"line {lineNo}: decision turn {turn} out of range v{variant}");

                bool landlordWon = views[0].Current.Won == true;
                bool candidateWon = variant == 0 ? landlordWon : !landlordWon;
                int bombs = SimTable.BombCount(views[0].Current.History);
                int mult = 1 << Math.Min(bombs, 5);
                int unit = Scoring.Unit(candidateWon, bombs);
                int? seatScore = Scoring.SeatScore(variant, unit);
                int controlled = Scoring.ControlledScore(variant, unit);
                units[variant] = unit;
                if (game.GetProperty("landlordWon").GetBoolean() != landlordWon) throw new InvalidDataException($"line {lineNo}: landlordWon mismatch v{variant}");
                if (game.GetProperty("candidateWon").GetBoolean() != candidateWon) throw new InvalidDataException($"line {lineNo}: candidateWon mismatch v{variant}");
                if (game.GetProperty("bombs").GetInt32() != bombs) throw new InvalidDataException($"line {lineNo}: bombs mismatch v{variant}");
                if (game.GetProperty("mult").GetInt32() != mult) throw new InvalidDataException($"line {lineNo}: mult mismatch v{variant}");
                if (game.GetProperty("unitScore").GetInt32() != unit) throw new InvalidDataException($"line {lineNo}: unitScore mismatch v{variant}");
                var ss = game.GetProperty("seatScore");
                if (seatScore.HasValue ? (ss.ValueKind != JsonValueKind.Number || ss.GetInt32() != seatScore.Value) : ss.ValueKind != JsonValueKind.Null)
                    throw new InvalidDataException($"line {lineNo}: seatScore mismatch v{variant}");
                if (game.GetProperty("controlledScore").GetInt32() != controlled) throw new InvalidDataException($"line {lineNo}: controlledScore mismatch v{variant}");
                if (candidateWon) winCounts[variant]++;
                if (variant is 0 or 2 or 3) td += variant == 0 ? 2 * unit : unit;
            }
            if (!seen.All(x => x)) throw new InvalidDataException($"line {lineNo}: missing a variant");
            if (deal.GetProperty("td").GetInt32() != (int)td) throw new InvalidDataException($"line {lineNo}: deal Td mismatch");
            double ydValue = deal.GetProperty("yd").GetDouble();
            if (!double.IsFinite(ydValue) || Math.Abs(ydValue - td / 3.0) > 1e-9) throw new InvalidDataException($"line {lineNo}: deal Yd mismatch/non-finite");
            tdSum += (int)td;
            expectedIndex++;
        }
        if (expectedIndex != totalExpected) throw new InvalidDataException($"deal count {expectedIndex} != expected {totalExpected}");
        if (footer.GetProperty("totalDeals").GetInt32() != totalExpected) throw new InvalidDataException("footer totalDeals mismatch");
        var fw = footer.GetProperty("wins").EnumerateArray().Select(x => x.GetInt32()).ToArray();
        if (!fw.SequenceEqual(winCounts)) throw new InvalidDataException("footer wins mismatch");
        if (footer.GetProperty("tdSum").GetInt64() != tdSum) throw new InvalidDataException("footer tdSum mismatch");
        double ydMean = tdSum / (3.0 * totalExpected);
        double footerYdMean = footer.GetProperty("ydMean").GetDouble();
        if (!double.IsFinite(footerYdMean) || Math.Abs(footerYdMean - ydMean) > 1e-9) throw new InvalidDataException("footer ydMean mismatch/non-finite");
    }

    public static void ValidateDeck(int[] deck)
    {
        if (deck.Length != 54) throw new InvalidDataException("deck must have 54 cards");
        var counts = new int[15];
        foreach (var r in deck)
        {
            if (r is < 0 or > 14) throw new InvalidDataException("deck rank out of range");
            counts[r]++;
        }
        for (int r = 0; r <= 12; r++)
            if (counts[r] != 4) throw new InvalidDataException($"rank {r} occurs {counts[r]} times in deck");
        if (counts[13] != 1 || counts[14] != 1) throw new InvalidDataException("deck must contain one small and one big joker");
    }

    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
