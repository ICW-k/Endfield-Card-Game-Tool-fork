// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace ReplayCheck;

// PLAN_PARTIAL_TAKEOVER.md follow-up: attribution arms for the partial-takeover loss.
// Re-implements HyperDou-Net pure-play encoding in the harness so experimental
// variants can change what the partial arm feeds to the model without touching
// the product policy:
//   partial           - same inputs as HyperDouPolicy on a Full=false position (status quo)
//   partial-custom    - identical to partial, built by this encoder (validates the encoder)
//   oracle-state      - short partial sequence, but cumulative played/bombs/turn are the
//                       true full-game aggregates (isolates sequence loss from feature bias)
//   oracle-unseen     - partial inputs except unseen channel = true opponents' hands
//   feasible-unseen   - partial inputs with unseen rescaled to the opponents' remaining
//                       total (a product-feasible correction: only needs Counts)
// PLAN_PARTIAL_CARRY.md: robustness arms for carrying the old deal's cumulative
// stats across a re-anchor (all stats before the cut + in-partial history):
//   carried-perfect   - carried played/bombs/turn = true pre-cut aggregates
//   carried-staleN    - carried aggregates miss the last N pre-cut history entries
//   carried-dirty     - carried aggregates have one card of the last pre-cut play
//                       misread as a lower rank (BJ -> A, otherwise rank - 1)
public sealed class PartialVariantPolicy : IDisposable
{
    public static readonly string[] Variants =
        ["partial", "partial-custom", "oracle-state", "oracle-unseen", "oracle-played", "oracle-bombs", "feasible-unseen",
         "carried-perfect", "carried-stale1", "carried-stale2", "carried-stale3", "carried-dirty"];

    private readonly InferenceSession _model;
    private readonly string _variant;

    public PartialVariantPolicy(string modelPath, string variant)
    {
        if (!Variants.Contains(variant)) throw new ArgumentException("unknown variant " + variant);
        _variant = variant;
        using var options = new SessionOptions { IntraOpNumThreads = 2, InterOpNumThreads = 1 };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        _model = new InferenceSession(modelPath, options);
    }

    public void Dispose() => _model.Dispose();

    private readonly record struct Prefix(int State, int Main, int Length, int Remaining, int Min, Cards Picked)
    {
        public static readonly Prefix Root = new(0, 15, 0, 0, 0, default);
        public Prefix Next(int action)
        {
            if (State == 0)
                return action switch
                {
                    >= 41 and < 54 => new(1, action - 41, 1, 1, 0, Cards.Of(action - 41, 3)),
                    >= 54 and < 67 => new(2, action - 54, 1, 1, 0, Cards.Of(action - 54, 3)),
                    >= 80 and < 93 => new(3, action - 80, 1, 2, 0, Cards.Of(action - 80, 4)),
                    131 => Root with { State = 4 },
                    >= 115 and < 123 => new(6, action - 115, 0, 1, action - 115, default),
                    >= 105 and < 115 => new(7, action - 105, 0, 1, action - 105, default),
                    132 => Root with { State = 8 },
                    _ => throw new InvalidOperationException("Invalid move prefix")
                };
            if (State == 4) return new(5, action - 67, 1, 2, 0, Cards.Of(action - 67, 4));
            if (State == 8) return new(9, action - 93, 0, 1, action - 93, default);
            if (State == 9)
            {
                Cards core = default;
                for (int r = Main; r <= action - 93; ++r) core += Cards.Of(r, 3);
                int length = action - 93 - Main + 1;
                return new(10, Main, length, length, 0, core);
            }
            bool pair = action >= 15;
            int rank = pair ? action - 15 : action;
            return new(State == 10 ? (pair ? 12 : 11) : State, Main, Length, Remaining - 1,
                rank + (pair ? 1 : 0), Picked + Cards.Of(rank, pair ? 2 : 1));
        }
    }

    private static int TypeCode(Kind k) => k switch
    {
        Kind.Pass => 0, Kind.Single => 1, Kind.Pair => 2, Kind.Triple => 3,
        Kind.Bomb => 4, Kind.Rocket => 5, Kind.TripleSingle => 6, Kind.TriplePair => 7,
        Kind.Straight => 8, Kind.Pairs => 9, Kind.Plane => 10, Kind.PlaneSingles => 11,
        Kind.PlanePairs => 12, Kind.FourSingles => 13, Kind.FourPairs => 14,
        _ => throw new ArgumentException("Unknown combination")
    };

