// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;
using System.Diagnostics;
using static Endfield.CardGame.UiText;

namespace Endfield.CardGame.Core;

public sealed record CloudOptions(string Endpoint, string Model, CloudProtocol Protocol, int TimeoutMs = 3500);
// Raw logits are diagnostic model outputs, not calibrated probabilities.
public sealed record BidDecision(Auction Auction, bool Take, string Engine, int[]? ModelPrior = null,
    int[]? LegalBids = null, float[]? Logits = null, int? ModelBid = null);

public sealed record DecisionOptions(bool Cloud, CloudOptions Remote, double ReserveSeconds = 2)
{
    public int MinDelayMs { get; init; } = 500;
    public int MaxDelayMs { get; init; } = 1500;
    // 0 = HyperDou fast, 1 = Tianyi balanced, 2 = Tianyi strong, 3 = Tianyi score (ADP), 4/5 = Max WP/ADP.
    public int LocalMode { get; init; }

    public int SampleDelay()
    {
        int min = Math.Max(0,MinDelayMs), max = Math.Max(min,MaxDelayMs);
        return (int)Random.Shared.NextInt64(min,(long)max+1);
    }
}

// Local policy ownership:
//  * The ONNX Net anchor is always loadable synchronously and is never replaced.
//  * Tianyi modes load synchronously (small weights, in-process).
//  * Max modes (4/5) start a background load; until it is ready every turn and
//    every bid is answered by the Net anchor with modest latency. No caller ever
//    waits on Max loading/preheating, and a failed load is retried with backoff
//    instead of being cached as the requested mode. The resulting engine name is
//    always the engine that actually answered.
public sealed class Decisions(string modelFolder, HttpClient http, Func<CloudOptions, string?> credential) : IDisposable
{
    private const int MaxLoadRetryMs = 30_000;

    private ILocalPolicy? _local;
    private HyperDouPolicy? _net;
    private int _localMode = -1;
    private bool _maxLoading;
    private int _maxMode;
    private int _maxGeneration;
    private long _maxRetryAt;
    private Task? _maxLoad;
    private readonly object _sync = new();
    private bool _disposed;

