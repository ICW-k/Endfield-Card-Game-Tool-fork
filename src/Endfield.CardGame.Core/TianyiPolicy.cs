// SPDX-License-Identifier: AGPL-3.0-only
using System.Diagnostics;
using System.Globalization;
using Microsoft.ML.OnnxRuntime;
using Endfield.CardGame.Cloud;
using static Endfield.CardGame.UiText;

namespace Endfield.CardGame.Core;

public enum TianyiMode
{
    Fast = 0,       // HyperDou-Net only (original behaviour, lowest latency)
    Balanced = 1,   // HyperDou prior + light determinized search
    Strong = 2,     // HyperDou prior + deeper search with ADP rollouts
    Score = 3,      // Bomb-aware score search (ADP objective)
    MaxWp = 4,      // HyperDou-Max v1.0 search, win-rate objective (Python sidecar)
    MaxAdp = 5      // HyperDou-Max v1.0 search, score/bomb objective (Python sidecar)
}

public sealed record SearchReport(string Mode, Move Chosen, Move Prior, bool Overridden,
    string[] Candidates, double[] Scores, int Worlds, double Milliseconds, bool Fallback, string? Note = null);

// Tianyi: HyperDou-Net policy prior plus determinized perfect-information
// rollouts (PIMC). Hidden hands are sampled consistently with public counts and
// bonus cards; every candidate is evaluated on the same sampled worlds, and the
// neural prior is only overridden by a clear rollout margin.
public sealed class TianyiPolicy : ILocalPolicy, ITraceablePolicy, IVerifiedPolicy
{
    private readonly string _folder;
    private readonly TianyiMode _mode;
    private readonly HyperDouPolicy _hyper;
    private readonly HeuristicPolicy _heuristic = new();
    private readonly OpponentModel _opponent;
    private readonly DouZeroPolicy[] _workers = [];
    private readonly DouZeroPolicy? _adp;
    private readonly DouZeroPolicy? _wp;
    private readonly int _threads;
    private readonly object _sync = new();
    private SearchReport? _last;
    private DecisionTrace? _lastTrace;

    // Tuning knobs (defaults are tuned with tools/ReplayCheck arena; env allows ablations).
    private readonly int _worlds;
    private readonly int _candidateLimit;
    private readonly double _priorBonus;
    private readonly double _margin;
    private readonly double _capMs;
    private readonly bool _endgameAll;
    private readonly bool _bombAware;
    private readonly int _maxTotal;
    // Known-partner experiment (PLAN_ASSIST_KNOWN_PHASE2.md §2.3): when enabled the
    // only sampled world is the exact real world built from the known partner hand.
    private readonly bool _knownPartnerMode;
    private readonly int? _knownWorldsForTest;
    private string _rolloutVariant = "wp";

    public string Name => _mode switch
    {
        TianyiMode.Fast => "HyperDou-Net",
        TianyiMode.Balanced => "Tianyi-Balanced",
        TianyiMode.Strong => "Tianyi-Strong",
        _ => "Tianyi-Score"
    };

    public string Identity { get; }
    public string? ReadyInfoJson => null;
    public SearchReport? LastReport { get { lock (_sync) return _last; } }
    public DecisionTrace? LastTrace { get { lock (_sync) return _lastTrace?.Clone(); } }
    public int Searches { get; private set; }
    public int Overrides { get; private set; }
    public int Fallbacks { get; private set; }
    public long SimulatedWorlds { get; private set; }
    public Cards? KnownPartnerHand { get; set; }
    public bool KnownPartnerMode => _knownPartnerMode;

    // Resolved configuration for experiment meta / verifier whitelists.
    public int Worlds => _worlds;
    public int CandidateLimit => _candidateLimit;
    public double PriorBonus => _priorBonus;
    public double Margin => _margin;
    public double CapMs => _capMs;
    public bool EndgameAll => _endgameAll;
    public int MaxTotal => _maxTotal;
    public bool OpponentEnabled => _opponent.Enabled;
    public string RolloutVariant => _rolloutVariant;
    public bool RolloutAvailable => _workers.Length > 0;
    public int Threads => _threads;
    public int KnownWorlds => _knownPartnerMode ? Math.Max(1, _knownWorldsForTest ?? 1) : 0;

