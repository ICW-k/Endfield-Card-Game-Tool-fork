// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;
using Microsoft.ML.OnnxRuntime;
using static Endfield.CardGame.UiText;

namespace Endfield.CardGame.Core;

// Encoding compatible with HyperDou-Net v1.0 pure-play. No simulator state or
// sampled opponent hands are needed. See tools/export_hyperdou.py.
public sealed class HyperDouPolicy : ILocalPolicy
{
    private readonly bool _jointDecode;
    public string Name { get; }
    private readonly InferenceSession _model;

    public HyperDouPolicy(string path, bool jointDecode = false)
    {
        _model = Inference.Open(path);
        _jointDecode = jointDecode;
        // "HyperDou-Net|decode=joint" is the Arena identity for the experimental
        // joint-decoding switch; default stays exactly "HyperDou-Net".
        Name = jointDecode ? "HyperDou-Net|decode=joint" : "HyperDou-Net";
    }

    public BidDecision Bid(Auction auction)
    {
        // Map successive positive claims to increasing bids, with the bottom hidden.
        var prior = auction.ModelPrior;
        byte[] ranks = new byte[120], state = new byte[30];
        for (int r = 0; r < 15; r++)
        {
            ranks[r*8] = (byte)auction.Hand[r];
            ranks[r*8+4] = 5;
            ranks[r*8+7] = (byte)(Cards.Deck[r]-auction.Hand[r]);
        }
        state[0] = 1;
        state[3] = state[5] = 3;
        state[4] = (byte)prior.Length;
        for (int i=0;i<prior.Length;i++)
            state[6+i] = prior[i] == 0 ? (byte)1 : (byte)(1 + ++state[9]);
        state[13] = (byte)(state[9] >= 2 ? 1 : 0);
        state[14] = state[15] = state[16] = 17;
        state[25] = 15;
        var logits = Inference.Run(_model, Inference.Tensor("ranks",ranks,1,15,8),
            Inference.Tensor("state",state,1,30), Inference.Tensor("positions", new long[]{prior.Length},1));
        var scores = logits[125..129];
        int[] legal = [0, .. Enumerable.Range(1+state[9],3-state[9])];
        int choice = legal.MaxBy(i=>scores[i]);
        return new(auction,choice != 0,Name,prior,legal,scores,choice);
    }

    private static int TypeCode(Kind k) => k switch
    {
        Kind.Pass => 0, Kind.Single => 1, Kind.Pair => 2, Kind.Triple => 3,
        Kind.Bomb => 4, Kind.Rocket => 5, Kind.TripleSingle => 6, Kind.TriplePair => 7,
        Kind.Straight => 8, Kind.Pairs => 9, Kind.Plane => 10, Kind.PlaneSingles => 11,
        Kind.PlanePairs => 12, Kind.FourSingles => 13, Kind.FourPairs => 14,
        _ => throw new ArgumentException(Tr("未知牌型", "Unknown combination"))
    };

    public static int[] EncodeMove(Move move)
    {
        int r = move.High, low = r - move.Length + 1;
        IEnumerable<int> Pairs() => move.Wings.Ranks().Distinct().Select(x => 15 + x);
        return move.Kind switch
        {
            Kind.Pass => [123], Kind.Single => [r], Kind.Pair => [15 + r],
            Kind.Triple => [28 + r], Kind.Bomb => [67 + r], Kind.Rocket => [124],
            Kind.TripleSingle => [41 + r, move.Wings.Highest],
            Kind.TriplePair => [54 + r, 15 + move.Wings.Highest],
            Kind.FourSingles => [80 + r, ..move.Wings.Ranks()],
            Kind.FourPairs => [131, 67 + r, ..Pairs()],
            Kind.Straight => [115 + low, 93 + r],
            Kind.Pairs => [105 + low, 93 + r],
            Kind.Plane => [132, 93 + low, 93 + r, 133],
            Kind.PlaneSingles => [132, 93 + low, 93 + r, ..move.Wings.Ranks()],
            Kind.PlanePairs => [132, 93 + low, 93 + r, ..Pairs()],
            _ => throw new ArgumentException(Tr("未知牌型", "Unknown combination"))
        };
    }

    // A prefix is the part of one move the model has already selected.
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
                    _ => throw new InvalidOperationException(Tr("非法动作前缀", "Invalid move prefix"))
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

    private sealed class Trace
    {
        private readonly DealStart _start;
        private readonly List<byte> _ranks = [], _state = [];
        private readonly List<long> _positions = [];
        private readonly Cards[] _played = new Cards[3];
        private readonly int[] _bombs = new int[3];
        private readonly int _role;
        private Cards _ownPlayed;
        private int _turn, _time, _passes = 2;
        private CardCounts _counts;
        private Move _rival;

