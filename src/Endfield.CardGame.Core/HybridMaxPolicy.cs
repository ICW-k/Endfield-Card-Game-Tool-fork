// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;

namespace Endfield.CardGame.Core;

// Pure gate (no I/O, no sidecar) so the 24/25, 699/700/null boundaries can be
// unit-tested without loading the model. Returns "landlord-endgame" only when
// Max should be consulted; any other string is the recorded gate reason.
public static class HybridGate
{
    public const int DefaultMaxCards = 24;
    public const int DefaultMinBudgetMs = 700;

    public static string Evaluate(Position p, int moveCount, TimeSpan? budget,
        int maxCards = DefaultMaxCards, int minBudgetMs = DefaultMinBudgetMs)
    {
        if (moveCount == 1) return "unique";
        if (!p.Full || p.Active != Seat.Self || p.Start.Bottom.Count != 3) return "incomplete-state";
        if (p.Landlord != Seat.Self) return "not-landlord";
        if (p.Counts.Total() > maxCards) return "cards>" + maxCards;
        if (budget.HasValue && budget.Value.TotalMilliseconds < minBudgetMs) return "budget-low";
        return "landlord-endgame";
    }
}

// Top-3 experiment policy: HyperDou-Net by default, delegating to HyperDou-Max only
// when the hero is the landlord in an endgame (all three hands <= maxCards cards) and
// the remaining budget allows a meaningful search (>= minBudgetMs; the caller passes
// the budget left after its own execution margin). Everything else goes straight to
// the resident Net anchor, so the product latency stays at Net's.
//
// The gate is evaluated before any sidecar call; every shortfall is counted and
// recorded in DecisionTrace.Gate so latency / delegation questions can be answered
// from JSONL without inferring from engine names.
public sealed class HybridMaxPolicy : ILocalPolicy, ITraceablePolicy, IVerifiedPolicy
{
    private readonly HyperDouPolicy _net;
    private readonly MaxPolicy _max;
    private readonly int _maxCards;
    private readonly int _minBudgetMs;
    private readonly object _sync = new();
    private DecisionTrace? _lastTrace;
    private bool _disposed;
    private int _decisions, _delegated, _gateNotLandlord, _gateOverCards, _gateLowBudget, _gateIncomplete, _gateUnique;
    private int _maxSuccess, _maxFallback;

    public string Name { get; }
    public string Identity => $"Hybrid-Max|inner={_max.Identity}|maxCards={_maxCards}|minBudgetMs={_minBudgetMs}";
    public string? ReadyInfoJson => _max.ReadyInfoJson;
    public DecisionTrace? LastTrace { get { lock (_sync) return _lastTrace?.Clone(); } }
    public MaxPolicy InnerMax => _max;

    public int Decisions { get { lock (_sync) return _decisions; } }
    public int Delegated { get { lock (_sync) return _delegated; } }
    public int GateNotLandlord { get { lock (_sync) return _gateNotLandlord; } }
    public int GateOverCards { get { lock (_sync) return _gateOverCards; } }
    public int GateLowBudget { get { lock (_sync) return _gateLowBudget; } }
    public int GateIncomplete { get { lock (_sync) return _gateIncomplete; } }
    public int GateUnique { get { lock (_sync) return _gateUnique; } }
    public int MaxSuccess { get { lock (_sync) return _maxSuccess; } }
    public int MaxFallback { get { lock (_sync) return _maxFallback; } }

    public HybridMaxPolicy(string folder, bool adp, int maxCards = 24, string? maxExtraArgs = null, int minBudgetMs = 700)
    {
        _maxCards = maxCards;
        _minBudgetMs = minBudgetMs;
        var hyper = Path.Combine(Path.GetFullPath(folder), "hyperdou.onnx");
        if (!File.Exists(hyper)) throw new FileNotFoundException("Local model hyperdou.onnx missing.", hyper);
        _max = new MaxPolicy(folder, adp, maxExtraArgs);
        _net = new HyperDouPolicy(hyper);
        Name = $"Hybrid-Max ({(adp ? "ADP" : "WP")}, L<={maxCards})" +
               (string.IsNullOrWhiteSpace(maxExtraArgs) ? "" : " [" + maxExtraArgs!.Trim() + "]");
    }

    public BidDecision Bid(Auction auction) => _net.Bid(auction);

    public Move Choose(Position p, Move[] moves, CancellationToken cancel, TimeSpan? budget = null)
    {
        lock (_sync)
        {
            if (_disposed) throw new ObjectDisposedException(nameof(HybridMaxPolicy));
            _decisions++;
            string gate = HybridGate.Evaluate(p, moves.Length, budget, _maxCards, _minBudgetMs);
            bool delegateToMax = gate == "landlord-endgame";
            switch (gate)
            {
                case "unique": _gateUnique++; break;
                case "incomplete-state": _gateIncomplete++; break;
                case "not-landlord": _gateNotLandlord++; break;
                case "budget-low": _gateLowBudget++; break;
                case "landlord-endgame": _delegated++; break;
                default: _gateOverCards++; break;
            }

            if (delegateToMax)
            {
                var chosen = _max.Choose(p, moves, cancel, budget);
                var inner = _max.LastTrace ?? new DecisionTrace { RequestedPolicy = "max", ActualPolicy = "max" };
                inner.Gate = gate;
                if (inner.ActualPolicy == "net") _maxFallback++;
                else _maxSuccess++;
                _lastTrace = inner;
                return chosen;
            }

            var move = _net.Choose(p, moves, cancel);
            _lastTrace = new DecisionTrace
            {
                Gate = gate,
                RequestedPolicy = "hybrid",
                ActualPolicy = "net",
                RequestSent = false,
                Source = "net",
                ProcessGeneration = 0,
                BudgetMs = budget.HasValue ? (int)Math.Round(budget.Value.TotalMilliseconds) : null,
            };
            return move;
        }
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _max.Dispose();
            _net.Dispose();
        }
    }
}
