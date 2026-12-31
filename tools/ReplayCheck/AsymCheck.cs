// SPDX-License-Identifier: AGPL-3.0-only
using System.Text.Json;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;

namespace ReplayCheck;

// Authoritative verifier for asymmetric partner JSONL v3 (PLAN_WEAK_PARTNER.md v2):
// structure, card blocks, full rule replay with real Deal/Rules, score/winner
// recomputation, decision/action consistency and partner-aware trace invariants.
public static class AsymCheck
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
        if (meta.GetProperty("version").GetInt32() != 3) throw new InvalidDataException("meta version is not 3");
        string scenario = Str(meta, "scenario") ?? "";
        if (scenario is not ("s1" or "s2" or "s3" or "s4" or "s5")) throw new InvalidDataException("unknown scenario: " + scenario);
        var (partnerSpec, landlordSpec) = AsymArena.ScenarioSpecs(scenario);
        string candSpec = Str(meta, "candidate") ?? "";
        string baseSpec = Str(meta, "baseline") ?? "";
        if (candSpec != "hyper_pa" || baseSpec != "hyper") throw new InvalidDataException("unexpected candidate/baseline specs");
        if (Str(meta, "partner") != partnerSpec || Str(meta, "landlord") != landlordSpec)
            throw new InvalidDataException("partner/landlord spec mismatch with scenario");
        var env = meta.GetProperty("env");
        int paN = env.GetProperty("paN").GetInt32();
        if (paN is not (8 or 16)) throw new InvalidDataException("meta env.paN invalid");
        int paBudget = env.GetProperty("paBudgetMs").GetInt32();
        if (paBudget <= 0) throw new InvalidDataException("meta env.paBudgetMs invalid");
        string expectCand = PartnerAwareHyperPolicy.IdentityFor(paN);
        if (Str(meta, "candidateIdentity") != expectCand) throw new InvalidDataException("candidateIdentity mismatch");
        if (Str(meta, "baselineIdentity") != "HyperDou-Net") throw new InvalidDataException("baselineIdentity mismatch");
        if (Str(meta, "partnerIdentity") != Arena.ExpectedIdentity(partnerSpec)) throw new InvalidDataException("partnerIdentity mismatch");
        if (Str(meta, "landlordIdentity") != Arena.ExpectedIdentity(landlordSpec)) throw new InvalidDataException("landlordIdentity mismatch");
        var seeds = meta.GetProperty("seeds").EnumerateArray().Select(x => x.GetInt32()).ToArray();
        int dealsPerSeed = meta.GetProperty("dealsPerSeed").GetInt32();
        if (dealsPerSeed <= 0 || seeds.Length == 0) throw new InvalidDataException("bad seeds/dealsPerSeed");
        int totalExpected = seeds.Length * dealsPerSeed;
        if (meta.GetProperty("totalDeals").GetInt32() != totalExpected) throw new InvalidDataException("meta totalDeals mismatch");

        using var footerDoc = JsonDocument.Parse(lines[^1]);
        var footer = footerDoc.RootElement;
        if (Str(footer, "type") != "summary" || !footer.GetProperty("finished").GetBoolean())
            throw new InvalidDataException("missing finished summary footer");
        if (Str(footer, "scenario") != scenario) throw new InvalidDataException("footer scenario mismatch");
        if (footer.GetProperty("totalDeals").GetInt32() != totalExpected) throw new InvalidDataException("footer totalDeals mismatch");

        int expectedIndex = 0;
        int totalGames = 0, baseWins = 0, candWins = 0;
        int sampleErrors = 0, altInvalids = 0;
        long baseDecisions = 0, candDecisions = 0;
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
            int[] deck = IntArray(deal.GetProperty("deck"));
            ArenaCheck.ValidateDeck(deck);
            int[] bottom = IntArray(deal.GetProperty("bottom"));
            if (!bottom.SequenceEqual(deck[51..])) throw new InvalidDataException($"line {lineNo}: bottom != deck[51..]");
            int[] h0 = IntArray(deal.GetProperty("h0"));
            int[] h1 = IntArray(deal.GetProperty("h1"));
            int[] h2 = IntArray(deal.GetProperty("h2"));
            if (!h0.SequenceEqual(deck[..17]) || !h1.SequenceEqual(deck[17..34]) || !h2.SequenceEqual(deck[34..51]))
                throw new InvalidDataException($"line {lineNo}: h0/h1/h2 do not match deck slices");
            Cards bottomCards = Cards.From(bottom);
            Cards h0Cards = Cards.From(h0), h1Cards = Cards.From(h1), h2Cards = Cards.From(h2);
            Cards landlordCards = h2Cards + bottomCards;

            var gamesEl = deal.GetProperty("games");
            if (gamesEl.GetArrayLength() != 4) throw new InvalidDataException($"line {lineNo}: expected 4 games");
            bool[,] seen = new bool[2, 2];
            foreach (var game in gamesEl.EnumerateArray())
            {
                string arm = Str(game, "arm") ?? throw new InvalidDataException($"line {lineNo}: arm missing");
                string ori = Str(game, "orientation") ?? throw new InvalidDataException($"line {lineNo}: orientation missing");
                if (arm is not ("base" or "cand")) throw new InvalidDataException($"line {lineNo}: bad arm {arm}");
                if (ori is not ("L" or "R")) throw new InvalidDataException($"line {lineNo}: bad orientation {ori}");
                int ai = arm == "base" ? 0 : 1;
                int oi = ori == "L" ? 0 : 1;
                if (seen[ai, oi]) throw new InvalidDataException($"line {lineNo}: duplicate game ({arm},{ori})");
                seen[ai, oi] = true;
                totalGames++;

                Seat landlordSeat = ori == "L" ? Seat.Left : Seat.Right;
                Seat partnerSeat = ori == "L" ? Seat.Right : Seat.Left;
                if (game.GetProperty("landlordSeat").GetInt32() != (int)landlordSeat) throw new InvalidDataException($"line {lineNo}: landlordSeat mismatch ({arm},{ori})");
                if (game.GetProperty("partnerSeat").GetInt32() != (int)partnerSeat) throw new InvalidDataException($"line {lineNo}: partnerSeat mismatch ({arm},{ori})");
                if (game.GetProperty("selfSeat").GetInt32() != (int)Seat.Self) throw new InvalidDataException($"line {lineNo}: selfSeat mismatch ({arm},{ori})");

                int[][] seatHands = game.GetProperty("seatHands").EnumerateArray().Select(IntArray).ToArray();
                if (seatHands.Length != 3) throw new InvalidDataException($"line {lineNo}: seatHands must have 3 entries ({arm},{ori})");
                int[][] expectSeatHands =
                [
                    h0Cards.Ranks(descending: true).ToArray(),
                    (ori == "L" ? landlordCards : h1Cards).Ranks(descending: true).ToArray(),
                    (ori == "L" ? h1Cards : landlordCards).Ranks(descending: true).ToArray(),
                ];
                for (int s = 0; s < 3; s++)
                    if (!seatHands[s].SequenceEqual(expectSeatHands[s]))
                        throw new InvalidDataException($"line {lineNo}: seatHands[{s}] mismatch ({arm},{ori})");

                int[][] actions = game.GetProperty("actions").EnumerateArray().Select(IntArray).ToArray();
                if (game.GetProperty("turns").GetInt32() != actions.Length) throw new InvalidDataException($"line {lineNo}: turns != actions length ({arm},{ori})");
                if (actions.Length == 0) throw new InvalidDataException($"line {lineNo}: empty actions ({arm},{ori})");

                Seat[] slots = [landlordSeat, landlordSeat.Next(), landlordSeat.Next().Next()];
                int selfSlot = -1;
                Cards[] initial = new Cards[3];
                for (int i = 0; i < 3; i++)
                {
                    Seat s = slots[i];
                    if (s == landlordSeat) initial[i] = landlordCards;
                    else if (s == partnerSeat) initial[i] = h1Cards;
                    else { initial[i] = h0Cards; selfSlot = i; }
                }
                if (selfSlot < 0) throw new InvalidDataException($"line {lineNo}: self slot missing");
                string expectedEngine = arm == "cand" ? expectCand : "HyperDou-Net";

                var views = initial.Select((h, i) => new Deal(DealStart.New((Seat)((3 - i) % 3), h, bottomCards))).ToArray();
                var decisionsByTurn = new Dictionary<int, JsonElement>();
                foreach (var dec in game.GetProperty("selfDecisions").EnumerateArray())
                {
                    int turn = dec.GetProperty("turn").GetInt32();
                    if (!decisionsByTurn.TryAdd(turn, dec)) throw new InvalidDataException($"line {lineNo}: duplicate decision turn {turn} ({arm},{ori})");
                }

                int n = 0;
                int decisionsSeen = 0;
                for (; n < actions.Length; n++)
                {
                    int index = n % 3;
                    var pos = views[index].Current;
                    if (pos.Finished) throw new InvalidDataException($"line {lineNo}: action after finish ({arm},{ori} turn {n})");
                    var legal = pos.Legal();
                    Cards cards;
                    try { cards = Cards.From(actions[n]); }
                    catch (Exception ex) { throw new InvalidDataException($"line {lineNo}: bad cards ({arm},{ori} turn {n}): {ex.Message}"); }
                    Move? selected = null;
                    foreach (var m in legal)
                        if (m.Cards == cards) { selected = m; break; }
                    if (selected == null)
                        throw new InvalidDataException($"line {lineNo}: illegal move ({arm},{ori} turn {n} slot {index}) cards [{string.Join(",", actions[n])}]");

                    if (index == selfSlot)
                    {
                        if (!decisionsByTurn.TryGetValue(n, out var dec))
                            throw new InvalidDataException($"line {lineNo}: missing self decision ({arm},{ori} turn {n})");
                        decisionsSeen++;
                        VerifyDecision(lineNo, arm, ori, n, pos, legal, cards, dec, expectedEngine, paN, paBudget, ref sampleErrors, ref altInvalids);
                        if (arm == "base") baseDecisions++; else candDecisions++;
                    }
                    else if (decisionsByTurn.ContainsKey(n))
                    {
                        throw new InvalidDataException($"line {lineNo}: decision recorded for non-self seat ({arm},{ori} turn {n})");
                    }

                    for (int i = 0; i < 3; i++)
                    {
                        var state = views[i].Current;
                        views[i].Commit(state.Active, cards, TimeSpan.FromSeconds(n), Evidence.Simulation);
                    }
                    if (views[index].Current.Finished) { n++; break; }
                }
                if (n != actions.Length) throw new InvalidDataException($"line {lineNo}: actions continue after game finished ({arm},{ori})");
                if (!views[0].Current.Finished) throw new InvalidDataException($"line {lineNo}: game did not finish ({arm},{ori})");
                if (decisionsSeen != decisionsByTurn.Count) throw new InvalidDataException($"line {lineNo}: extra decision records ({arm},{ori})");
                foreach (int turn in decisionsByTurn.Keys)
                    if (turn >= actions.Length) throw new InvalidDataException($"line {lineNo}: decision turn out of range ({arm},{ori} turn {turn})");

                bool landlordWon = views[0].Current.Won == true;
                var counts = views[0].Current.Counts;
                int winnerSlot = counts.Self == 0 ? 0 : counts.Left == 0 ? 1 : 2;
                Seat winnerSeat = slots[winnerSlot];
                int bombs = SimTable.BombCount(views[0].Current.History);
                int mult = 1 << Math.Min(bombs, 5);
                int payoff = landlordWon ? -mult : mult;
                if (game.GetProperty("winnerSeat").GetInt32() != (int)winnerSeat) throw new InvalidDataException($"line {lineNo}: winnerSeat mismatch ({arm},{ori})");
                if (game.GetProperty("landlordWon").GetBoolean() != landlordWon) throw new InvalidDataException($"line {lineNo}: landlordWon mismatch ({arm},{ori})");
                if (game.GetProperty("farmerTeamWon").GetBoolean() != !landlordWon) throw new InvalidDataException($"line {lineNo}: farmerTeamWon mismatch ({arm},{ori})");
                if (game.GetProperty("bombs").GetInt32() != bombs) throw new InvalidDataException($"line {lineNo}: bombs mismatch ({arm},{ori})");
                if (game.GetProperty("mult").GetInt32() != mult) throw new InvalidDataException($"line {lineNo}: mult mismatch ({arm},{ori})");
                if (game.GetProperty("unitScore").GetInt32() != payoff) throw new InvalidDataException($"line {lineNo}: unitScore mismatch ({arm},{ori})");
                if (game.GetProperty("farmPayoff").GetInt32() != payoff) throw new InvalidDataException($"line {lineNo}: farmPayoff mismatch ({arm},{ori})");
                if (!landlordWon) { if (arm == "base") baseWins++; else candWins++; }
            }
            if (!seen[0, 0] || !seen[0, 1] || !seen[1, 0] || !seen[1, 1])
                throw new InvalidDataException($"line {lineNo}: missing a game arm/orientation");
            expectedIndex++;
        }
        if (expectedIndex != totalExpected) throw new InvalidDataException($"deal count {expectedIndex} != expected {totalExpected}");
        if (footer.GetProperty("games").GetInt32() != totalGames) throw new InvalidDataException("footer games mismatch");
        if (footer.GetProperty("baseFarmerWins").GetInt32() != baseWins) throw new InvalidDataException("footer baseFarmerWins mismatch");
        if (footer.GetProperty("candFarmerWins").GetInt32() != candWins) throw new InvalidDataException("footer candFarmerWins mismatch");
        Console.WriteLine($"verified deals={totalExpected} games={totalGames} baseDecisions={baseDecisions} candDecisions={candDecisions} baseWins={baseWins} candWins={candWins} sampleErrors={sampleErrors} altInvalids={altInvalids}");
    }

    private static void VerifyDecision(int lineNo, string arm, string ori, int turn, Position pos, Move[] legal, Cards actCards,
        JsonElement dec, string expectedEngine, int paN, int paBudget, ref int sampleErrors, ref int altInvalids)
    {
        string where = $"line {lineNo} ({arm},{ori}) turn {turn}";
        int[] finalMove = IntArray(dec.GetProperty("finalMove"));
        int[] actRanks = actCards.Ranks(descending: true).ToArray();
        if (!finalMove.SequenceEqual(actRanks)) throw new InvalidDataException($"{where}: finalMove != action");
        if (dec.GetProperty("legalCountHost").GetInt32() != legal.Length) throw new InvalidDataException($"{where}: legalCountHost mismatch");
        if (Str(dec, "engine") != expectedEngine) throw new InvalidDataException($"{where}: engine mismatch");
        if (Str(dec, "role") != "farmer") throw new InvalidDataException($"{where}: role must be farmer");
        bool unique = legal.Length == 1;
        string shortcut = Str(dec, "shortcut") ?? "";
        if ((shortcut == "unique_host") != unique) throw new InvalidDataException($"{where}: unique_host shortcut inconsistent");
        string expectLeader = pos.Target.Length == 0 || pos.Leader == null ? "lead"
            : pos.Leader == pos.Landlord ? "landlord" : "partner";
        if (Str(dec, "leaderRole") != expectLeader) throw new InvalidDataException($"{where}: leaderRole mismatch");

        if (unique)
        {
            foreach (var field in new[] { "paTriggered", "paApplied", "paReason", "paWorlds", "paPassWins", "paAltWins", "paBudgetMs", "paMs", "paBaseMove", "paAltMove" })
                if (dec.TryGetProperty(field, out var v) && v.ValueKind != JsonValueKind.Null)
                    throw new InvalidDataException($"{where}: unique_host decision must not carry trace field {field}");
            return;
        }

        if (arm == "base")
        {
            foreach (var field in new[] { "paTriggered", "paApplied", "paReason", "paWorlds", "paPassWins", "paAltWins", "paBaseMove", "paAltMove" })
                if (dec.TryGetProperty(field, out var v) && v.ValueKind != JsonValueKind.Null)
                    throw new InvalidDataException($"{where}: baseline decision must not carry guard field {field}");
            if (Str(dec, "actualPolicy") != "HyperDou-Net") throw new InvalidDataException($"{where}: baseline actualPolicy mismatch");
            return;
        }

        // Candidate arm non-unique: full guard trace required.
        if (!dec.TryGetProperty("paTriggered", out var pt) || pt.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
            throw new InvalidDataException($"{where}: missing paTriggered");
        bool triggered = pt.GetBoolean();
        bool applied = dec.GetProperty("paApplied").GetBoolean();
        string reason = Str(dec, "paReason") ?? throw new InvalidDataException($"{where}: missing paReason");
        int worlds = dec.GetProperty("paWorlds").GetInt32();
        int passWins = dec.GetProperty("paPassWins").GetInt32();
        int altWins = dec.GetProperty("paAltWins").GetInt32();
        int budgetMs = dec.GetProperty("paBudgetMs").GetInt32();
        if (budgetMs != paBudget) throw new InvalidDataException($"{where}: paBudgetMs {budgetMs} != {paBudget}");
        if (!dec.TryGetProperty("paBaseMove", out var bmEl) || bmEl.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException($"{where}: missing paBaseMove");
        int[] baseRanks = IntArray(bmEl);
        Cards baseCards;
        try { baseCards = Cards.From(baseRanks); }
        catch (Exception ex) { throw new InvalidDataException($"{where}: bad paBaseMove: {ex.Message}"); }
        Move? baseMove = null;
        foreach (var m in legal) if (m.Cards == baseCards) { baseMove = m; break; }
        if (baseMove == null) throw new InvalidDataException($"{where}: paBaseMove is not legal");
        bool basePass = baseMove.Value.Cards.Empty;
        bool anyAlt = legal.Any(m => !m.Cards.Empty);
        if (triggered != (basePass && anyAlt))
            throw new InvalidDataException($"{where}: paTriggered inconsistent with state");

        int[]? altRanks = null;
        if (dec.TryGetProperty("paAltMove", out var amEl) && amEl.ValueKind != JsonValueKind.Null)
        {
            if (amEl.ValueKind != JsonValueKind.Array) throw new InvalidDataException($"{where}: paAltMove must be array or null");
            altRanks = IntArray(amEl);
        }
        Move? altMove = null;
        if (altRanks != null)
        {
            try
            {
                Cards ac = Cards.From(altRanks);
                foreach (var m in legal) if (m.Cards == ac && !m.Cards.Empty) { altMove = m; break; }
            }
            catch (ArgumentException) { /* alt-invalid path may carry an unparsable raw value; handled below */ }
        }
        if (applied != (reason == "ok" && altWins > passWins))
            throw new InvalidDataException($"{where}: paApplied inconsistent with reason/wins");

        if (!triggered)
        {
            if (applied) throw new InvalidDataException($"{where}: applied while not triggered");
            if (reason is not ("net-not-pass" or "no-alternative"))
                throw new InvalidDataException($"{where}: unexpected non-trigger reason {reason} in asym runner");
            if (reason == "net-not-pass" && basePass) throw new InvalidDataException($"{where}: net-not-pass but base is pass");
            if (reason == "no-alternative" && (!basePass || anyAlt)) throw new InvalidDataException($"{where}: no-alternative inconsistent");
            if (worlds != 0 || passWins != 0 || altWins != 0) throw new InvalidDataException($"{where}: counts must be 0 when not triggered");
            if (altRanks != null) throw new InvalidDataException($"{where}: paAltMove must be null when not triggered");
            if (!finalMove.SequenceEqual(baseRanks)) throw new InvalidDataException($"{where}: finalMove != paBaseMove");
            return;
        }

        // Triggered: base must be pass.
        if (!basePass) throw new InvalidDataException($"{where}: triggered but paBaseMove not pass");
        switch (reason)
        {
            case "ok":
                if (worlds != paN) throw new InvalidDataException($"{where}: ok worlds {worlds} != N {paN}");
                if (passWins < 0 || passWins > paN || altWins < 0 || altWins > paN) throw new InvalidDataException($"{where}: wins out of range");
                if (altMove == null) throw new InvalidDataException($"{where}: ok requires legal non-pass paAltMove");
                if (applied && !finalMove.SequenceEqual(altRanks!)) throw new InvalidDataException($"{where}: applied finalMove != paAltMove");
                if (!applied && !finalMove.SequenceEqual(baseRanks)) throw new InvalidDataException($"{where}: not applied finalMove != paBaseMove");
                break;
            case "budget":
                if (applied) throw new InvalidDataException($"{where}: budget applied");
                if (altRanks != null) throw new InvalidDataException($"{where}: budget paAltMove must be null");
                if (worlds != 0 || passWins != 0 || altWins != 0) throw new InvalidDataException($"{where}: budget counts must be 0");
                if (!finalMove.SequenceEqual(baseRanks)) throw new InvalidDataException($"{where}: budget finalMove != paBaseMove");
                break;
            case "alt-invalid":
                if (applied) throw new InvalidDataException($"{where}: alt-invalid applied");
                if (altRanks == null) throw new InvalidDataException($"{where}: alt-invalid must record raw paAltMove");
                if (worlds != 0 || passWins != 0 || altWins != 0) throw new InvalidDataException($"{where}: alt-invalid counts must be 0");
                if (!finalMove.SequenceEqual(baseRanks)) throw new InvalidDataException($"{where}: alt-invalid finalMove != paBaseMove");
                altInvalids++;
                break;
            case "timeout":
            case "sample-error":
                if (applied) throw new InvalidDataException($"{where}: {reason} applied");
                if (altMove == null) throw new InvalidDataException($"{where}: {reason} requires legal non-pass paAltMove");
                if (worlds < 0 || worlds > paN) throw new InvalidDataException($"{where}: {reason} worlds out of range");
                if (passWins < 0 || passWins > worlds || altWins < 0 || altWins > worlds) throw new InvalidDataException($"{where}: {reason} wins out of range");
                if (!finalMove.SequenceEqual(baseRanks)) throw new InvalidDataException($"{where}: {reason} finalMove != paBaseMove");
                if (reason == "sample-error") sampleErrors++;
                break;
            default:
                throw new InvalidDataException($"{where}: bad paReason {reason}");
        }
    }

    private static int[] IntArray(JsonElement e) => e.EnumerateArray().Select(x => x.GetInt32()).ToArray();
    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