        public Trace(DealStart start)
        {
            _start = start;
            _role = (3 - (int)start.Landlord) % 3;
            _counts = start.Counts;
            // PLAN_PARTIAL_CARRY.md: a re-anchored partial deal resumes from the
            // old deal's cumulative statistics instead of zero.
            if (!start.Full && start.Carried is { } carried)
            {
                for (int i = 0; i < 3; i++)
                {
                    _played[i] = carried.Played((Seat)i);
                    _bombs[i] = carried.Bombs((Seat)i);
                }
                _turn = carried.Turns;
            }
        }

        public void RestoreTarget()
        {
            if (_start.Target == null) return;
            var cards = Cards.Parse(string.Join(" ", _start.Target.Cards));
            _rival = Rules.Parse(cards)[0];
            _passes = _start.Passes;
            if (_start.Target.Seat != Seat.Self)
                _played[(int)_start.Target.Seat] = Cards.AddClamped(_played[(int)_start.Target.Seat], cards);
        }

        private Trace(Trace other)
        {
            _start = other._start;
            _ranks = new List<byte>(other._ranks);
            _state = new List<byte>(other._state);
            _positions = new List<long>(other._positions);
            _played = (Cards[])other._played.Clone();
            _bombs = (int[])other._bombs.Clone();
            _role = other._role;
            _ownPlayed = other._ownPlayed;
            _turn = other._turn;
            _time = other._time;
            _passes = other._passes;
            _counts = other._counts;
            _rival = other._rival;
        }

        public Trace Clone() => new(this);

        public void Observe(Prefix prefix)
        {
            _positions.Add(_time++);
            // Hand is always the start hand minus the cards played inside this
            // record; the carried part of _played[0] was played before the cut.
            Cards hand = _start.Hand - _ownPlayed;
            for (int r = 0; r < 15; ++r)
            {
                int hs = hand[r], me = _played[0][r], down = _played[1][r], up = _played[2][r];
                _ranks.AddRange([(byte)hs, (byte)me, (byte)down, (byte)up, (byte)_start.Bottom[r],
                    (byte)prefix.Picked[r], (byte)_rival.Cards[r],
                    (byte)Math.Max(0, Cards.Deck[r] - hs - me - down - up)]);
            }
            int bombs = _bombs.Sum();
            int low = _rival.Kind == Kind.Rocket ? Cards.Small :
                _rival.Kind == Kind.Pass ? 0 : _rival.High + 1 - _rival.Length;
            // In pure mode seat zero is the fixed landlord. No bidding is automated.
            _state.AddRange([0, (byte)(_passes == 2 ? 2 : 3), (byte)prefix.State, 0, (byte)_role, (byte)_role,
                4, 0, 0, 3, 0, 0, 0, (byte)(1 + Math.Min(bombs, 5)),
                (byte)_counts.Self, (byte)_counts.Left, (byte)_counts.Right,
                (byte)Math.Min(6, _bombs[0]), (byte)Math.Min(6, _bombs[1]), (byte)Math.Min(6, _bombs[2]),
                (byte)Math.Min(8, bombs), (byte)TypeCode(_rival.Kind), (byte)low, (byte)_rival.Length,
                (byte)_passes, (byte)prefix.Main, (byte)prefix.Length, (byte)prefix.Remaining,
                (byte)prefix.Min, (byte)Math.Min(_turn / 3, 31)]);
        }

        public void Replay(Turn turn)
        {
            var options = Rules.Parse(turn.Cards);
            var move = options.First(m => turn.Cards.Empty || _passes == 2 || m.Beats(_rival));
            var sequence = EncodeMove(move);
            if (turn.Seat == Seat.Self)
            {
                var prefix = Prefix.Root;
                for (int i = 0; i < sequence.Length; ++i)
                {
                    Observe(prefix);
                    if (i + 1 < sequence.Length) prefix = prefix.Next(sequence[i]);
                }
            }
            else _time += sequence.Length;
            if (move.Kind is Kind.Bomb or Kind.Rocket) _bombs[(int)turn.Seat]++;
            _played[(int)turn.Seat] = Cards.AddClamped(_played[(int)turn.Seat], turn.Cards);
            if (turn.Seat == Seat.Self) _ownPlayed = Cards.AddClamped(_ownPlayed, turn.Cards);
            _counts = _counts.Set(turn.Seat, turn.Remaining);
            _turn++;
            if (turn.Cards.Empty)
            {
                if (++_passes == 2) _rival = default;
            }
            else { _passes = 0; _rival = move; }
        }

