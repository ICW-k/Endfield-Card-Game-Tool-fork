// SPDX-License-Identifier: AGPL-3.0-only
using System.Diagnostics;
using Endfield.CardGame.Cloud;

namespace Endfield.CardGame.Core;

// Partner-Aware Rollout Guard v1 (PLAN_WEAK_PARTNER.md v2).
// Wraps the unchanged HyperDou-Net policy. Only when Net (as a farmer) chooses
// to pass and a legal non-pass move exists, it compares pass vs Net's best
// non-pass choice with N deterministic sampled-world rollouts (all seats played
// by HeuristicPolicy) and overrides only when the alternative wins strictly more
// worlds. Budget is cooperative: checks happen between non-interruptible calls
// (a whole inner.Choose, one Determinizer.Sample, one rollout step).
public sealed class PartnerAwareHyperPolicy : ILocalPolicy, ITraceablePolicy, IVerifiedPolicy
{
    public const int DefaultN = 16;
    public const int DefaultBudgetMs = 300;

    private readonly HyperDouPolicy _inner;
    private readonly bool _ownsInner;
    private readonly HeuristicPolicy _heuristic = new();
    private readonly int _n;
    private readonly int _budgetMs;

    public string Identity { get; }
    public string Name => Identity;
    public string? ReadyInfoJson => null;
    public DecisionTrace? LastTrace { get; private set; }

    public static int ResolveN(int? n = null)
    {
        if (n.HasValue)
        {
            if (n.Value is not (8 or 16)) throw new ArgumentException("Partner-aware N must be 8 or 16");
            return n.Value;
        }
        var text = Environment.GetEnvironmentVariable("HYPERDOU_PA_N");
        if (string.IsNullOrWhiteSpace(text)) return DefaultN;
        if (!int.TryParse(text.Trim(), out int value) || value is not (8 or 16))
            throw new ArgumentException("HYPERDOU_PA_N must be 8 or 16, got: " + text);
        return value;
    }

    public static int ResolveBudgetMs(int? budgetMs = null)
    {
        if (budgetMs.HasValue)
        {
            if (budgetMs.Value <= 0) throw new ArgumentException("Partner-aware budget must be positive");
            return budgetMs.Value;
        }
        var text = Environment.GetEnvironmentVariable("HYPERDOU_PA_BUDGET_MS");
        if (string.IsNullOrWhiteSpace(text)) return DefaultBudgetMs;
        if (!int.TryParse(text.Trim(), out int value) || value <= 0)
            throw new ArgumentException("HYPERDOU_PA_BUDGET_MS must be a positive integer, got: " + text);
        return value;
    }

    public static string IdentityFor(int n) => $"HyperDou-Net|partner-aware=rollout1|proxy=heuristic|n={n}";
    public static string ExpectedIdentityFromEnv() => IdentityFor(ResolveN());

    public PartnerAwareHyperPolicy(HyperDouPolicy inner, bool ownsInner = true, int? n = null, int? budgetMs = null)
    {
        _inner = inner ?? throw new ArgumentNullException(nameof(inner));
        _ownsInner = ownsInner;
        _n = ResolveN(n);
        _budgetMs = ResolveBudgetMs(budgetMs);
        Identity = IdentityFor(_n);
    }

    public BidDecision Bid(Auction auction) => _inner.Bid(auction);

    private static int[] Encode(Move m) =>
        m.Cards.Empty ? [] : m.Cards.Ranks(descending: true).ToArray();

    private static TimeSpan Remaining(Stopwatch sw, TimeSpan budget)
    {
        var left = budget - sw.Elapsed;
        return left > TimeSpan.Zero ? left : TimeSpan.Zero;
    }