    public async Task<Selection> PickAsync(Position p, DecisionOptions options, TimeSpan? remaining, CancellationToken cancel,
        PickHint hint = PickHint.None)
    {
        var start = Stopwatch.GetTimestamp();
        var moves = p.Legal();
        if (moves.Length == 0) throw new InvalidOperationException(Tr("当前无法出牌。", "Cannot play right now."));
        if (moves.Length == 1) return new(p.Version, moves[0], Tr("唯一可选", "Only legal move"), TimeSpan.Zero);

        Move move;
        string engine;
        string? detail = null;
        bool activeHint = false, passPreferred = false;
        double passProbability = 0, moveProbability = 0;
        HintOption[] ranked = [];
        if (options.Cloud)
        {
            var remote = options.Remote;
            var request = new DecisionRequest(Guid.NewGuid(), p.PublicView(), moves.Select(m => m.Cards.Tokens()).ToArray());
            var budget = TimeSpan.FromMilliseconds(remote.TimeoutMs);
            if (remaining.HasValue)
            {
                var available = remaining.Value - TimeSpan.FromMilliseconds(
                    TurnExecution.BudgetMs(moves.Max(m => m.Cards.Count), options.ReserveSeconds));
                if (available < budget) budget = available;
            }
            var answer = await Client(remote).DecideAsync(request, credential(remote), budget, cancel).ConfigureAwait(false);
            if (answer.RequestId != request.Id) throw new InvalidDataException(Tr("决策已过期。", "Decision expired."));
            move = moves[answer.ActionId - 1];
            engine = remote.Model;
        }
        else
        {
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                cancel.ThrowIfCancellationRequested();
                var mode = Normalize(options.LocalMode);
                TimeSpan? budget = null;
                if (remaining.HasValue)
                {
                    budget = remaining.Value - TimeSpan.FromMilliseconds(TurnExecution.BudgetMs(moves.Max(m => m.Cards.Count), options.ReserveSeconds));
                    if (budget < TimeSpan.Zero) budget = TimeSpan.Zero;
                }
                ILocalPolicy local;
                bool waitingForMax = false;
                if (mode is 4 or 5 && !(_local != null && _localMode == mode))
                {
                    // Max is loading or its last attempt failed: answer with Net now, never wait.
                    EnsureMax(mode);
                    local = Net();
                    waitingForMax = true;
                }
                else
                {
                    local = LoadLocal(mode);
                }
                if (hint != PickHint.None && local is HyperDouPolicy hyper)
                {
                    // Hints / active-play modes: same ONNX model, same session. Auto play
                    // (hint None) never enters this branch, so its fast path is unchanged.
                    var hc = hyper.ChooseHint(p, moves, cancel, hint == PickHint.Active);
                    move = hc.Move;
                    engine = hyper.Name;
                    ranked = hc.Ranked;
                    passProbability = hc.PassProbability;
                    moveProbability = hc.MoveProbability;
                    passPreferred = hc.PassPreferred;
                    activeHint = hint == PickHint.Active;
                    detail = hint == PickHint.Active ? "active" : "hint";
                }
                else
                {
                    move = local.Choose(p, moves, cancel, budget);
                    engine = local.Name;
                }
                if (local is TianyiPolicy { LastReport: { } report } && report.Note is "pimc" or "timeout-fallback" or "error-fallback")
                    detail = $"{report.Note} q=[{string.Join(",", report.Scores)}] {report.Worlds}w";
                else if (local is MaxPolicy { LastNote: { } note })
                    detail = note;
                else if (waitingForMax)
                    detail = "max-loading";
            }
        }
        cancel.ThrowIfCancellationRequested();
        if (!moves.Contains(move)) throw new InvalidDataException(Tr("无法匹配当前合法动作。", "No matching legal move."));
        return new(p.Version, move, engine, Stopwatch.GetElapsedTime(start), detail)
        {
            ActiveHint = activeHint, PassPreferred = passPreferred, PassProbability = passProbability,
            MoveProbability = moveProbability, Ranked = ranked
        };
    }

    // Loading the CPU session is expensive. Start on connection, before the first turn.
    // A cold-start error is reported on demand by PickAsync, so it never blocks cloud play.
    // Max modes only start the background load here; the returned task completes when the
    // sidecar is ready or the attempt failed, and never holds the lock while waiting.
    public Task WarmUpAsync(int mode = 0)
    {
        mode = Normalize(mode);
        lock (_sync)
        {
            if (_disposed) return Task.CompletedTask;
            if (mode is 4 or 5) return EnsureMax(mode);
        }
        return Task.Run(() =>
        {
            lock (_sync)
            {
                if (_disposed || _local != null && _localMode == mode) return;
                try { LoadLocal(mode); }
                catch (Exception ex) when (ex is FileNotFoundException or InvalidDataException) { }
            }
        });
    }

    public async Task<BidDecision> BidAsync(Auction bid, DecisionOptions options, int seconds, CancellationToken token)
    {
        if (bid.Hand.Count != 17) throw new InvalidOperationException(Tr("争夺手牌不完整", "Incomplete bidding hand"));
        if (options.Cloud)
        {
            var remote = options.Remote;
            var budget = TimeSpan.FromMilliseconds(Math.Min(remote.TimeoutMs, (seconds - options.ReserveSeconds)*1000 - 400));
            bool take = await Client(remote).BidAsync(bid.Hand.Tokens(),bid.Previous,credential(remote),budget,token,bid.Rebid).ConfigureAwait(false);
            return new(bid,take,"Cloud");
        }
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed,this);
            token.ThrowIfCancellationRequested();
            var mode = Normalize(options.LocalMode);
            if (mode is 4 or 5)
            {
                // Bidding always goes straight to the Net anchor; Max may keep loading in background.
                EnsureMax(mode);
                return Net().Bid(bid);
            }
            var local = LoadLocal(mode);
            return local switch
            {
                TianyiPolicy tianyi => tianyi.Bid(bid),
                MaxPolicy max => max.Bid(bid),
                _ => ((HyperDouPolicy)local).Bid(bid)
            };
        }
    }

    private static int Normalize(int mode) => Enum.IsDefined(typeof(TianyiMode), mode) ? mode : 0;

    // Must be called under _sync.
    private HyperDouPolicy Net()
    {
        if (_net != null) return _net;
        var file = Path.Combine(modelFolder, "hyperdou.onnx");
        if (File.Exists(file)) return _net = new HyperDouPolicy(file);
        throw new FileNotFoundException(Tr("未找到本地模型，请修复安装。", "Local model missing. Repair the installation."));
    }

    // Must be called under _sync. Never constructs a MaxPolicy (that happens off-lock).
    private ILocalPolicy LoadLocal(int mode)
    {
        mode = Normalize(mode);
        if (mode is 4 or 5)
        {
            if (_local != null && _localMode == mode) return _local;
            EnsureMax(mode);
            return Net();
        }
        if (mode == 0)
        {
            var net = Net();
            if (!ReferenceEquals(_local, net) || _localMode != 0) SetLocal(net, 0);
            return net;
        }
        if (_local != null && _localMode == mode) return _local;
        ILocalPolicy? created;
        try { created = new TianyiPolicy(modelFolder, (TianyiMode)mode); }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or InvalidDataException)
        {
            // Optional search material missing: degrade to the same anchor as Fast mode.
            created = null;
        }
        catch (Exception ex) when (ex is not FileNotFoundException)
        {
            throw new InvalidDataException(Tr("本地模型无法载入，请修复安装。", "Cannot load the local model. Repair the installation."), ex);
        }
        if (created == null) created = Net();
        SetLocal(created, mode);
        return created;
    }

    private void SetLocal(ILocalPolicy next, int mode)
    {
        var previous = _local;
        _local = next;
        _localMode = mode;
        // The Net anchor is permanent until Dispose; never dispose it when switching modes.
        if (previous != null && !ReferenceEquals(previous, next) && !ReferenceEquals(previous, _net)) previous.Dispose();
    }

    // Must be called under _sync. Starts a background load at most once at a time.
    private Task EnsureMax(int mode)
    {
        if (_local != null && _localMode == mode) return Task.CompletedTask;
        if (_maxLoading) return _maxMode == mode && _maxLoad != null ? _maxLoad : Task.CompletedTask;
        if (_maxMode == mode && Environment.TickCount64 < _maxRetryAt) return Task.CompletedTask;
        if (_local is MaxPolicy)
        {
            // Switching Max objective: drop the old sidecar now; Net answers until the new one is ready.
            var old = _local;
            _local = null;
            _localMode = -1;
            old.Dispose();
        }
        _maxLoading = true;
        _maxMode = mode;
        int generation = ++_maxGeneration;
        var task = Task.Run(() => LoadMax(mode, generation));
        _maxLoad = task;
        return task;
    }

    // Runs off-lock: MaxPolicy construction may block waiting for the sidecar's ready line.
    private void LoadMax(int mode, int generation)
    {
        ILocalPolicy? built = null;
        Exception? failure = null;
        try { built = new MaxPolicy(modelFolder, adp: mode == 5); }
        catch (Exception ex)
        {
            failure = ex;
        }
        lock (_sync)
        {
            if (generation == _maxGeneration)
            {
                _maxLoading = false;
                _maxLoad = null;
            }
            if (_disposed || generation != _maxGeneration)
            {
                built?.Dispose();
                return;
            }
            if (built != null)
            {
                var previous = _local;
                _local = built;
                _localMode = mode;
                _maxRetryAt = 0;
                if (previous != null && !ReferenceEquals(previous, built) && !ReferenceEquals(previous, _net)) previous.Dispose();
                return;
            }
            _maxRetryAt = Environment.TickCount64 + MaxLoadRetryMs;
            if (Environment.GetEnvironmentVariable("MAX_DEBUG") == "1")
                Console.Error.WriteLine($"[max] load mode {mode} failed: {failure?.GetType().Name}: {failure?.Message}");
        }
    }

    private CloudDecisionClient Client(CloudOptions remote)
    {
        if (!Uri.TryCreate(remote.Endpoint.Trim(), UriKind.Absolute, out var url) ||
            url.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(url.UserInfo) ||
            string.IsNullOrWhiteSpace(remote.Model))
            throw new InvalidOperationException(Tr("请在设置中填写服务地址和模型名。", "Enter the API endpoint and model in Settings."));
        return new(http, url, remote.Protocol, remote.Model.Trim());
    }

    public async Task TestAsync(CloudOptions remote, string? apiKey, CancellationToken cancel)
    {
        var sample = new TableView(Seat.Self, ["BJ", "2", "2", "A", "K", "K"], ["2", "BJ", "K"],
            new(6,14,15), new(Seat.Right, ["A","A"]), [], false);
        await Client(remote).DecideAsync(new(Guid.NewGuid(), sample, [["2","2"],[]]), apiKey,
            TimeSpan.FromMilliseconds(remote.TimeoutMs), cancel);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            _disposed = true;
            _maxGeneration++;
            var local = _local;
            _local = null;
            _localMode = -1;
            if (local != null && !ReferenceEquals(local, _net)) local.Dispose();
            _net?.Dispose();
            _net = null;
        }
    }
}