        public float[] Run(InferenceSession model) => Inference.Run(model,
            Inference.Tensor("ranks", _ranks.ToArray(), _positions.Count, 15, 8),
            Inference.Tensor("state", _state.ToArray(), _positions.Count, 30),
            Inference.Tensor("positions", _positions.ToArray(), _positions.Count));

        public byte[] Ranks() => _ranks.ToArray();
        public byte[] State() => _state.ToArray();
    }

    public Move Choose(Position p, Move[] moves, CancellationToken cancel, TimeSpan? budget = null)
    {
        cancel.ThrowIfCancellationRequested();
        // Win/loss Net: a legal whole-hand finish wins immediately in standard rules.
        // Keep this before model inference (cancellation already observed above).
        foreach (var move in moves)
            if (!move.Cards.Empty && move.Cards == p.Hand)
                return move;
        if (_jointDecode) return ChooseJoint(p, moves, cancel);
        var trace = new Trace(p.Start);
        if (!p.Full) trace.RestoreTarget();
        foreach (var t in p.History) trace.Replay(t);
        var candidates = moves.Select(m => (Move: m, Path: EncodeMove(m))).ToList();
        var prefix = Prefix.Root;
        // Mask each neural choice with the prefixes of legal complete moves.
        for (int depth = 0; candidates.Count > 1; depth++)
        {
            cancel.ThrowIfCancellationRequested();
            trace.Observe(prefix);
            var scores = trace.Run(_model);
            var choice = candidates.Select(c => c.Path[depth]).MinBy(id => (-scores[id], id));
            candidates.RemoveAll(c => c.Path[depth] != choice);
            if (candidates.Count > 1) prefix = prefix.Next(choice);
        }
        cancel.ThrowIfCancellationRequested();
        return candidates.Single().Move;
    }

    public sealed record HintChoice(Move Move, bool PassPreferred, double PassProbability, double MoveProbability, HintOption[] Ranked);

    // Hints mode: the model's own choice plus the probability of that choice and
    // of passing (if passing is legal). Auto play never calls this (fast path stays).
    public HintChoice ChooseHint(Position p, Move[] moves, CancellationToken cancel, bool active, int top = 3)
    {
        cancel.ThrowIfCancellationRequested();
        var clear = ClearHand(p, moves);
        if (clear is { } whole)
        {
            var only = new[] { new HintOption(whole, 1) };
            return new(whole, false, 0, 1, only);
        }
        var rank = Rank(p, moves, cancel, active ? top : 1);
        bool passPreferred = rank.PassExists && (rank.Ranked.Length == 0 || rank.PassProb > rank.Ranked[0].Probability + 1e-12);
        Move chosen = passPreferred ? rank.PassMove : rank.Ranked.Length > 0 ? rank.Ranked[0].Move : rank.PassMove;
        double chosenProb = passPreferred ? rank.PassProb : rank.Ranked.Length > 0 ? rank.Ranked[0].Probability : 0;
        return new(chosen, passPreferred, rank.PassProb, chosenProb, rank.Ranked);
    }

    // Test seam: the ranks/state inputs of the last observation row at p,
    // i.e. what the model sees when ranking moves at this position.
    internal static (byte[] Ranks, byte[] State) RootFeatures(Position p)
    {
        var trace = new Trace(p.Start);
        if (!p.Full) trace.RestoreTarget();
        foreach (var t in p.History) trace.Replay(t);
        trace.Observe(Prefix.Root);
        return (trace.Ranks()[^120..], trace.State()[^30..]);
    }

    private Move? ClearHand(Position p, Move[] moves)
    {
        foreach (var move in moves)
            if (!move.Cards.Empty && move.Cards == p.Hand) return move;
        return null;
    }

    private sealed record RankOutcome(Move PassMove, bool PassExists, double PassProb, HintOption[] Ranked);

