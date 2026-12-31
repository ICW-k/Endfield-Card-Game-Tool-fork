// SPDX-License-Identifier: AGPL-3.0-only
using System.Text.Json;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;

namespace ReplayCheck;

// Authoritative verifier for known-partner JSONL v1 (PLAN_ASSIST_KNOWN_PHASE2.md §3.3):
// meta/identity/resolved whitelist, card blocks, full rule replay with real Deal/Rules,
// score recomputation, oracle invariants, known_skip semantics, engine counter
// reconciliation and negative isolation checks.
public static class KnownCheck
{
    public static int Run(string path, string? modelFolder = null)
    {
        try
        {
            Verify(path, modelFolder);
            Console.WriteLine("OK " + path);
            return 0;
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine("INVALID " + path + ": " + ex.Message);
            return 1;
        }
    }

    private sealed class Counts
    {
        public int BaseSelf, CandSelf, CandUnique, CandNonUnique, CandKnownNonUnique, CandKnownInput, CandKnownUsed, CandOracleValid;
        public int SkipNull, SkipPrior, SkipFinish, SkipFallback, SkipInvalid, SkipUnsupportedDag, SkipBudget;
        public int MaxFinishHost, MaxEgTried, MaxDagTried, MaxOverridden, MaxFallback, MaxLazy;
        public int TianyiSearches, TianyiOverrides, TianyiFallbacks;
        public long TianyiWorlds;
    }