    private sealed record Snap(Cards[] Played, int[] Bombs, int Turn);

    private static bool IsBomb(Cards c) =>
        c.Count == 4 && Enumerable.Range(0, 13).Any(r => c[r] == 4) ||
        c.Count == 2 && c[13] == 1 && c[14] == 1;

    private static Snap[] Snapshots(Position truth)
    {
        var snaps = new Snap[truth.History.Length + 1];
        var played = new Cards[3];
        var bombs = new int[3];
        snaps[0] = new((Cards[])played.Clone(), (int[])bombs.Clone(), 0);
        for (int i = 0; i < truth.History.Length; i++)
        {
            var t = truth.History[i];
            played[(int)t.Seat] += t.Cards;
            if (IsBomb(t.Cards)) bombs[(int)t.Seat]++;
            snaps[i + 1] = new((Cards[])played.Clone(), (int[])bombs.Clone(), i + 1);
        }
        return snaps;
    }

    public Move Choose(Position p, Move[] moves, Position? truth)
    {
        foreach (var move in moves)
            if (!move.Cards.Empty && move.Cards == p.Hand)
                return move;

        bool carried = _variant.StartsWith("carried-", StringComparison.Ordinal);
        bool needsSnap = carried || _variant is "oracle-state" or "oracle-unseen" or "oracle-played" or "oracle-bombs";
        Snap[]? snaps = null;
        int cutIndex = 0;
        if (needsSnap)
        {
            if (truth is not { Full: true }) throw new InvalidOperationException("oracle/carried variant requires a full truth position");
            snaps = Snapshots(truth);
            cutIndex = truth.History.Length - p.History.Length;
            if (cutIndex < 0) throw new InvalidOperationException("partial history longer than truth");
        }

        // Current table target of the partial position (Trace.RestoreTarget restores it).
        Cards targetCards = default;
        Seat? targetSeat = null;
        int passes = 2;
        Move rival = default;
        if (!p.Full && p.Start.Target is { } target)
        {
            targetCards = Cards.Parse(string.Join(" ", target.Cards));
            rival = Rules.Parse(targetCards)[0];
            passes = p.Start.Passes;
            targetSeat = target.Seat;
        }
        int targetIndex = -1;
        if (needsSnap && targetSeat is { } ts)
            for (int i = cutIndex - 1; i >= 0; i--)
            {
                var h = truth!.History[i];
                if (!h.Cards.Empty && h.Seat == ts && h.Cards == targetCards) { targetIndex = i; break; }
            }

        // Base cumulative stats carried across the cut (PLAN_PARTIAL_CARRY.md).
        // Emulates product carry + Trace.RestoreTarget: the carried aggregates come
        // from the old deal's history (truth up to cutIndex, or stale/dirty), and the
        // target play on the desk is counted exactly once (already inside the carried
        // base, or added on top when the carried history does not include it).
        Cards[] carriedPlayed = new Cards[3];
        int[] carriedBombs = new int[3];
        int carriedTurn = 0;
        if (carried)
        {
            int keep = cutIndex;
            if (_variant.StartsWith("carried-stale", StringComparison.Ordinal))
                keep = Math.Max(0, cutIndex - int.Parse(_variant["carried-stale".Length..]));
            var baseSnap = snaps![keep];
            carriedPlayed = (Cards[])baseSnap.Played.Clone();
            carriedBombs = (int[])baseSnap.Bombs.Clone();
            carriedTurn = baseSnap.Turn;
            if (targetSeat is { } addSeat && addSeat != Seat.Self && (targetIndex < 0 || targetIndex >= keep))
                carriedPlayed[(int)addSeat] += targetCards;
            if (_variant == "carried-dirty")
            {
                // One card of the latest pre-cut play other than the current target
                // is misread as a lower rank (BJ -> A); fall back to another rank
                // with room so the carried counts stay within one deck.
                for (int i = keep - 1; i >= 0; i--)
                {
                    if (i == targetIndex) continue;
                    var action = truth!.History[i];
                    if (action.Cards.Empty) continue;
                    int seat = (int)action.Seat;
                    int r = action.Cards.Ranks(descending: true).First();
                    int to = r == 14 ? 11 : r == 0 ? 1 : r - 1;
                    if (carriedPlayed[seat][to] >= Cards.Deck[to])
                    {
                        to = -1;
                        for (int d = 1; d < 15 && to < 0; d++)
                            foreach (int cand in new[] { r - d, r + d })
                                if (cand is >= 0 and < 15 && cand != r && carriedPlayed[seat][cand] < Cards.Deck[cand])
                                {
                                    to = cand;
                                    break;
                                }
                    }
                    if (to < 0) continue;
                    carriedPlayed[seat] -= Cards.Of(r, 1);
                    carriedPlayed[seat] += Cards.Of(to, 1);
                    break;
                }
            }
        }

        var ranks = new List<byte>();
        var state = new List<byte>();
        var positions = new List<long>();
        int time = 0;

        Cards[] played = new Cards[3];
        int[] bombs = new int[3];
        int turnCount = 0;
        var counts = p.Start.Counts;
        if (!carried && targetSeat is { } restoreSeat && restoreSeat != Seat.Self)
            played[(int)restoreSeat] = targetCards;
        int role = (3 - (int)p.Start.Landlord) % 3;
        int preCut = 54 - p.Start.Counts.Total();

        void Emit(Prefix prefix, Snap? snap, bool needSnapForRow)
        {
            Cards hand = p.Start.Hand - played[0];
            // Per-rank effective played counts for me/down/up. Carried sums are
            // clamped to one deck per rank so a dirty arm never feeds out-of-range
            // values to the model.
            int[,] eff = new int[3, 15];
            if (carried)
            {
                for (int s = 0; s < 3; s++)
                    for (int r = 0; r < 15; r++)
                        eff[s, r] = Math.Min(Cards.Deck[r], carriedPlayed[s][r] + played[s][r]);
            }
            else
            {
                Cards[] src = _variant is "oracle-state" or "oracle-played" && needSnapForRow ? snap!.Played : played;
                for (int s = 0; s < 3; s++)
                    for (int r = 0; r < 15; r++)
                        eff[s, r] = src[s][r];
            }
            int[] effBombs = carried
                ? [carriedBombs[0] + bombs[0], carriedBombs[1] + bombs[1], carriedBombs[2] + bombs[2]]
                : _variant is "oracle-state" or "oracle-bombs" && needSnapForRow ? snap!.Bombs : bombs;
            int effTurn = carried
                ? carriedTurn + turnCount
                : _variant is "oracle-state" or "oracle-bombs" && needSnapForRow ? snap!.Turn : turnCount;
            int[] unseen = new int[15];
            for (int r = 0; r < 15; r++)
            {
                int hs = hand[r], me = eff[0, r], down = eff[1, r], up = eff[2, r];
                if (_variant is "oracle-state" or "oracle-unseen" or "oracle-played")
                {
                    if (!needSnapForRow) throw new InvalidOperationException("missing truth snapshot");
                    var tp = snap!.Played;
                    unseen[r] = Cards.Deck[r] - hs - tp[0][r] - tp[1][r] - tp[2][r];
                }
                else unseen[r] = Cards.Deck[r] - hs - me - down - up;
            }
            if (_variant == "feasible-unseen")
            {
                int rawTotal = unseen.Sum();
                int targetTotal = counts.Left + counts.Right;
                if (rawTotal > targetTotal && targetTotal > 0)
                {
                    var exact = unseen.Select(v => v * (double)targetTotal / rawTotal).ToArray();
                    var rounded = exact.Select(v => (int)Math.Floor(v)).ToArray();
                    int rem = targetTotal - rounded.Sum();
                    foreach (int r in Enumerable.Range(0, 15).OrderByDescending(r => exact[r] - rounded[r]).ThenBy(r => r))
                    {
                        if (rem <= 0) break;
                        if (rounded[r] < unseen[r]) { rounded[r]++; rem--; }
                    }
                    unseen = rounded;
                }
            }
            int bombsTotal = effBombs.Sum();
            int low = rival.Kind == Kind.Rocket ? Cards.Small :
                rival.Kind == Kind.Pass ? 0 : rival.High + 1 - rival.Length;
            for (int r = 0; r < 15; r++)
            {
                int hs = hand[r], me = eff[0, r], down = eff[1, r], up = eff[2, r];
                ranks.AddRange([(byte)hs, (byte)me, (byte)down, (byte)up, (byte)p.Start.Bottom[r],
                    (byte)prefix.Picked[r], (byte)rival.Cards[r], (byte)Math.Max(0, unseen[r])]);
            }
            state.AddRange([0, (byte)(passes == 2 ? 2 : 3), (byte)prefix.State, 0, (byte)role, (byte)role,
                4, 0, 0, 3, 0, 0, 0, (byte)(1 + Math.Min(bombsTotal, 5)),
                (byte)counts.Self, (byte)counts.Left, (byte)counts.Right,
                (byte)Math.Min(6, effBombs[0]), (byte)Math.Min(6, effBombs[1]), (byte)Math.Min(6, effBombs[2]),
                (byte)Math.Min(8, bombsTotal), (byte)TypeCode(rival.Kind), (byte)low, (byte)rival.Length,
                (byte)passes, (byte)prefix.Main, (byte)prefix.Length, (byte)prefix.Remaining,
                (byte)prefix.Min, (byte)Math.Min(effTurn / 3, 31)]);
            positions.Add(time++);
        }

        float[] RunModel()
        {
            int steps = positions.Count;
            using var results = _model.Run(
            [
                NamedOnnxValue.CreateFromTensor("ranks", new DenseTensor<byte>(ranks.ToArray(), new[] { steps, 15, 8 })),
                NamedOnnxValue.CreateFromTensor("state", new DenseTensor<byte>(state.ToArray(), new[] { steps, 30 })),
                NamedOnnxValue.CreateFromTensor("positions", new DenseTensor<long>(positions.ToArray(), new[] { steps }))
            ]);
            return results.Single().AsTensor<float>().ToArray();
        }

        for (int k = 0; k < p.History.Length; k++)
        {
            var turn = p.History[k];
            var options = Rules.Parse(turn.Cards);
            var move = options.First(m => turn.Cards.Empty || passes == 2 || m.Beats(rival));
            var sequence = HyperDouPolicy.EncodeMove(move);
            Snap? snap = needsSnap ? snaps![cutIndex + k] : null;
            if (turn.Seat == Seat.Self)
            {
                var prefix = Prefix.Root;
                for (int i = 0; i < sequence.Length; ++i)
                {
                    Emit(prefix, snap, needsSnap);
                    if (i + 1 < sequence.Length) prefix = prefix.Next(sequence[i]);
                }
            }
            else time += sequence.Length;
            if (move.Kind is Kind.Bomb or Kind.Rocket) bombs[(int)turn.Seat]++;
            played[(int)turn.Seat] += turn.Cards;
            counts = counts.Set(turn.Seat, turn.Remaining);
            turnCount++;
            if (turn.Cards.Empty)
            {
                if (++passes == 2) rival = default;
            }
            else { passes = 0; rival = move; }
        }

        Snap? finalSnap = needsSnap ? snaps![^1] : null;
        var candidates = moves.Select(m => (Move: m, Path: HyperDouPolicy.EncodeMove(m))).ToList();
        var basePrefix = Prefix.Root;
        for (int depth = 0; candidates.Count > 1; depth++)
        {
            Emit(basePrefix, finalSnap, needsSnap);
            var scores = RunModel();
            int best = candidates[0].Path[depth];
            float bestScore = scores[best];
            foreach (var c in candidates.Skip(1))
            {
                int id = c.Path[depth];
                if (scores[id] > bestScore || scores[id] == bestScore && id < best)
                {
                    best = id;
                    bestScore = scores[id];
                }
            }
            candidates.RemoveAll(c => c.Path[depth] != best);
            if (candidates.Count > 1) basePrefix = basePrefix.Next(best);
        }
        return candidates.Single().Move;
    }
}