    // Best-first search over the legal-move prefix trie using the same ONNX model
    // and the same masked softmax as normal decoding. A node's probability is the
    // product of branch probabilities along its prefix; it is an upper bound for
    // any completion below it. Only the most promising prefixes are expanded, so
    // the top non-pass moves and the pass probability cost a handful of forwards.
    private RankOutcome Rank(Position p, Move[] moves, CancellationToken cancel, int topK)
    {
        var baseTrace = new Trace(p.Start);
        if (!p.Full) baseTrace.RestoreTarget();
        foreach (var t in p.History) baseTrace.Replay(t);
        var paths = moves.Select(EncodeMove).ToArray();
        var passIndex = -1;
        for (int i = 0; i < moves.Length; i++)
            if (moves[i].Kind == Kind.Pass) { passIndex = i; break; }
        Move passMove = passIndex >= 0 ? moves[passIndex] : default;
        double passProb = 0;
        bool passFound = false;
        var completed = new List<HintOption>();

        float[] Logits(int[] seq)
        {
            var trace = baseTrace.Clone();
            var prefix = Prefix.Root;
            foreach (int id in seq)
            {
                trace.Observe(prefix);
                prefix = prefix.Next(id);
            }
            trace.Observe(prefix);
            return trace.Run(_model);
        }

        // Branch softmax over the distinct next actions present among legal moves.
        (int Id, int[] Idx, double Prob)[] Branch(int[] idx, int depth, float[] logits)
        {
            var groups = idx.GroupBy(i => paths[i][depth]).OrderBy(g => g.Key).ToArray();
            double max = groups.Max(g => (double)logits[g.Key]);
            double sum = 0;
            var exps = new double[groups.Length];
            for (int i = 0; i < groups.Length; i++)
            {
                exps[i] = Math.Exp(logits[groups[i].Key] - max);
                sum += exps[i];
            }
            var result = new (int, int[], double)[groups.Length];
            for (int i = 0; i < groups.Length; i++)
                result[i] = (groups[i].Key, groups[i].ToArray(), exps[i] / sum);
            return result;
        }

        void Complete(int index, double prob)
        {
            if (moves[index].Kind == Kind.Pass) { passProb = prob; passFound = true; }
            else completed.Add(new HintOption(moves[index], prob));
        }

        const int ForwardCap = 24;
        int forwards = 1;
        var queue = new PriorityQueue<(int[] Idx, int[] Seq, double Prob), double>();
        var rootLogits = Logits([]);
        foreach (var b in Branch(Enumerable.Range(0, moves.Length).ToArray(), 0, rootLogits))
        {
            if (b.Idx.Length == 1) Complete(b.Idx[0], b.Prob);
            else queue.Enqueue((b.Idx, [b.Id], b.Prob), -b.Prob);
        }
        double Kth() => completed.Count >= topK
            ? completed.OrderByDescending(x => x.Probability).ElementAt(topK - 1).Probability
            : double.NegativeInfinity;
        while (queue.Count > 0 && forwards < ForwardCap)
        {
            cancel.ThrowIfCancellationRequested();
            if (completed.Count >= topK && queue.TryPeek(out _, out double peek) && -peek <= Kth() + 1e-15) break;
            var node = queue.Dequeue();
            var logits = Logits(node.Seq);
            forwards++;
            foreach (var b in Branch(node.Idx, node.Seq.Length, logits))
            {
                double prob = node.Prob * b.Prob;
                if (b.Idx.Length == 1) Complete(b.Idx[0], prob);
                else queue.Enqueue((b.Idx, [.. node.Seq, b.Id], prob), -prob);
            }
        }
        var ranked = completed.OrderByDescending(x => x.Probability)
            .ThenBy(x => string.Join(",", EncodeMove(x.Move)), StringComparer.Ordinal)
            .Take(topK).ToArray();
        return new(passMove, passFound, passProb, ranked);
    }

    // Experimental joint-probability decoding (ported from review_v3/Program.cs):
    // argmax over complete legal moves using the same ONNX weights and the same
    // legal-prefix conditional logits. Shared history observation is cloned per
    // prefix node; best-first on -log P(prefix) yields the exact joint argmax
    // among legal moves because each completion adds non-negative cost.
    private Move ChooseJoint(Position p, Move[] moves, CancellationToken cancel)
    {
        var baseTrace = new Trace(p.Start);
        if (!p.Full) baseTrace.RestoreTarget();
        foreach (var turn in p.History) baseTrace.Replay(turn);
        var paths = moves.Select(EncodeMove).ToArray();
        var queue = new PriorityQueue<(int[] Idx, int[] Seq), double>();
        queue.Enqueue((Enumerable.Range(0, moves.Length).ToArray(), []), 0);
        while (queue.TryDequeue(out var node, out double cost))
        {
            cancel.ThrowIfCancellationRequested();
            if (node.Idx.Length == 1) return moves[node.Idx[0]];
            int depth = node.Seq.Length;
            var trace = baseTrace.Clone();
            var prefix = Prefix.Root;
            foreach (int id in node.Seq)
            {
                trace.Observe(prefix);
                prefix = prefix.Next(id);
            }
            trace.Observe(prefix);
            var logits = trace.Run(_model);
            var branches = node.Idx.GroupBy(i => paths[i][depth]).OrderBy(g => g.Key).ToArray();
            double max = branches.Max(g => logits[g.Key]);
            double logZ = max + Math.Log(branches.Sum(g => Math.Exp(logits[g.Key] - max)));
            foreach (var g in branches)
                queue.Enqueue((g.ToArray(), [.. node.Seq, g.Key]), cost + logZ - logits[g.Key]);
        }
        throw new InvalidOperationException("No legal move decoded");
    }

    public void Dispose() => _model.Dispose();
}