    private static string Env(string name, string fallback) =>
        Environment.GetEnvironmentVariable(name) is { Length: > 0 } v ? v : fallback;

    private static int EnvInt(string name, int fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Integer, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    private static double EnvDouble(string name, double fallback) =>
        double.TryParse(Environment.GetEnvironmentVariable(name), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : fallback;

    public TianyiPolicy(string folder, TianyiMode mode, bool knownPartnerMode = false, int? knownWorldsForTest = null)
    {
        _folder = folder;
        _mode = mode;
        _knownPartnerMode = knownPartnerMode;
        _knownWorldsForTest = knownWorldsForTest;
        Identity = Name + (knownPartnerMode ? "|known=partner" : "");
        var hyperFile = Path.Combine(folder, "hyperdou.onnx");
        if (!File.Exists(hyperFile)) throw new FileNotFoundException(Tr("未找到本地模型 hyperdou.onnx。", "Local model hyperdou.onnx missing."));
        _hyper = new HyperDouPolicy(hyperFile);
        // Defaults are deliberately conservative: the HyperDou-Net prior is the
        // strongest single model available locally, so rollouts may only override
        // it by a clear paired margin in the endgame where sampled worlds are
        // most accurate. Ablations that let the search override freely (margin
        // 0..0.08, all-game search) lost 5-20 points against the same baseline.
        _worlds = Math.Max(4, EnvInt("TIANYI_WORLDS", mode == TianyiMode.Balanced ? 24 : 32));
        _candidateLimit = Math.Max(1, EnvInt("TIANYI_CAND", mode == TianyiMode.Score ? 4 : 3));
        _priorBonus = EnvDouble("TIANYI_PRIOR", mode == TianyiMode.Score ? 0.04 : 0.05);
        _margin = EnvDouble("TIANYI_MARGIN", mode switch { TianyiMode.Balanced => 0.15, TianyiMode.Strong => 0.2, _ => 0.2 });
        _capMs = EnvDouble("TIANYI_CAP", mode switch { TianyiMode.Balanced => 900, TianyiMode.Strong => 1400, _ => 1600 });
        _endgameAll = EnvInt("TIANYI_ENDGAME_ALL", 0) != 0;
        _maxTotal = EnvInt("TIANYI_MAX_TOTAL", mode == TianyiMode.Balanced ? 16 : 20);
        bool opponentModel = EnvInt("TIANYI_OPP", 1) != 0;
        _opponent = new OpponentModel { Enabled = opponentModel };
        if (mode == TianyiMode.Fast) return;

        // Probe optional rollout/candidate networks. Missing files degrade gracefully.
        var adp = new DouZeroPolicy(folder, "douzero_ADP", null, 1);
        if (adp.Available) _adp = adp; else adp.Dispose();
        var wp = new DouZeroPolicy(folder, "douzero_WP", null, 1);
        if (wp.Available) _wp = wp; else wp.Dispose();
        if (_adp == null && _wp == null) { _threads = 0; return; }
        _adp?.Preload();
        _wp?.Preload();
        string defaultRollout = mode == TianyiMode.Balanced ? "wp" : "adp";
        string want = Env("TIANYI_ROLLOUT", defaultRollout);
        bool adpRollout = want == "adp" && (_adp != null || _wp == null);
        _bombAware = mode == TianyiMode.Score;
        string variant = adpRollout ? "douzero_ADP" : "douzero_WP";
        _rolloutVariant = adpRollout ? "adp" : "wp";
        _threads = Math.Clamp(EnvInt("TIANYI_THREADS", Math.Clamp(Environment.ProcessorCount, 1, 6)), 1, 16);
        _workers = new DouZeroPolicy[_threads];
        for (int i = 0; i < _threads; i++)
        {
            _workers[i] = new DouZeroPolicy(folder, variant, null, 1);
            _workers[i].Preload();
        }
    }

    public BidDecision Bid(Auction auction) => _hyper.Bid(auction);

    public Move Choose(Position p, Move[] moves, CancellationToken cancel, TimeSpan? budget = null)
    {
        lock (_sync) return ChooseCore(p, moves, cancel, budget);
    }

    private Move ChooseCore(Position p, Move[] moves, CancellationToken cancel, TimeSpan? budget)
    {
        var started = Stopwatch.GetTimestamp();
        var trace = new DecisionTrace { RequestedPolicy = "tianyi", ActualPolicy = "tianyi" };
        if (_knownPartnerMode)
        {
            trace.KnownMode = true;
            trace.KnownInput = KnownPartnerHand is not null;
            // Known mode rejects missing/illegal input instead of silently sampling
            // an ordinary world (PLAN_ASSIST_KNOWN_PHASE2.md §2.3).
            if (KnownPartnerHand is not { } known)
            {
                trace.KnownSkip = "invalid-known";
                trace.Source = "invalid-known";
                _lastTrace = trace;
                throw new InvalidOperationException("known partner hand missing");
            }
            if (!KnownHands.TryBuild(p, known, out _, out var knownError))
            {
                trace.KnownSkip = "invalid-known";
                trace.Source = "invalid-known";
                _lastTrace = trace;
                throw new InvalidOperationException("known partner hand invalid: " + knownError);
            }
        }
        Move Done(Move chosen, SearchReport report)
        {
            _last = report;
            trace.Source = report.Note;
            trace.ElapsedMs = report.Milliseconds;
            trace.SearchAttempted = report.Note == "pimc" || report.Fallback;
            trace.SearchWorlds = report.Worlds;
            trace.SearchCandidates = report.Note == "unique" ? null : report.Candidates.Length;
            trace.SearchFallback = report.Fallback;
            trace.Overridden = report.Overridden;
            if (report.Note != "unique") trace.PriorMove = report.Prior.Cards.Ranks(descending: true).ToArray();
            if (_knownPartnerMode)
            {
                trace.KnownUsed = report.Note == "pimc";
                trace.KnownSkip = trace.KnownUsed ? null : report.Fallback ? "fallback"
                    : report.Note switch { "unique" => "unique", "finish" => "finish", _ => "prior-only" };
            }
            _lastTrace = trace;
            return chosen;
        }
        if (moves.Length == 1)
        {
            if (_knownPartnerMode) _lastTrace = new DecisionTrace
            {
                RequestedPolicy = "tianyi", ActualPolicy = "tianyi", KnownMode = true,
                KnownInput = true, KnownSkip = "unique", Source = "unique"
            };
            return moves[0];
        }
        // Finishing the hand is always optimal.
        foreach (var m in moves)
            if (!m.Cards.Empty && m.Cards == p.Hand)
            {
                return Done(m, new SearchReport(Name, m, m, false, [m.Cards.Display("")], [1], 0, 0, false, "finish"));
            }
        Move prior = _hyper.Choose(p, moves, cancel);
        if (_mode == TianyiMode.Fast || _workers.Length == 0 || !p.Full || p.Counts.Total() > _maxTotal ||
            budget.HasValue && budget.Value < TimeSpan.FromMilliseconds(260))
        {
            return Done(prior, new SearchReport(Name, prior, prior, false, [prior.Cards.Display("")], [0], 0,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, false, "prior"));
        }

        var candidates = BuildCandidates(p, moves, prior, _candidateLimit, cancel);
        if (candidates.Count <= 1)
        {
            return Done(prior, new SearchReport(Name, prior, prior, false, candidates.Select(c => c.Cards.Display("")).ToArray(), [0], 0,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, false, "single-candidate"));
        }

        // Leave headroom for input execution and post-processing.
        double availableMs = _capMs;
        if (budget.HasValue) availableMs = Math.Min(_capMs, budget.Value.TotalMilliseconds - 180);
        if (availableMs < 220)
        {
            return Done(prior, new SearchReport(Name, prior, prior, false, candidates.Select(c => c.Cards.Display("")).ToArray(), [0], 0,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, false, "budget"));
        }

        int worlds;
        if (_knownPartnerMode)
        {
            // Exact known world: a single world suffices; the 4-world floor only
            // exists to keep the plain PIMC estimate stable.
            worlds = Math.Max(1, _knownWorldsForTest ?? 1);
        }
        else
        {
            // Parallel cost model: each world evaluates every candidate sequentially,
            // worlds run across worker threads. Calibrated from measured rollouts.
            double expectedPlies = Math.Max(6, 0.5 * (p.Counts.Total() - 3));
            double perRolloutMs = Math.Max(4, expectedPlies * 1.35);
            double perWorldMs = candidates.Count * perRolloutMs;
            int fitted = (int)Math.Floor((availableMs - 70) * _threads / Math.Max(1, perWorldMs));
            worlds = Math.Min(_worlds, fitted);
            if (worlds < 4)
            {
                return Done(prior, new SearchReport(Name, prior, prior, false, candidates.Select(c => c.Cards.Display("")).ToArray(), [0], 0,
                    Stopwatch.GetElapsedTime(started).TotalMilliseconds, false, "too-expensive"));
            }
        }

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancel);
        timeout.CancelAfter(TimeSpan.FromMilliseconds(availableMs));
        var token = timeout.Token;
        try
        {
            var roots = new SimTable[worlds];
            if (_knownPartnerMode)
            {
                KnownHands.TryBuild(p, KnownPartnerHand!.Value, out var knownHands, out _);
                for (int i = 0; i < worlds; i++) roots[i] = SimTable.From(p, knownHands);
            }
            else
            {
                var rng = new Random(Seed(p, worlds));
                for (int i = 0; i < worlds; i++)
                {
                    var hands = Determinizer.Sample(p, rng, _opponent.Enabled ? _opponent : null, attempts: 3);
                    roots[i] = SimTable.From(p, hands);
                }
            }

            var totals = new double[candidates.Count][];
            for (int c = 0; c < candidates.Count; c++) totals[c] = new double[worlds];
            bool myLandlord = p.Landlord == Seat.Self;

            var options = new ParallelOptions { CancellationToken = token, MaxDegreeOfParallelism = _threads };
            Parallel.For(0, worlds, options, i =>
            {
                for (int c = 0; c < candidates.Count; c++)
                {
                    token.ThrowIfCancellationRequested();
                    var table = roots[i].Clone();
                    table.Apply(candidates[c]);
                    double util;
                    if (table.Winner is { } w)
                        util = myLandlord == (w == table.Landlord) ? 1 : -1;
                    else
                    {
                        var result = Rollout.PlayOut(table, _workers[i % _threads], token);
                        bool won = myLandlord == (result.Winner == table.Landlord);
                        double mult = _bombAware ? 1 + 0.35 * Math.Min(result.Bombs, 4) : 1;
                        util = (won ? 1 : -1) * mult;
                    }
                    totals[c][i] = util;
                }
            });

            var means = new double[candidates.Count];
            for (int c = 0; c < candidates.Count; c++)
            {
                double sum = 0;
                for (int i = 0; i < worlds; i++) sum += totals[c][i];
                means[c] = sum / worlds + (c == 0 ? _priorBonus : 0);
            }
            int best = 0;
            for (int c = 1; c < candidates.Count; c++) if (means[c] > means[best]) best = c;
            Move chosen = candidates[best];
            // The prior choice is candidates[0]. Require challengers to clear a
            // small paired margin; near-ties stay with the stronger neural policy.
            if (best != 0 && means[best] - means[0] < _margin) chosen = candidates[0];
            if (chosen.Cards != prior.Cards) Overrides++;
            Searches++;
            SimulatedWorlds += (long)worlds * candidates.Count;
            var elapsed = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
            var report = new SearchReport(Name, chosen, prior, chosen.Cards != prior.Cards,
                candidates.Select(c => c.Cards.Display("")).ToArray(), means.Select(m => Math.Round(m, 4)).ToArray(),
                worlds, elapsed, false, "pimc");
            if (Environment.GetEnvironmentVariable("TIANYI_DEBUG") == "1")
                Console.Error.WriteLine($"[tianyi] hand={p.Hand} prior={prior.Cards.Display("")} chosen={chosen.Cards.Display("")} worlds={worlds} q=[{string.Join(",", report.Candidates.Zip(report.Scores, (a, b) => $"{a}:{b:F3}"))}] {elapsed:F0}ms");
            return Done(chosen, report);
        }
        catch (OperationCanceledException) when (!cancel.IsCancellationRequested)
        {
            Fallbacks++;
            return Done(prior, new SearchReport(Name, prior, prior, false, candidates.Select(c => c.Cards.Display("")).ToArray(), [0], 0,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, true, "timeout-fallback"));
        }
        catch (Exception ex) when (ex is AggregateException or InvalidOperationException or IOException or OnnxRuntimeException)
        {
            if (cancel.IsCancellationRequested) throw;
            Fallbacks++;
            return Done(prior, new SearchReport(Name, prior, prior, false, candidates.Select(c => c.Cards.Display("")).ToArray(), [0], 0,
                Stopwatch.GetElapsedTime(started).TotalMilliseconds, true, "error-fallback: " + ex.Message));
        }
    }

    private List<Move> BuildCandidates(Position p, Move[] moves, Move prior, int limit, CancellationToken cancel)
    {
        var result = new List<Move> { prior };
        void Add(Move? m)
        {
            if (m is { } v && result.Count < limit && !result.Any(x => x.Cards == v.Cards)) result.Add(v);
        }
        // DouZero-ADP and heuristic candidates add genuinely different options
        // (especially pass vs. cheap beat), then WP fills the last slot.
        try { Add(BestByDouZero(p, moves, _adp)); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OnnxRuntimeException) { }
        Add(_heuristic.Choose(p, moves, cancel));
        try { Add(BestByDouZero(p, moves, _wp)); }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or OnnxRuntimeException) { }
        // In small endgames include every legal move so the search can find
        // tactical passes/underplays the prior and candidate generators missed.
        if (_endgameAll && moves.Length <= 6)
            foreach (var m in moves.OrderBy(m => m.Cards.Empty ? 1 : 0).ThenBy(m => m.High))
                if (!result.Any(x => x.Cards == m.Cards)) result.Add(m);
        return result;
    }

    private static Move? BestByDouZero(Position p, Move[] moves, DouZeroPolicy? policy)
    {
        if (policy == null) return null;
        var scores = policy.Scores(p, moves, CancellationToken.None);
        int best = 0;
        for (int i = 1; i < scores.Length; i++) if (scores[i] > scores[best]) best = i;
        return moves[best];
    }

    private static int Seed(Position p, int worlds)
    {
        // Stable FNV-1a over the public state so the same position gives the same search.
        uint h = 2166136261;
        void Mix(int v) { h ^= (uint)v; h *= 16777619; }
        foreach (var r in p.Hand.Ranks()) Mix(r + 1);
        foreach (var r in p.Start.Bottom.Ranks()) Mix(r + 17);
        Mix((int)p.Landlord); Mix((int)p.Active); Mix(p.History.Length); Mix(worlds);
        foreach (var t in p.History) { Mix((int)t.Seat); foreach (var r in t.Cards.Ranks()) Mix(r + 3); Mix(0); }
        return (int)(h & 0x7fffffff);
    }

    public void Dispose()
    {
        _hyper.Dispose();
        _adp?.Dispose();
        _wp?.Dispose();
        foreach (var w in _workers) w.Dispose();
    }
}
