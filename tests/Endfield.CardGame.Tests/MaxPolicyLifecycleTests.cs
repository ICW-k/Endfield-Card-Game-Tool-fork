// SPDX-License-Identifier: AGPL-3.0-only
using System.Diagnostics;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using static Endfield.CardGame.Core.Cards;

namespace Endfield.CardGame.Tests;

// Exercises the real Python sidecar protocol with a fake script so lifecycle
// failures (idle exit, timeout, late response, cancel, slow restart) can be
// tested deterministically. Skipped silently when the torch runtime is absent.
public sealed class MaxPolicyLifecycleTests : IDisposable
{
    private static readonly string? Python = FindPython();
    private static readonly Cards Hand = Parse("3445566778899TJQKAK2");
    private static readonly Cards Bonus = Parse("AK2");
    private readonly List<string> _folders = [];

    private static string? FindApp()
    {
        foreach (var start in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(start);
            while (dir != null)
            {
                var app = Path.Combine(dir.FullName, "app");
                if (File.Exists(Path.Combine(app, "Endfield.CardGame.slnx"))) return app;
                dir = dir.Parent;
            }
        }
        return null;
    }

    private static string? FindPython()
    {
        if (FindApp() is not { } app) return null;
        var note = Path.Combine(app, "artifacts/Models/max/python.txt");
        var line = File.Exists(note)
            ? File.ReadLines(note).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'))
            : null;
        return line != null && File.Exists(line) ? line : null;
    }

    private static Position Start()
    {
        var deal = new Deal(DealStart.New(Seat.Self, Hand, Bonus));
        return deal.Current;
    }