    public static void Verify(string path, string? modelFolder = null)
    {
        var lines = File.ReadAllLines(path);
        if (lines.Length < 3) throw new InvalidDataException("too few lines");
        using var metaDoc = JsonDocument.Parse(lines[0]);
        var meta = metaDoc.RootElement;
        if (Str(meta, "type") != "meta") throw new InvalidDataException("first line is not meta");
        if (meta.GetProperty("version").GetInt32() != 1) throw new InvalidDataException("meta version is not 1");
        if (Str(meta, "command") != "arena-known") throw new InvalidDataException("command is not arena-known");
        string scenario = Str(meta, "scenario") ?? "";
        if (scenario is not ("s1" or "s2" or "s3" or "s4" or "s5")) throw new InvalidDataException("unknown scenario: " + scenario);
        var (partnerSpec, landlordSpec) = AsymArena.ScenarioSpecs(scenario);
        string candSpec = Str(meta, "candidate") ?? "";
        string baseSpec = Str(meta, "baseline") ?? "";
        if (!KnownArena.IsCandidateSpec(candSpec)) throw new InvalidDataException("unexpected candidate spec: " + candSpec);
        if (baseSpec != "hyper") throw new InvalidDataException("baseline must be hyper");
        bool knownCandidate = KnownArena.IsKnownSpec(candSpec);
        if (meta.GetProperty("knownCandidate").GetBoolean() != knownCandidate)
            throw new InvalidDataException("knownCandidate flag mismatch with spec");
        if (Str(meta, "partner") != partnerSpec || Str(meta, "landlord") != landlordSpec)
            throw new InvalidDataException("partner/landlord spec mismatch with scenario");
        if (Str(meta, "candidateIdentity") != Arena.ExpectedIdentity(candSpec)) throw new InvalidDataException("candidateIdentity mismatch");
        if (Str(meta, "baselineIdentity") != "HyperDou-Net") throw new InvalidDataException("baselineIdentity mismatch");
        if (Str(meta, "partnerIdentity") != Arena.ExpectedIdentity(partnerSpec)) throw new InvalidDataException("partnerIdentity mismatch");
        if (Str(meta, "landlordIdentity") != Arena.ExpectedIdentity(landlordSpec)) throw new InvalidDataException("landlordIdentity mismatch");

        var seeds = meta.GetProperty("seeds").EnumerateArray().Select(x => x.GetInt32()).ToArray();
        int dealsPerSeed = meta.GetProperty("dealsPerSeed").GetInt32();
        if (seeds.Length != 1) throw new InvalidDataException("meta must contain exactly one seed");
        if (dealsPerSeed <= 0) throw new InvalidDataException("bad dealsPerSeed");
        if (meta.GetProperty("totalDeals").GetInt32() != dealsPerSeed) throw new InvalidDataException("meta totalDeals mismatch");

        var env = meta.GetProperty("env");
        if (Str(env, "maxBudgetMs") != "4000") throw new InvalidDataException("env maxBudgetMs != 4000");
        if (Str(env, "hyperdouThreads") != "5") throw new InvalidDataException("env hyperdouThreads != 5");
        if (Str(env, "rayonThreads") != "5") throw new InvalidDataException("env rayonThreads != 5");
        if (Str(env, "ompThreads") != "5") throw new InvalidDataException("env ompThreads != 5");

        VerifyResolved(meta.GetProperty("resolved"), candSpec, knownCandidate, modelFolder);

        using var footerDoc = JsonDocument.Parse(lines[^1]);
        var footer = footerDoc.RootElement;
        if (Str(footer, "type") != "summary" || !footer.GetProperty("finished").GetBoolean())
            throw new InvalidDataException("missing finished summary footer");
        if (Str(footer, "scenario") != scenario) throw new InvalidDataException("footer scenario mismatch");
        if (footer.GetProperty("totalDeals").GetInt32() != dealsPerSeed) throw new InvalidDataException("footer totalDeals mismatch");

        bool candMax = candSpec.StartsWith("max_", StringComparison.Ordinal);
        bool candTianyi = candSpec.StartsWith("tianyi1", StringComparison.Ordinal);
        string expectedCandName = candMax ? "HyperDou-Max (WP)" : candTianyi ? "Tianyi-Balanced" : "";
        if (expectedCandName.Length == 0) throw new InvalidDataException("unexpected candidate engine");

        var counts = new Counts();
        int expectedIndex = 0;
        int totalGames = 0, baseWins = 0, candWins = 0;
        for (int lineNo = 1; lineNo < lines.Length - 1; lineNo++)
        {
            using var dealDoc = JsonDocument.Parse(lines[lineNo]);
            var deal = dealDoc.RootElement;
            if (Str(deal, "type") != "deal") throw new InvalidDataException($"line {lineNo} is not a deal");
            int seed = deal.GetProperty("seed").GetInt32();
            int local = deal.GetProperty("deal").GetInt32();
            if (seed != seeds[0] || local != expectedIndex)
                throw new InvalidDataException($"deal order mismatch at line {lineNo}: got ({seed},{local}) expected ({seeds[0]},{expectedIndex})");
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
                string expectedEngine = arm == "cand" ? expectedCandName : "HyperDou-Net";
                bool oracleArm = knownCandidate && arm == "cand";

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
                        var partnerPlayed = default(Cards);
                        foreach (var t in pos.History) if (t.Seat == partnerSeat) partnerPlayed += t.Cards;
                        Cards expectedOracle = h1Cards - partnerPlayed;
                        VerifyDecision(lineNo, arm, ori, knownCandidate, candMax, candTianyi, oracleArm, n, pos, legal, cards, dec,
                            expectedEngine, expectedOracle, partnerSeat, counts);
                        if (arm == "base") { }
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
                var cnt = views[0].Current.Counts;
                int winnerSlot = cnt.Self == 0 ? 0 : cnt.Left == 0 ? 1 : 2;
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
        if (expectedIndex != dealsPerSeed) throw new InvalidDataException($"deal count {expectedIndex} != expected {dealsPerSeed}");
        if (footer.GetProperty("games").GetInt32() != totalGames) throw new InvalidDataException("footer games mismatch");
        if (footer.GetProperty("baseFarmerWins").GetInt32() != baseWins) throw new InvalidDataException("footer baseFarmerWins mismatch");
        if (footer.GetProperty("candFarmerWins").GetInt32() != candWins) throw new InvalidDataException("footer candFarmerWins mismatch");

        VerifyReconcile(footer.GetProperty("reconcile"), counts, knownCandidate, candMax, candTianyi);
        Console.WriteLine($"verified deals={dealsPerSeed} games={totalGames} baseWins={baseWins} candWins={candWins} " +
            $"candNonUnique={counts.CandNonUnique} knownNonUnique={counts.CandKnownNonUnique} knownUsed={counts.CandKnownUsed} fallback={counts.SkipFallback} invalid={counts.SkipInvalid}");
    }

    private static void VerifyDecision(int lineNo, string arm, string ori, bool knownCandidate, bool candMax, bool candTianyi, bool oracleArm,
        int turn, Position pos, Move[] legal, Cards actCards, JsonElement dec, string expectedEngine, Cards expectedOracle,
        Seat partnerSeat, Counts counts)
    {
        string where = $"line {lineNo} ({arm},{ori}) turn {turn}";
        int[] finalMove = IntArray(dec.GetProperty("finalMove"));
        int[] actRanks = actCards.Ranks(descending: true).ToArray();
        if (!finalMove.SequenceEqual(actRanks)) throw new InvalidDataException($"{where}: finalMove != action");
        if (dec.GetProperty("legalCountHost").GetInt32() != legal.Length) throw new InvalidDataException($"{where}: legalCountHost mismatch");
        if (Str(dec, "engine") != expectedEngine) throw new InvalidDataException($"{where}: engine mismatch");
        if (Str(dec, "role") != "farmer") throw new InvalidDataException($"{where}: role must be farmer");
        bool unique = legal.Length == 1;
        if (dec.GetProperty("unique").GetBoolean() != unique) throw new InvalidDataException($"{where}: unique flag mismatch");
        string shortcut = Str(dec, "shortcut") ?? "";
        if ((shortcut == "unique_host") != unique) throw new InvalidDataException($"{where}: unique_host shortcut inconsistent");
        if (Str(dec, "leaderRole") is { } lr)
        {
            string expectLeader = pos.Target.Length == 0 || pos.Leader == null ? "lead"
                : pos.Leader == pos.Landlord ? "landlord" : "partner";
            if (lr != expectLeader) throw new InvalidDataException($"{where}: leaderRole mismatch");
        }

        bool hasOracle = dec.TryGetProperty("oracleHand", out var oh) && oh.ValueKind != JsonValueKind.Null;
        int[]? oracleRanks = hasOracle ? IntArray(oh) : null;
        bool oracleValid = dec.GetProperty("oracleValid").GetBoolean();
        bool knownInput = dec.GetProperty("knownInput").GetBoolean();
        bool knownUsed = dec.GetProperty("knownUsed").GetBoolean();
        string? knownSkip = Str(dec, "knownSkip");
        bool hasTrace = dec.TryGetProperty("trace", out var trEl) && trEl.ValueKind == JsonValueKind.Object;
        bool hasSearch = dec.TryGetProperty("search", out var srEl) && srEl.ValueKind == JsonValueKind.Object;

        bool candArm = arm == "cand";
        if (candArm) counts.CandSelf++; else counts.BaseSelf++;

        if (unique)
        {
            if (hasOracle || oracleValid || knownInput || knownUsed) throw new InvalidDataException($"{where}: unique decision known fields must be empty");
            if (knownSkip != "unique") throw new InvalidDataException($"{where}: unique decision knownSkip must be unique");
            if (hasTrace || hasSearch) throw new InvalidDataException($"{where}: unique_host decision must not carry trace/search");
            if (candArm) counts.CandUnique++;
            return;
        }
        if (candArm) counts.CandNonUnique++;

        bool isKnownOracleArm = oracleArm;
        if (arm == "base" || !knownCandidate)
        {
            // Isolation: base arm and plain (non-known) candidate never carry oracle or known flags.
            if (hasOracle || oracleValid || knownInput || knownUsed) throw new InvalidDataException($"{where}: non-known arm must not carry oracle/known flags");
            if (knownSkip != null) throw new InvalidDataException($"{where}: non-known arm knownSkip must be null (got {knownSkip})");
            if (arm == "base")
            {
                if (hasTrace || hasSearch) throw new InvalidDataException($"{where}: base arm must not carry trace/search");
                return;
            }
            // Cand plain arm: trace/search allowed for engine reconciliation, known flags must stay off.
            if (!hasTrace || !hasSearch) throw new InvalidDataException($"{where}: candidate decision missing trace/search");
            var trP = trEl;
            if (trP.GetProperty("knownMode").GetBoolean() || trP.GetProperty("knownInput").GetBoolean() || trP.GetProperty("knownUsed").GetBoolean())
                throw new InvalidDataException($"{where}: plain candidate trace carries known flags");
            if (trP.TryGetProperty("knownSkip", out var ksP) && ksP.ValueKind != JsonValueKind.Null)
                throw new InvalidDataException($"{where}: plain candidate trace knownSkip must be null");
            VerifySearch(where, dec, srEl, trP, finalMove, candMax, candTianyi, knownUsed: false, knownSkip: null, counts);
            return;
        }

        // Candidate known arm, non-unique.
        counts.CandKnownNonUnique++;
        if (!hasOracle) throw new InvalidDataException($"{where}: known arm missing oracleHand");
        if (!oracleRanks!.SequenceEqual(expectedOracle.Ranks(descending: true).ToArray()))
            throw new InvalidDataException($"{where}: oracleHand != true partner remaining hand");
        if (!oracleValid) throw new InvalidDataException($"{where}: oracleValid must be true");
        counts.CandOracleValid++;
        if (!knownInput) throw new InvalidDataException($"{where}: knownInput must be true");
        counts.CandKnownInput++;
        if (!hasTrace || !hasSearch) throw new InvalidDataException($"{where}: known decision missing trace/search");
        var tr = trEl;
        var sr = srEl;
        if (!tr.GetProperty("knownMode").GetBoolean()) throw new InvalidDataException($"{where}: trace.knownMode must be true");
        if (!tr.GetProperty("knownInput").GetBoolean()) throw new InvalidDataException($"{where}: trace.knownInput must be true");
        bool traceKnownUsed = tr.GetProperty("knownUsed").GetBoolean();
        if (traceKnownUsed != knownUsed) throw new InvalidDataException($"{where}: record knownUsed != trace.knownUsed");
        string? traceSkip = Str(tr, "knownSkip");
        if (traceSkip != knownSkip) throw new InvalidDataException($"{where}: record knownSkip != trace.knownSkip");
        string? allowed = knownSkip switch
        {
            null or "prior-only" or "finish" or "fallback" or "invalid-known" or "unsupported-dag" or "budget" => knownSkip,
            _ => throw new InvalidDataException($"{where}: bad knownSkip {knownSkip}")
        };
        switch (allowed)
        {
            case null: counts.SkipNull++; break;
            case "prior-only": counts.SkipPrior++; break;
            case "finish": counts.SkipFinish++; break;
            case "fallback": counts.SkipFallback++; break;
            case "invalid-known": counts.SkipInvalid++; break;
            case "unsupported-dag": counts.SkipUnsupportedDag++; break;
            case "budget": counts.SkipBudget++; break;
        }
        if (knownSkip == "invalid-known") throw new InvalidDataException($"{where}: invalid-known must not occur in experiment files");
        if (knownUsed)
        {
            if (knownSkip != null) throw new InvalidDataException($"{where}: knownUsed=true requires knownSkip=null");
            counts.CandKnownUsed++;
        }
        else if (knownSkip == null)
        {
            throw new InvalidDataException($"{where}: knownSkip=null requires knownUsed=true");
        }

        bool finishAvailable = legal.Any(m => !m.Cards.Empty && m.Cards == pos.Hand);
        if (knownSkip == "finish")
        {
            if (!finishAvailable || !finalMove.SequenceEqual(pos.Hand.Ranks(descending: true).ToArray()))
                throw new InvalidDataException($"{where}: knownSkip=finish without host finish shortcut");
            if (candMax && Str(tr, "source") != "finish_host") throw new InvalidDataException($"{where}: Max finish skip source mismatch");
            if (candTianyi && Str(tr, "source") != "finish") throw new InvalidDataException($"{where}: Tianyi finish skip source mismatch");
        }
        if (knownSkip == "fallback")
        {
            if (!tr.TryGetProperty("searchFallback", out var sf) || sf.ValueKind != JsonValueKind.True)
                throw new InvalidDataException($"{where}: fallback skip requires search.fallback=true");
            if (candMax && Str(tr, "actualPolicy") != "net") throw new InvalidDataException($"{where}: Max fallback actualPolicy must be net");
        }
        if (candMax && knownUsed)
        {
            if (tr.TryGetProperty("sidecarKnownWorld", out var skw) && skw.ValueKind != JsonValueKind.True)
                throw new InvalidDataException($"{where}: Max knownUsed requires sidecar known_world=true");
            if (!(tr.TryGetProperty("sidecarKnownWorld", out var skw2) && skw2.ValueKind == JsonValueKind.True))
                throw new InvalidDataException($"{where}: Max knownUsed missing sidecar known_world=true");
            if (!(tr.TryGetProperty("sidecarKnownWorldUsed", out var sku) && sku.ValueKind == JsonValueKind.True))
                throw new InvalidDataException($"{where}: Max knownUsed missing sidecar known_world_used=true");
            if (!tr.GetProperty("egTried").GetBoolean()) throw new InvalidDataException($"{where}: Max knownUsed requires eg_tried=true");
        }
        if (candTianyi && knownUsed)
        {
            if (Str(tr, "source") != "pimc") throw new InvalidDataException($"{where}: Tianyi knownUsed requires source=pimc");
            if (sr.GetProperty("worlds").GetInt32() != 1) throw new InvalidDataException($"{where}: Tianyi knownUsed requires worlds=1");
        }
        if (candTianyi && knownSkip == "prior-only")
        {
            string? src = Str(tr, "source");
            if (src is not ("prior" or "single-candidate" or "budget" or "too-expensive"))
                throw new InvalidDataException($"{where}: Tianyi prior-only unexpected source {src}");
        }
        if (candMax && knownSkip == "prior-only")
        {
            if (tr.GetProperty("egTried").GetBoolean()) throw new InvalidDataException($"{where}: Max prior-only should not have eg_tried");
            if (tr.TryGetProperty("sidecarKnownWorldUsed", out var sku) && sku.ValueKind == JsonValueKind.True)
                throw new InvalidDataException($"{where}: Max prior-only must not report known_world_used");
        }
        if (candMax && knownSkip == "unsupported-dag")
        {
            if (!(tr.TryGetProperty("sidecarKnownSkip", out var sks) && sks.ValueKind == JsonValueKind.String && sks.GetString() == "unsupported-dag"))
                throw new InvalidDataException($"{where}: unsupported-dag requires sidecar known_skip");
        }
        VerifySearch(where, dec, sr, tr, finalMove, candMax, candTianyi, knownUsed, knownSkip, counts);
    }

    private static void VerifySearch(string where, JsonElement dec, JsonElement sr, JsonElement tr, int[] finalMove,
        bool candMax, bool candTianyi, bool knownUsed, string? knownSkip, Counts counts)
    {
        bool attempted = sr.GetProperty("attempted").GetBoolean();
        int? worlds = sr.TryGetProperty("worlds", out var w) && w.ValueKind == JsonValueKind.Number ? w.GetInt32() : null;
        int? candidates = sr.TryGetProperty("candidates", out var c) && c.ValueKind == JsonValueKind.Number ? c.GetInt32() : null;
        int[]? priorMove = sr.TryGetProperty("priorMove", out var pm) && pm.ValueKind == JsonValueKind.Array ? IntArray(pm) : null;
        bool overridden = sr.GetProperty("overridden").GetBoolean();
        bool fallback = sr.GetProperty("fallback").GetBoolean();

        bool traceAttempted = tr.GetProperty("searchAttempted").GetBoolean();
        if (attempted != traceAttempted) throw new InvalidDataException($"{where}: search.attempted != trace.searchAttempted");
        if (overridden != (tr.TryGetProperty("overridden", out var ov) && ov.ValueKind == JsonValueKind.True))
            throw new InvalidDataException($"{where}: search.overridden != trace.overridden");
        bool traceFallback = tr.TryGetProperty("searchFallback", out var sf) && sf.ValueKind == JsonValueKind.True;
        if (fallback != traceFallback) throw new InvalidDataException($"{where}: search.fallback != trace.searchFallback");
        if (priorMove != null && !priorMove.SequenceEqual(finalMove))
        {
            if (!overridden) throw new InvalidDataException($"{where}: finalMove != priorMove but overridden=false");
        }
        if (overridden && priorMove != null && priorMove.SequenceEqual(finalMove))
            throw new InvalidDataException($"{where}: overridden=true but finalMove == priorMove");
        if (knownUsed && !attempted) throw new InvalidDataException($"{where}: knownUsed requires search.attempted=true");

        if (candTianyi)
        {
            if (tr.GetProperty("searchCandidates").ValueKind == JsonValueKind.Number)
            {
                if (candidates == null || candidates != tr.GetProperty("searchCandidates").GetInt32())
                    throw new InvalidDataException($"{where}: search.candidates != trace.searchCandidates");
            }
            int worldsInt = worlds ?? 0;
            if (traceAttempted && !fallback && worldsInt > 0 && candidates != null)
            {
                counts.TianyiSearches++;
                counts.TianyiWorlds += (long)worldsInt * candidates.Value;
                if (overridden) counts.TianyiOverrides++;
            }
            else if (traceAttempted && fallback)
            {
                counts.TianyiFallbacks++;
            }
            if (candMax) throw new InvalidDataException($"{where}: engine kind mismatch");
        }
        if (candMax)
        {
            if (Str(tr, "source") == "finish_host") counts.MaxFinishHost++;
            if (tr.GetProperty("egTried").GetBoolean()) counts.MaxEgTried++;
            if (tr.GetProperty("dagTried").GetBoolean()) counts.MaxDagTried++;
            if (overridden) counts.MaxOverridden++;
            if (fallback) counts.MaxFallback++;
            string? reason = Str(tr, "fallbackReason");
            if (fallback && reason is "budget" or "incomplete-state" or "sidecar-unavailable") counts.MaxLazy++;
            if (candTianyi) throw new InvalidDataException($"{where}: engine kind mismatch");
        }
    }

    private static void VerifyReconcile(JsonElement rec, Counts c, bool knownCandidate, bool candMax, bool candTianyi)
    {
        void Eq(string name, long expected)
        {
            if (!rec.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Number || v.GetInt64() != expected)
                throw new InvalidDataException($"reconcile.{name} mismatch: expected {expected}");
        }
        Eq("baseSelfDecisions", c.BaseSelf);
        Eq("candSelfDecisions", c.CandSelf);
        Eq("candUnique", c.CandUnique);
        Eq("candNonUnique", c.CandNonUnique);
        Eq("candKnownNonUnique", c.CandKnownNonUnique);
        Eq("candKnownInput", c.CandKnownInput);
        Eq("candKnownUsed", c.CandKnownUsed);
        Eq("candKnownSkipNull", c.SkipNull);
        Eq("candKnownSkipPriorOnly", c.SkipPrior);
        Eq("candKnownSkipFinish", c.SkipFinish);
        Eq("candKnownSkipFallback", c.SkipFallback);
        Eq("candKnownSkipInvalid", c.SkipInvalid);
        Eq("candKnownSkipUnsupportedDag", c.SkipUnsupportedDag);
        Eq("candKnownSkipBudget", c.SkipBudget);
        Eq("candKnownSkipOther", 0);
        Eq("candOracleValid", c.CandOracleValid);

        if (knownCandidate)
        {
            if (c.CandKnownNonUnique != c.CandNonUnique) throw new InvalidDataException("known candidate: known non-unique decisions must cover all non-unique decisions");
            if (c.CandKnownInput != c.CandNonUnique) throw new InvalidDataException("known candidate: knownInput must cover all non-unique decisions");
            if (c.CandOracleValid != c.CandNonUnique) throw new InvalidDataException("known candidate: oracleValid must cover all non-unique decisions");
            if (c.SkipInvalid != 0) throw new InvalidDataException("invalid-known must be 0");
            if (c.CandKnownUsed < 0 || c.SkipNull != c.CandKnownUsed) throw new InvalidDataException("known skip null count != knownUsed");
            if (c.SkipNull + c.SkipPrior + c.SkipFinish + c.SkipFallback + c.SkipUnsupportedDag + c.SkipBudget != c.CandNonUnique)
                throw new InvalidDataException("knownSkip categories do not sum to non-unique decisions");
        }
        else
        {
            if (c.CandKnownNonUnique != 0 || c.CandKnownInput != 0 || c.CandKnownUsed != 0 || c.CandOracleValid != 0)
                throw new InvalidDataException("plain candidate must have zero known counts");
            if (c.SkipNull + c.SkipPrior + c.SkipFinish + c.SkipFallback + c.SkipUnsupportedDag + c.SkipBudget + c.SkipInvalid != 0)
                throw new InvalidDataException("plain candidate must have zero skip counts");
        }

        if (!rec.TryGetProperty("engine", out var eng) || eng.ValueKind != JsonValueKind.Object)
            throw new InvalidDataException("reconcile.engine missing");
        string kind = Str(eng, "kind") ?? "";
        if (candMax)
        {
            if (kind != "max") throw new InvalidDataException("reconcile.engine.kind must be max");
            long Get(string name) => eng.GetProperty(name).GetInt64();
            long calls = Get("calls"), unique = Get("unique"), finish = Get("finishShortcuts"), lazy = Get("lazySpinShortcuts");
            long requests = Get("requests"), successes = Get("successes"), failures = Get("failures");
            long fallbacks = Get("fallbacks"), decisions = Get("decisions"), endgames = Get("endgameSearches");
            long dags = Get("dagSearches"), overrides = Get("overrides");
            if (unique != 0) throw new InvalidDataException("max.unique must be 0 (runner shortcuts unique moves)");
            if (calls != c.CandNonUnique) throw new InvalidDataException($"max.calls {calls} != candNonUnique {c.CandNonUnique}");
            if (requests != successes + failures) throw new InvalidDataException("max.requests != successes + failures");
            if (calls != finish + fallbacks + successes) throw new InvalidDataException("max.calls != finish + fallbacks + successes");
            if (decisions != successes) throw new InvalidDataException($"max.decisions {decisions} != successes {successes}");
            if (finish != c.MaxFinishHost) throw new InvalidDataException($"max.finishShortcuts {finish} != decision finish_host {c.MaxFinishHost}");
            if (fallbacks != c.MaxFallback + c.SkipInvalid) throw new InvalidDataException($"max.fallbacks {fallbacks} != fallback skips {c.MaxFallback}+{c.SkipInvalid}");
            if (lazy != c.MaxLazy) throw new InvalidDataException($"max.lazySpinShortcuts {lazy} != lazy fallbacks {c.MaxLazy}");
            if (endgames != c.MaxEgTried) throw new InvalidDataException($"max.endgameSearches {endgames} != eg_tried {c.MaxEgTried}");
            if (dags != c.MaxDagTried) throw new InvalidDataException($"max.dagSearches {dags} != dag_tried {c.MaxDagTried}");
            if (overrides != c.MaxOverridden) throw new InvalidDataException($"max.overrides {overrides} != overridden {c.MaxOverridden}");
            if (knownCandidate && c.CandKnownUsed > c.MaxEgTried) throw new InvalidDataException("knownUsed exceeds endgame searches");
        }
        else if (candTianyi)
        {
            if (kind != "tianyi") throw new InvalidDataException("reconcile.engine.kind must be tianyi");
            long searches = eng.GetProperty("searches").GetInt64();
            long overrides = eng.GetProperty("overrides").GetInt64();
            long fallbacks = eng.GetProperty("fallbacks").GetInt64();
            long worlds = eng.GetProperty("simulatedWorlds").GetInt64();
            if (searches != c.TianyiSearches) throw new InvalidDataException($"tianyi.searches {searches} != {c.TianyiSearches}");
            if (overrides != c.TianyiOverrides) throw new InvalidDataException($"tianyi.overrides {overrides} != {c.TianyiOverrides}");
            if (fallbacks != c.TianyiFallbacks) throw new InvalidDataException($"tianyi.fallbacks {fallbacks} != {c.TianyiFallbacks}");
            if (worlds != c.TianyiWorlds) throw new InvalidDataException($"tianyi.simulatedWorlds {worlds} != {c.TianyiWorlds}");
            if (!knownCandidate && c.CandKnownUsed != 0) throw new InvalidDataException("plain tianyi knownUsed must be 0");
            if (knownCandidate && c.CandKnownUsed > c.TianyiSearches) throw new InvalidDataException("knownUsed exceeds tianyi searches");
        }
        else throw new InvalidDataException("unexpected engine kind");
    }

    private static void VerifyResolved(JsonElement resolved, string candSpec, bool knownCandidate, string? modelFolder)
    {
        bool candMax = candSpec.StartsWith("max_", StringComparison.Ordinal);
        bool candTianyi = candSpec.StartsWith("tianyi1", StringComparison.Ordinal);
        var maxEl = resolved.GetProperty("max");
        var tianyiEl = resolved.GetProperty("tianyi");
        if (candMax)
        {
            if (maxEl.ValueKind != JsonValueKind.Object) throw new InvalidDataException("resolved.max missing for max candidate");
            if (maxEl.GetProperty("knownMode").GetBoolean() != knownCandidate) throw new InvalidDataException("resolved.max.knownMode mismatch");
            if (Str(maxEl, "objective") != "wp") throw new InvalidDataException("resolved.max.objective != wp");
            if (maxEl.GetProperty("blueprint_only").GetBoolean()) throw new InvalidDataException("resolved.max.blueprint_only must be false");
            if (maxEl.GetProperty("force_search").GetBoolean()) throw new InvalidDataException("resolved.max.force_search must be false");
            if (maxEl.GetProperty("midgame_dag_requested").GetBoolean() || maxEl.GetProperty("midgame_dag_effective").GetBoolean())
                throw new InvalidDataException("resolved.max midgame dag must be off");
            if (Str(maxEl, "farmer_mode") != "strict_eg16") throw new InvalidDataException("resolved.max.farmer_mode != strict_eg16");
            if (maxEl.GetProperty("endgame_cards").GetInt32() != 24) throw new InvalidDataException("resolved.max.endgame_cards != 24");
            if (Math.Abs(maxEl.GetProperty("conf_landlord").GetDouble() - 0.80) > 1e-9) throw new InvalidDataException("resolved.max.conf_landlord mismatch");
            if (Math.Abs(maxEl.GetProperty("conf_farmer").GetDouble() - 0.68) > 1e-9) throw new InvalidDataException("resolved.max.conf_farmer mismatch");
            if (maxEl.GetProperty("node_budget").GetInt32() != 30000) throw new InvalidDataException("resolved.max.node_budget != 30000");
            if (maxEl.GetProperty("threads_torch").GetInt32() != 5) throw new InvalidDataException("resolved.max.threads_torch != 5");
            if (Str(maxEl, "threads_rayon") != "5") throw new InvalidDataException("resolved.max.threads_rayon != 5");
            if (!maxEl.TryGetProperty("digests", out var dg) || dg.ValueKind != JsonValueKind.Object)
                throw new InvalidDataException("resolved.max.digests missing");
            foreach (var key in new[] { "max_sidecar.py", "doudizhu_rs.pyd", "hyperdou/pub_mmd_dls.py", "hyperdou/max_player.py",
                         "weights/hyperdou_net_v1.0_bf16.pt", "weights/yomi_ftt_v1.0.pt", "weights/search_value_v1.0.pt" })
                if (!dg.TryGetProperty(key, out var dv) || dv.ValueKind != JsonValueKind.String || string.IsNullOrEmpty(dv.GetString()))
                    throw new InvalidDataException("resolved.max.digests missing " + key);
        }
        else if (maxEl.ValueKind != JsonValueKind.Null) throw new InvalidDataException("resolved.max must be null for tianyi candidate");

        if (candTianyi)
        {
            if (tianyiEl.ValueKind != JsonValueKind.Object) throw new InvalidDataException("resolved.tianyi missing for tianyi candidate");
            if (Str(tianyiEl, "mode") != "Tianyi-Balanced") throw new InvalidDataException("resolved.tianyi.mode mismatch");
            if (tianyiEl.GetProperty("worlds").GetInt32() != 24) throw new InvalidDataException("resolved.tianyi.worlds != 24");
            if (tianyiEl.GetProperty("candidateLimit").GetInt32() != 3) throw new InvalidDataException("resolved.tianyi.candidateLimit != 3");
            if (Math.Abs(tianyiEl.GetProperty("priorBonus").GetDouble() - 0.05) > 1e-9) throw new InvalidDataException("resolved.tianyi.priorBonus mismatch");
            if (Math.Abs(tianyiEl.GetProperty("margin").GetDouble() - 0.15) > 1e-9) throw new InvalidDataException("resolved.tianyi.margin mismatch");
            if (Math.Abs(tianyiEl.GetProperty("capMs").GetDouble() - 900) > 1e-9) throw new InvalidDataException("resolved.tianyi.capMs mismatch");
            if (tianyiEl.GetProperty("endgameAll").GetBoolean()) throw new InvalidDataException("resolved.tianyi.endgameAll must be false");
            if (tianyiEl.GetProperty("maxTotal").GetInt32() != 16) throw new InvalidDataException("resolved.tianyi.maxTotal != 16");
            if (!tianyiEl.GetProperty("opponentEnabled").GetBoolean()) throw new InvalidDataException("resolved.tianyi.opponentEnabled must be true");
            if (Str(tianyiEl, "rolloutVariant") != "wp") throw new InvalidDataException("resolved.tianyi.rolloutVariant != wp");
            if (!tianyiEl.GetProperty("rolloutAvailable").GetBoolean()) throw new InvalidDataException("resolved.tianyi.rolloutAvailable must be true");
            int expectThreads = Math.Clamp(Environment.ProcessorCount, 1, 6);
            if (tianyiEl.GetProperty("threads").GetInt32() != expectThreads) throw new InvalidDataException($"resolved.tianyi.threads != {expectThreads}");
            if (tianyiEl.GetProperty("knownMode").GetBoolean() != knownCandidate) throw new InvalidDataException("resolved.tianyi.knownMode mismatch");
            if (tianyiEl.GetProperty("knownWorlds").GetInt32() != (knownCandidate ? 1 : 0)) throw new InvalidDataException("resolved.tianyi.knownWorlds mismatch");
        }
        else if (tianyiEl.ValueKind != JsonValueKind.Null) throw new InvalidDataException("resolved.tianyi must be null for max candidate");

        var files = resolved.GetProperty("modelFiles");
        if (files.ValueKind != JsonValueKind.Array) throw new InvalidDataException("resolved.modelFiles must be an array");
        var list = files.EnumerateArray().ToArray();
        if (list.Length != KnownArena.ModelFilePaths.Length) throw new InvalidDataException("resolved.modelFiles count mismatch");
        for (int i = 0; i < list.Length; i++)
        {
            string expectPath = KnownArena.ModelFilePaths[i];
            if (Str(list[i], "path") != expectPath) throw new InvalidDataException($"resolved.modelFiles[{i}].path != {expectPath}");
            long size = list[i].GetProperty("size").GetInt64();
            if (size <= 0) throw new InvalidDataException($"resolved.modelFiles[{i}] ({expectPath}) missing size");
            if (!string.IsNullOrWhiteSpace(modelFolder))
            {
                var full = Path.Combine(Path.GetFullPath(modelFolder), expectPath.Replace('/', Path.DirectorySeparatorChar));
                if (!File.Exists(full)) throw new InvalidDataException("model file missing on disk: " + expectPath);
                if (new FileInfo(full).Length != size) throw new InvalidDataException("model file size mismatch: " + expectPath);
            }
        }
    }

    private static int[] IntArray(JsonElement e) => e.EnumerateArray().Select(x => x.GetInt32()).ToArray();
    private static string? Str(JsonElement e, string name) =>
        e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
}