    public Move Choose(Position p, Move[] moves, CancellationToken cancel, TimeSpan? budget = null)
    {
        cancel.ThrowIfCancellationRequested();
        int effectiveBudgetMs = _budgetMs;
        if (budget.HasValue)
        {
            int ms = (int)Math.Floor(budget.Value.TotalMilliseconds);
            if (ms < effectiveBudgetMs) effectiveBudgetMs = Math.Max(0, ms);
        }
        var budgetSpan = TimeSpan.FromMilliseconds(effectiveBudgetMs);
        var sw = Stopwatch.StartNew();
        var trace = new DecisionTrace
        {
            RequestedPolicy = "hyper_pa",
            ActualPolicy = Identity,
            Source = "partner-aware",
            PaBudgetMs = effectiveBudgetMs,
            PaTriggered = false,
            PaApplied = false,
            PaWorlds = 0,
            PaPassWins = 0,
            PaAltWins = 0,
        };
        try
        {
            Move Done(Move move, bool applied, string reason)
            {
                trace.PaApplied = applied;
                trace.PaReason = reason;
                return move;
            }

            Move m0 = _inner.Choose(p, moves, cancel, Remaining(sw, budgetSpan));
            cancel.ThrowIfCancellationRequested();
            if (!moves.Contains(m0))
                throw new InvalidOperationException("HyperDou-Net returned a move outside the legal set");
            trace.PaBaseMove = Encode(m0);

            if (p.Landlord == Seat.Self) return Done(m0, false, "not-farmer");
            if (!p.Full) return Done(m0, false, "partial-history");
            if (!m0.Cards.Empty) return Done(m0, false, "net-not-pass");

            var alts = moves.Where(m => !m.Cards.Empty).ToArray();
            if (alts.Length == 0) return Done(m0, false, "no-alternative");

            trace.PaTriggered = true;
            trace.PaWorlds = 0;
            trace.PaPassWins = 0;
            trace.PaAltWins = 0;

            // Budget check before starting alternative selection / rollouts.
            if (sw.Elapsed >= budgetSpan) return Done(m0, false, "budget");

            Move mAlt;
            if (alts.Length == 1)
            {
                mAlt = alts[0];
            }
            else
            {
                mAlt = _inner.Choose(p, alts, cancel, Remaining(sw, budgetSpan));
                cancel.ThrowIfCancellationRequested();
            }
            trace.PaAltMove = Encode(mAlt);
            if (!alts.Contains(mAlt)) return Done(m0, false, "alt-invalid");
            if (sw.Elapsed >= budgetSpan) return Done(m0, false, "timeout");

            var rng = new Random(StableStateSeed(p));
            int passWins = 0, altWins = 0, worlds = 0;
            for (int w = 0; w < _n; w++)
            {
                cancel.ThrowIfCancellationRequested();
                if (sw.Elapsed >= budgetSpan)
                {
                    SetCounts(trace, worlds, passWins, altWins);
                    return Done(m0, false, "timeout");
                }

                Cards[] hands;
                try
                {
                    hands = Determinizer.Sample(p, rng);
                }
                catch (Exception ex) when (ex is InvalidOperationException or ArgumentException)
                {
                    trace.Note = "sample-error: " + ex.Message;
                    SetCounts(trace, worlds, passWins, altWins);
                    return Done(m0, false, "sample-error");
                }

                cancel.ThrowIfCancellationRequested();
                if (sw.Elapsed >= budgetSpan)
                {
                    SetCounts(trace, worlds, passWins, altWins);
                    return Done(m0, false, "timeout");
                }

                var tPass = SimTable.From(p, hands);
                tPass.Apply(m0);
                var rPass = RolloutWithDeadline(tPass, cancel, sw, budgetSpan);
                if (rPass.TimedOut)
                {
                    SetCounts(trace, worlds, passWins, altWins);
                    return Done(m0, false, "timeout");
                }

                cancel.ThrowIfCancellationRequested();
                if (sw.Elapsed >= budgetSpan)
                {
                    SetCounts(trace, worlds, passWins, altWins);
                    return Done(m0, false, "timeout");
                }

                var tAlt = SimTable.From(p, hands);
                tAlt.Apply(mAlt);
                var rAlt = RolloutWithDeadline(tAlt, cancel, sw, budgetSpan);
                if (rAlt.TimedOut)
                {
                    SetCounts(trace, worlds, passWins, altWins);
                    return Done(m0, false, "timeout");
                }

                if (rPass.Winner is { } wp && wp != p.Landlord) passWins++;
                if (rAlt.Winner is { } wa && wa != p.Landlord) altWins++;
                worlds = w + 1;
            }

            SetCounts(trace, worlds, passWins, altWins);
            cancel.ThrowIfCancellationRequested();
            if (sw.Elapsed >= budgetSpan) return Done(m0, false, "timeout");
            bool apply = altWins > passWins;
            return Done(apply ? mAlt : m0, apply, "ok");
        }
        finally
        {
            trace.PaMs = Math.Round(sw.Elapsed.TotalMilliseconds, 3);
            LastTrace = trace;
        }
    }

    private static void SetCounts(DecisionTrace trace, int worlds, int passWins, int altWins)
    {
        trace.PaWorlds = worlds;
        trace.PaPassWins = passWins;
        trace.PaAltWins = altWins;
    }

    // Same semantics as Rollout.PlayOut (each seat sees the table rotated so it
    // is Self), plus a cooperative deadline check between rollout steps.
    private (Seat? Winner, bool TimedOut) RolloutWithDeadline(SimTable table, CancellationToken cancel, Stopwatch sw, TimeSpan budget)
    {
        while (table.Winner == null)
        {
            cancel.ThrowIfCancellationRequested();
            if (sw.Elapsed >= budget) return (null, true);
            var moves = table.LegalMoves();
            if (moves.Length == 0) throw new InvalidOperationException("No legal move in rollout");
            Move move;
            if (moves.Length == 1)
            {
                move = moves[0];
            }
            else
            {
                cancel.ThrowIfCancellationRequested();
                if (sw.Elapsed >= budget) return (null, true);
                var view = table.ToPositionForRollout(table.Active);
                move = _heuristic.Choose(view, moves, cancel);
            }
            table.Apply(move);
        }
        return (table.Winner, false);
    }

    // Deterministic seed from public state + own hand only; fixed byte layout.
    private static int StableStateSeed(Position p)
    {
        ulong h = 14695981039346656037UL;
        void Put(byte b) { h ^= b; h *= 1099511628211UL; }
        void PutCards(Cards c) { for (int r = 0; r < 15; r++) Put((byte)c[r]); }

        Put(1);
        Put((byte)p.Landlord);
        Put((byte)p.Active);
        Put((byte)p.Passes);
        Put((byte)p.Counts.Self);
        Put((byte)p.Counts.Left);
        Put((byte)p.Counts.Right);
        PutCards(p.Hand);
        PutCards(p.Start.Bottom);
        if (p.Target.Length > 0)
        {
            Put(1);
            PutCards(p.Target[0].Cards);
        }
        else Put(0);
        int n = p.History.Length;
        Put((byte)(n & 0xFF));
        Put((byte)((n >> 8) & 0xFF));
        Put((byte)((n >> 16) & 0xFF));
        Put((byte)((n >> 24) & 0xFF));
        foreach (var turn in p.History)
        {
            Put((byte)turn.Seat);
            PutCards(turn.Cards);
        }
        return (int)(h & 0x7FFFFFFF);
    }

    public void Dispose()
    {
        if (_ownsInner) _inner.Dispose();
    }
}