    private string MakeFolder(Dictionary<string, object?> behavior)
    {
        if (Python == null) return "";
        var root = Path.Combine(Path.GetTempPath(), "max-life-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "max/hyperdou"));
        Directory.CreateDirectory(Path.Combine(root, "max/weights"));
        File.Copy(FindOnnx(), Path.Combine(root, "hyperdou.onnx"));
        File.WriteAllText(Path.Combine(root, "max/python.txt"), Python + "\n");
        foreach (var f in new[] { "doudizhu_rs.pyd", "hyperdou/__init__.py", "weights/hyperdou_net_v1.0_bf16.pt",
                     "weights/yomi_ftt_v1.0.pt", "weights/search_value_v1.0.pt" })
            File.WriteAllText(Path.Combine(root, "max", f), "");
        File.WriteAllText(Path.Combine(root, "max/max_sidecar.py"), FakeScript);
        SetBehavior(root, behavior);
        _folders.Add(root);
        return root;
    }

    private static string FindOnnx()
    {
        var app = FindApp() ?? throw new FileNotFoundException("Cannot locate the app folder.");
        return Path.Combine(app, "artifacts/Models/hyperdou.onnx");
    }

    private static void SetBehavior(string folder, Dictionary<string, object?> behavior) =>
        File.WriteAllText(Path.Combine(folder, "max/behavior.json"), System.Text.Json.JsonSerializer.Serialize(behavior));

    private static double TimedChoose(MaxPolicy policy, Position p, Move[] moves, CancellationToken cancel = default)
    {
        var sw = Stopwatch.StartNew();
        policy.Choose(p, moves, cancel);
        return sw.Elapsed.TotalMilliseconds;
    }

    [Fact]
    public void IdleExitFallsBackFastThenRestarts()
    {
        if (Python == null) return;
        var folder = MakeFolder(new() { ["exit_after_per_process"] = 1 });
        using var policy = new MaxPolicy(folder, adp: false);
        var p = Start();
        var moves = p.Legal();
        double first = TimedChoose(policy, p, moves);
        Assert.Equal(1, policy.Successes);
        Assert.Equal("max", policy.LastNote);
        Thread.Sleep(400); // let the fake sidecar exit between requests
        double second = TimedChoose(policy, p, moves);
        Assert.True(second < 500, $"fallback took {second:F0} ms");
        Assert.Equal("max-fallback", policy.LastNote);
        Assert.Equal(1, policy.Fallbacks);
        Assert.Equal(1, policy.LazySpinShortcuts);
        Assert.Equal(0, policy.Failures);
        Assert.Equal(1, policy.Successes);
        Assert.True(first < 3000, $"first sidecar call took {first:F0} ms");
        Thread.Sleep(3000); // background restart completes off the request path
        TimedChoose(policy, p, moves);
        Assert.Equal(2, policy.Successes);
        Assert.Equal(1, policy.Fallbacks);
        Assert.Equal("max", policy.LastNote);
    }

    [Fact]
    public void StartupFailureIsReported()
    {
        if (Python == null) return;
        var folder = MakeFolder(new() { ["ready"] = false });
        var ex = Assert.Throws<InvalidDataException>(() => new MaxPolicy(folder, adp: false));
        Assert.Contains("boom", ex.Message);
    }

    [Fact]
    public void TimeoutCountsFailureAndRestartsWithFreshProcess()
    {
        if (Python == null) return;
        var folder = MakeFolder(new() { ["delay"] = 5 });
        var old = Environment.GetEnvironmentVariable("HYPERDOU_MAX_BUDGET_MS");
        Environment.SetEnvironmentVariable("HYPERDOU_MAX_BUDGET_MS", "400");
        MaxPolicy policy;
        try { policy = new MaxPolicy(folder, adp: false); }
        finally { Environment.SetEnvironmentVariable("HYPERDOU_MAX_BUDGET_MS", old); }
        using (policy)
        {
            var p = Start();
            var moves = p.Legal();
            double ms = TimedChoose(policy, p, moves);
            Assert.True(ms < 2500, $"timeout fallback took {ms:F0} ms");
            Assert.Equal("max-fallback", policy.LastNote);
            Assert.Equal(1, policy.Requests);
            Assert.Equal(1, policy.Failures);
            Assert.Equal(1, policy.Fallbacks);
            Assert.Equal(0, policy.Successes);
            SetBehavior(folder, new() { ["delay"] = 0 });
            Thread.Sleep(3000);
            TimedChoose(policy, p, moves);
            Assert.Equal(1, policy.Successes);
            Assert.Equal(1, policy.Fallbacks);
            Assert.Equal("max", policy.LastNote);
        }
    }

    [Fact]
    public void CancellationAbortsWithoutCountingFallback()
    {
        if (Python == null) return;
        var folder = MakeFolder(new() { ["delay"] = 5 });
        using var policy = new MaxPolicy(folder, adp: false);
        var p = Start();
        var moves = p.Legal();
        using var cts = new CancellationTokenSource(150);
        Assert.ThrowsAny<OperationCanceledException>(() => policy.Choose(p, moves, cts.Token));
        Assert.Equal(0, policy.Failures);
        Assert.Equal(0, policy.Fallbacks);
        Assert.Equal(1, policy.Requests);
        SetBehavior(folder, new() { ["delay"] = 0 });
        Thread.Sleep(3000);
        TimedChoose(policy, p, moves);
        Assert.Equal(1, policy.Successes);
        Assert.Equal(0, policy.Fallbacks);
    }

    [Fact]
    public void RequestsDuringRestartFallBackWithoutBlocking()
    {
        if (Python == null) return;
        var folder = MakeFolder(new() { ["exit_after_per_process"] = 1 });
        using var policy = new MaxPolicy(folder, adp: false);
        var p = Start();
        var moves = p.Legal();
        TimedChoose(policy, p, moves);
        Assert.Equal(1, policy.Successes);
        Thread.Sleep(400);
        SetBehavior(folder, new() { ["ready_delay"] = 1.2 });
        double fallback1 = TimedChoose(policy, p, moves);
        double fallback2 = TimedChoose(policy, p, moves);
        Assert.True(fallback1 < 500 && fallback2 < 500, $"fallback took {fallback1:F0}/{fallback2:F0} ms");
        Assert.Equal("max-fallback", policy.LastNote);
        Assert.Equal(2, policy.Fallbacks);
        Thread.Sleep(3000);
        TimedChoose(policy, p, moves);
        Assert.Equal(2, policy.Successes);
        Assert.Equal(2, policy.Fallbacks);
    }

    [Theory]
    [InlineData("missing_action")]
    [InlineData("fractional")]
    [InlineData("malformed_stats")]
    public void MalformedReplyFallsBackExactlyOnceWithoutThrowing(string replyMode)
    {
        if (Python == null) return;
        var folder = MakeFolder(new() { ["reply_mode"] = replyMode });
        using var policy = new MaxPolicy(folder, adp: false);
        var p = Start();
        var moves = p.Legal();
        Move move = policy.Choose(p, moves, CancellationToken.None); // must not throw
        Assert.Contains(move, moves);
        Assert.Equal("max-fallback", policy.LastNote);
        Assert.Equal(1, policy.Requests);
        Assert.Equal(0, policy.Successes);
        Assert.Equal(1, policy.Failures);
        Assert.Equal(1, policy.Fallbacks);
    }

    [Fact]
    public void ExplicitBudgetCapsTheWholeRequest()
    {
        if (Python == null) return;
        var folder = MakeFolder(new() { ["delay"] = 5 });
        using var policy = new MaxPolicy(folder, adp: false);
        var p = Start();
        var moves = p.Legal();
        var sw = Stopwatch.StartNew();
        var move = policy.Choose(p, moves, CancellationToken.None, TimeSpan.FromMilliseconds(600));
        Assert.True(sw.ElapsedMilliseconds < 1800, $"budgeted choose took {sw.ElapsedMilliseconds} ms");
        Assert.Contains(move, moves);
        Assert.Equal("max-fallback", policy.LastNote);
        Assert.Equal(1, policy.Requests);
        Assert.Equal(1, policy.Failures);
        Assert.Equal(1, policy.Fallbacks);
        Assert.Equal(0, policy.Successes);
    }

    [Fact]
    public void TraceRecordsBudgetCapAndRequestState()
    {
        if (Python == null) return;
        var folder = MakeFolder(new());
        using var policy = new MaxPolicy(folder, adp: false);
        var p = Start();
        var moves = p.Legal();
        policy.Choose(p, moves, CancellationToken.None, TimeSpan.FromMilliseconds(700));
        var trace = policy.LastTrace;
        Assert.NotNull(trace);
        Assert.Equal(700, trace!.BudgetMs);
        Assert.Equal(600, trace.RequestCapMs); // 700 minus MaxPolicy's 100 ms safety margin
        Assert.Equal("max", trace.RequestedPolicy);
        Assert.Equal("max", trace.ActualPolicy);
        Assert.True(trace.RequestSent);
        Assert.True(trace.ProcessGeneration >= 1);
        Assert.Null(trace.FallbackReason);

        // below MaxPolicy's internal floor: immediate Net fallback with a recorded reason
        policy.Choose(p, moves, CancellationToken.None, TimeSpan.FromMilliseconds(350));
        var fb = policy.LastTrace;
        Assert.NotNull(fb);
        Assert.Equal("net", fb!.ActualPolicy);
        Assert.Equal("budget", fb.FallbackReason);
        Assert.False(fb.RequestSent);
    }

    [Fact]
    public void TimeoutTraceRecordsRequestSentAndReason()
    {
        if (Python == null) return;
        var folder = MakeFolder(new() { ["delay"] = 5 });
        using var policy = new MaxPolicy(folder, adp: false);
        var p = Start();
        var moves = p.Legal();
        policy.Choose(p, moves, CancellationToken.None, TimeSpan.FromMilliseconds(700));
        var trace = policy.LastTrace;
        Assert.NotNull(trace);
        Assert.Equal("net", trace!.ActualPolicy);
        Assert.True(trace.RequestSent);
        Assert.Contains("TimeoutException", trace.FallbackReason);
        Assert.Equal(1, policy.Requests);
        Assert.Equal(1, policy.Failures);
        Assert.Equal(1, policy.Fallbacks);
        Assert.Equal(0, policy.Successes);
    }

    [Fact]
    public async Task SlowMaxWarmupNeverBlocksBidOrPlay()
    {
        if (Python == null) return;
        var folder = MakeFolder(new() { ["ready_delay"] = 2.0 });
        using var http = new HttpClient();
        using var engine = new Decisions(folder, http, _ => null);
        var auction = new Auction(Hand - Bonus, -1, -1);
        var opts = new DecisionOptions(false, new CloudOptions("", "", default)) { LocalMode = 4 };
        await engine.WarmUpAsync(0); // Net anchor already resident, as in normal play
        var warm = engine.WarmUpAsync(4);
        var sw = Stopwatch.StartNew();
        var bid = await engine.BidAsync(auction, opts, 3, CancellationToken.None);
        Assert.True(sw.ElapsedMilliseconds < 800, $"bid waited for warmup: {sw.ElapsedMilliseconds} ms");
        Assert.Equal("HyperDou-Net", bid.Engine);

        var position = new Deal(DealStart.New(Seat.Self, Hand, Bonus)).Current;
        sw.Restart();
        var whileLoading = await engine.PickAsync(position, opts, null, CancellationToken.None);
        Assert.True(sw.ElapsedMilliseconds < 800, $"pick waited for warmup: {sw.ElapsedMilliseconds} ms");
        Assert.Equal("HyperDou-Net", whileLoading.Engine);

        await warm; // completes when the delayed sidecar is ready
        var ready = Stopwatch.StartNew();
        Selection? picked = null;
        while (ready.ElapsedMilliseconds < 4000)
        {
            picked = await engine.PickAsync(position, opts, null, CancellationToken.None);
            if (picked.Engine.StartsWith("HyperDou-Max", StringComparison.Ordinal)) break;
            await Task.Delay(50);
        }
        Assert.NotNull(picked);
        Assert.StartsWith("HyperDou-Max", picked!.Engine);
    }

    public void Dispose()
    {
        foreach (var folder in _folders)
            try { Directory.Delete(folder, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private const string FakeScript = """
        import json, sys, time
        from pathlib import Path
        here = Path(__file__).resolve().parent
        def cfg():
            p = here / "behavior.json"
            return json.loads(p.read_text(encoding="utf-8")) if p.exists() else {}
        c = cfg()
        delay = float(c.get("ready_delay", 0) or 0)
        if delay > 0:
            time.sleep(delay)
        if not c.get("ready", True):
            print(json.dumps({"ok": False, "fatal": True, "error": "boom"}), flush=True)
            sys.exit(2)
        print(json.dumps({"ok": True, "ready": True, "protocol": 2, "objective": "wp",
            "farmer_mode": "strict_eg16", "force_search": False, "blueprint_only": False,
            "midgame_dag_requested": False, "midgame_dag_effective": False, "endgame_cards": 24,
            "conf_landlord": 0.80, "conf_farmer": 0.68, "node_budget": 30000,
            "threads_torch": 0, "threads_rayon": None, "python": "fake", "torch": "fake", "load_ms": 1.0}), flush=True)
        served = 0
        for line in sys.stdin:
            line = line.strip()
            if not line:
                continue
            req = json.loads(line)
            cmd = req.get("cmd")
            if cmd == "quit":
                break
            if cmd == "ping":
                print(json.dumps({"ok": True}), flush=True)
                continue
            c = cfg()
            d = float(c.get("delay", 0) or 0)
            if d > 0:
                time.sleep(d)
            legal = req.get("legal") or []
            reply_mode = c.get("reply_mode")
            if reply_mode == "missing_action":
                print(json.dumps({"ok": True}), flush=True)
                continue
            if reply_mode == "fractional":
                print(json.dumps({"ok": True, "action": [3.5]}), flush=True)
                continue
            if reply_mode == "malformed_stats":
                print(json.dumps({"ok": True, "action": legal[0] if legal else [], "stats": "invalid"}), flush=True)
                continue
            action = legal[0] if legal else []
            print(json.dumps({"ok": True, "action": action, "elapsed_ms": 1.0, "stats": {"fast_bp": 1}}), flush=True)
            served += 1
            limit = int(c.get("exit_after_per_process", 0) or 0)
            if limit > 0 and served >= limit:
                break
        """;
}
