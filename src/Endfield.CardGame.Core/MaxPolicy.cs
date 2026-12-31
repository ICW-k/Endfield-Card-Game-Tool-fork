// SPDX-License-Identifier: AGPL-3.0-only
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using System.Text.Json;
using Endfield.CardGame.Cloud;
using static Endfield.CardGame.UiText;

namespace Endfield.CardGame.Core;

// HyperDou-Max v1.0 (Net + Yomi-FTT belief + V_psi + endgame search) runs in a
// local Python sidecar because the official search is PyTorch + a Rust extension.
// The sidecar samples one valid completion with Determinizer and replays the
// public history from turn 0 on every decision (restoring the hero's own KV
// cache while replaying). The C# legal move set, expected hero seat, hand and
// counts are sent along so the root candidates, acting seat and replay state are
// cross-checked. Limited-redistribution audits showed no action change, but the
// upstream bounded/parallel solver keeps a process-wide transposition table, so
// repeating the same position can still flip near the override threshold; the
// sidecar therefore stays resident during normal play.
// Any failure, timeout or missing runtime degrades to the HyperDou-Net ONNX
// anchor so auto-play never stalls; the whole request (build, write, wait) shares
// one absolute deadline. After a timeout the sidecar is detached and restarted
// in the background while the fallback move is played, never blocking the next move.
public sealed class MaxPolicy : ILocalPolicy, ITraceablePolicy, IVerifiedPolicy
{
    private const int ReadyTimeoutMs = 90_000;
    private const int DefaultBudgetMs = 4000;

    private sealed class Sidecar
    {
        public required Process Process { get; init; }
        public required BlockingCollection<string> Lines { get; init; }
        public required Queue<string> Errors { get; init; }
        public int Generation { get; init; }
        public volatile bool Ready;

        public string ErrorTail()
        {
            lock (Errors) return string.Join(" | ", Errors.TakeLast(3));
        }

        // Kill must never block the caller (it runs on the decision path before
        // falling back to Net): request termination now, reap/dispose off-thread.
        public void Kill()
        {
            Ready = false;
            var process = Process;
            try
            {
                if (!process.HasExited) process.Kill(true);
            }
            catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or NotSupportedException or ObjectDisposedException)
            {
                return;
            }
            _ = Task.Run(() =>
            {
                try { process.WaitForExit(3000); } catch (Exception ex) when (ex is InvalidOperationException or ObjectDisposedException or SystemException) { }
                try { process.Dispose(); } catch (Exception ex) when (ex is InvalidOperationException or SystemException) { }
            });
        }
    }

    private readonly string _folder;
    private readonly string _maxDir;
    private readonly string _objective;
    private readonly string[] _extraArgs;
    private readonly int _budgetMs;
    private readonly bool _knownPartnerMode;
    private readonly HyperDouPolicy _net;
    private readonly object _sync = new();   // serializes Choose / Dispose
    private readonly object _life = new();   // guards sidecar lifecycle fields only
    private Sidecar? _sidecar;
    private bool _starting;
    private bool _disposed;
    private string? _lastNote;
    private double _lastElapsedMs;
    private DecisionTrace? _lastTrace;
    private string? _readyInfo;
    private int _generation;
    private int _calls, _unique, _finish, _lazy, _requests, _successes, _failures, _fallbacks, _decisions, _endgames, _dags, _overrides;

    public string Name { get; }
    public DecisionTrace? LastTrace { get { lock (_sync) return _lastTrace?.Clone(); } }
    public string? ReadyInfoJson { get { lock (_life) return _readyInfo; } }
    public string Identity { get; }
    // Experiment hook (PLAN_ASSIST_KNOWN_PHASE2.md §2.2): when known mode is on,
    // the runner sets the partner's exact remaining hand before each Choose and
    // clears it afterwards. Plain mode never reads this property.
    public Cards? KnownPartnerHand { get; set; }
    public bool KnownPartnerMode => _knownPartnerMode;
    public string? LastNote { get { lock (_sync) return _lastNote; } }
    public int Calls { get { lock (_sync) return _calls; } }
    public int Unique { get { lock (_sync) return _unique; } }
    public int FinishShortcuts { get { lock (_sync) return _finish; } }
    public int LazySpinShortcuts { get { lock (_sync) return _lazy; } }
    public int Requests { get { lock (_sync) return _requests; } }
    public int Successes { get { lock (_sync) return _successes; } }
    public int Failures { get { lock (_sync) return _failures; } }
    public int Fallbacks { get { lock (_sync) return _fallbacks; } }
    public int Decisions { get { lock (_sync) return _decisions; } }
    public int EndgameSearches { get { lock (_sync) return _endgames; } }
    public int DagSearches { get { lock (_sync) return _dags; } }
    public int Overrides { get { lock (_sync) return _overrides; } }
    public double LastElapsedMs { get { lock (_sync) return _lastElapsedMs; } }

    public MaxPolicy(string folder, bool adp, string? extraArgs = null, bool knownPartnerMode = false)
    {
        _folder = Path.GetFullPath(folder);
        _maxDir = Path.Combine(_folder, "max");
        _objective = adp ? "adp" : "wp";
        _knownPartnerMode = knownPartnerMode;
        _extraArgs = string.IsNullOrWhiteSpace(extraArgs) ? [] : extraArgs.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        // Experiment knob: HYPERDOU_MAX_BUDGET_MS raises the per-move timeout (default 4 s).
        _budgetMs = int.TryParse(Environment.GetEnvironmentVariable("HYPERDOU_MAX_BUDGET_MS"), out var ms) && ms >= 300
            ? ms : DefaultBudgetMs;
        Name = (adp ? "HyperDou-Max (ADP)" : "HyperDou-Max (WP)") + (extraArgs is { Length: > 0 } ? " [" + extraArgs.Trim() + "]" : "");
        Identity = $"HyperDou-Max|objective={_objective}|bp={(HasFlag("--blueprint-only") ? 1 : 0)}|force={(HasFlag("--force-search") ? 1 : 0)}" +
                   $"|farmer={Option("--farmer-mode", "strict_eg16")}|dag={(HasFlag("--midgame-dag") ? 1 : 0)}" +
                   $"|eg={Option("--endgame-cards", "24")}|conf={Option("--conf-landlord", "0.80")}/{Option("--conf-farmer", "0.68")}|nodes=30000" +
                   (knownPartnerMode ? "|known=partner" : "");
        var hyper = Path.Combine(_folder, "hyperdou.onnx");
        if (!File.Exists(hyper)) throw new FileNotFoundException(Tr("未找到本地模型 hyperdou.onnx。", "Local model hyperdou.onnx missing."), hyper);
        if (!Available(_folder, out var reason)) throw new FileNotFoundException(reason!);
        _net = new HyperDouPolicy(hyper);
        try
        {
            var side = Launch();
            try
            {
                _readyInfo = ValidateReady(WaitReady(side, CancellationToken.None));
            }
            catch
            {
                side.Kill();
                throw;
            }
            _sidecar = side;
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or InvalidDataException
                                       or System.ComponentModel.Win32Exception or JsonException or OperationCanceledException)
        {
            _net.Dispose();
            throw new InvalidDataException(Tr("HyperDou-Max 后台进程启动失败：", "HyperDou-Max sidecar failed to start: ") + ex.Message, ex);
        }
    }

    // Resolve the Python interpreter that owns torch: env override, then
    // Models/max/python.txt, then an optional embedded Models/max/python/python.exe.
    public static string? Runtime(string folder)
    {
        var max = Path.Combine(Path.GetFullPath(folder), "max");
        var candidates = new List<string>();
        if (Environment.GetEnvironmentVariable("HYPERDOU_PYTHON") is { Length: > 0 } env) candidates.Add(env);
        var note = Path.Combine(max, "python.txt");
        if (File.Exists(note))
        {
            var line = File.ReadLines(note).Select(l => l.Trim()).FirstOrDefault(l => l.Length > 0 && !l.StartsWith('#'));
            if (line != null) candidates.Add(line);
        }
        candidates.Add(Path.Combine(max, "python", "python.exe"));
        return candidates.FirstOrDefault(File.Exists);
    }

    public static bool Available(string folder, out string? reason)
    {
        var max = Path.Combine(Path.GetFullPath(folder), "max");
        reason = null;
        if (Runtime(folder) is not { } python)
        {
            reason = Tr("未找到带 torch 的 Python（检查 Models/max/python.txt 或环境变量 HYPERDOU_PYTHON）。",
                "No Python with torch found (check Models/max/python.txt or HYPERDOU_PYTHON).");
            return false;
        }
        if (!File.Exists(python))
        {
            reason = Tr("python.txt 指向的解释器不存在：", "Interpreter in python.txt does not exist: ") + python;
            return false;
        }
        foreach (var file in new[] { "max_sidecar.py", "doudizhu_rs.pyd", "hyperdou/__init__.py",
                     "weights/hyperdou_net_v1.0_bf16.pt", "weights/yomi_ftt_v1.0.pt", "weights/search_value_v1.0.pt" })
            if (!File.Exists(Path.Combine(max, file)))
            {
                reason = Tr("缺少 HyperDou-Max 运行文件：Models/max/", "Missing HyperDou-Max runtime file: Models/max/") + file;
                return false;
            }
        return true;
    }

    public static int EnvRank(int rank) => rank switch { < 12 => rank + 3, 12 => 17, 13 => 20, _ => 30 };

    public static int LocalRank(int value) => value switch { >= 3 and <= 14 => value - 3, 17 => 12, 20 => 13, 30 => 14, _ => -1 };

    public static int[] Encode(Cards cards)
    {
        var list = new List<int>(cards.Count);
        for (int r = 0; r < 15; r++)
            for (int n = cards[r]; n > 0; n--) list.Add(EnvRank(r));
        return list.ToArray();
    }

    public static Cards? Decode(int[] action)
    {
        Cards cards = default;
        foreach (var v in action)
        {
            int r = LocalRank(v);
            if (r < 0) return null;
            cards += Cards.Of(r);
        }
        return cards;
    }

    // Seat order in the HyperDou environment: 0 = landlord, 1 = landlord_down
    // (next seat in turn order), 2 = landlord_up (previous seat). Counts use the
    // same order; Hand is the protagonist's current hand in environment encoding.
    public sealed record Payload(int[] First, int[] Second, int[] Third, int[] Bottom, int[][] History, int Seat,
        int[] Hand, int[] Counts);

    // Environment seat of the protagonist (Self) given the landlord's seat.
    public static int HeroSeat(Position p) => ((int)Seat.Self - (int)p.Landlord + 3) % 3;

    public static Payload Build(Position p, Cards? knownPartner = null)
    {
        if (!p.Full) throw new InvalidDataException("Full deal history required");
        if (p.History.Length == 0 && p.Landlord != Seat.Self) throw new InvalidDataException("Empty history without landlord lead");
        var rng = new Random(Seed(p));
        var hands = Determinizer.Sample(p, rng, null, 1, knownPartner);
        if (hands[(int)Seat.Self] != p.Hand) throw new InvalidDataException("Sampled protagonist hand mismatch");
        var played = new Cards[3];
        foreach (var t in p.History) played[(int)t.Seat] += t.Cards;
        var initial = new Cards[3];
        for (int i = 0; i < 3; i++)
        {
            if (hands[i].Count != p.Counts.Get((Seat)i)) throw new InvalidDataException("Sampled hand count mismatch");
            initial[i] = hands[i] + played[i];
        }
        var lord = p.Landlord;
        var full = initial[(int)lord];
        if (full.Count != 20 || !full.Contains(p.Start.Bottom)) throw new InvalidDataException("Landlord hand does not contain the bottom cards");
        var first = full - p.Start.Bottom;
        var second = initial[(int)lord.Next()];
        var third = initial[(int)lord.Previous()];
        if (first.Count != 17 || second.Count != 17 || third.Count != 17) throw new InvalidDataException("Unexpected initial hand size");
        return new(Encode(first), Encode(second), Encode(third), Encode(p.Start.Bottom),
            p.History.Select(t => Encode(t.Cards)).ToArray(), HeroSeat(p), Encode(p.Hand),
            [p.Counts.Get(lord), p.Counts.Get(lord.Next()), p.Counts.Get(lord.Previous())]);
    }

    private static int Seed(Position p)
    {
        uint h = 2166136261;
        void Mix(int v) { h ^= (uint)v; h *= 16777619; }
        foreach (var r in p.Hand.Ranks()) Mix(r + 1);
        foreach (var r in p.Start.Bottom.Ranks()) Mix(r + 17);
        Mix((int)p.Landlord); Mix((int)p.Active); Mix(p.History.Length);
        foreach (var t in p.History) { Mix((int)t.Seat); foreach (var r in t.Cards.Ranks()) Mix(r + 3); Mix(0); }
        return (int)(h & 0x7fffffff);
    }

    public BidDecision Bid(Auction auction) => _net.Bid(auction);

    private Move Prior(Position p, Move[] moves, CancellationToken cancel) => _net.Choose(p, moves, cancel);

    // Every fallback goes through here so the counter, engine tag and trace stay honest.
    private Move Fallback(Position p, Move[] moves, CancellationToken cancel, string note, string reason, DecisionTrace trace)
    {
        _fallbacks++;
        _lastNote = note;
        trace.ActualPolicy = "net";
        trace.FallbackReason = reason;
        trace.Note = note;
        if (string.IsNullOrEmpty(trace.Source)) trace.Source = "net_fallback";
        if (_knownPartnerMode)
        {
            trace.KnownSkip ??= "fallback";
        }
        trace.SearchFallback = true;
        _lastTrace = trace;
        if (Environment.GetEnvironmentVariable("MAX_DEBUG") == "1")
            Console.Error.WriteLine($"[max] fallback: {reason}");
        return Prior(p, moves, cancel);
    }

    private void Detach(Sidecar side)
    {
        lock (_life)
        {
            if (ReferenceEquals(_sidecar, side)) _sidecar = null;
        }
        side.Kill();
    }

    public Move Choose(Position p, Move[] moves, CancellationToken cancel, TimeSpan? budget = null)
    {
        lock (_sync)
        {
            var trace = new DecisionTrace
            {
                RequestedPolicy = "max",
                ProcessGeneration = Volatile.Read(ref _generation),
            };
            if (_knownPartnerMode)
            {
                trace.KnownMode = true;
                trace.KnownInput = KnownPartnerHand is not null;
            }
            if (moves.Length == 1)
            {
                _unique++;
                trace.ActualPolicy = "shortcut";
                trace.Source = "unique_effective";
                trace.Note = "unique";
                if (_knownPartnerMode) trace.KnownSkip = "unique";
                _lastTrace = trace;
                return moves[0];
            }
            _calls++;
            // Going out now always wins in WP. ADP may prefer splitting a bomb for
            // a higher multiplier (e.g. four-with-two finish), so let Max decide there.
            if (_objective != "adp")
                foreach (var m in moves)
                    if (!m.Cards.Empty && m.Cards == p.Hand)
                    {
                        _finish++;
                        _lastNote = "max";
                        _lastElapsedMs = 0;
                        trace.ActualPolicy = "shortcut";
                        trace.Source = "finish_host";
                        trace.Note = "finish-host";
                        if (_knownPartnerMode) trace.KnownSkip = "finish";
                        _lastTrace = trace;
                        return m;
                    }
            _lastNote = null;
            int limitMs = _budgetMs;
            if (budget.HasValue)
            {
                double avail = budget.Value.TotalMilliseconds - 100;
                trace.BudgetMs = (int)Math.Round(budget.Value.TotalMilliseconds);
                if (avail < 300)
                {
                    _lazy++;
                    return Fallback(p, moves, cancel, "max-fallback", "budget", trace);
                }
                limitMs = (int)Math.Min(_budgetMs, avail);
            }
            trace.RequestCapMs = limitMs;
            if (!p.Full || p.Active != Seat.Self || p.Start.Bottom.Count != 3)
            {
                _lazy++;
                return Fallback(p, moves, cancel, "max-fallback", "incomplete-state", trace);
            }

            Sidecar? side;
            lock (_life) side = _sidecar is { Ready: true } s && !s.Process.HasExited ? s : null;
            if (side == null)
            {
                _lazy++;
                BackgroundRestart();
                return Fallback(p, moves, cancel, "max-fallback", "sidecar-unavailable", trace);
            }
            trace.ProcessGeneration = side.Generation;

            var started = Stopwatch.GetTimestamp();
            // One absolute deadline covers state building, the pipe write, waiting
            // for the reply and reply validation; everything must finish inside it.
            long deadline = started + (long)(limitMs * (double)Stopwatch.Frequency / 1000.0);
            _requests++;
            try
            {
                var payload = BuildPayload(p);
                object request = _knownPartnerMode
                    ? new
                    {
                        cmd = "decide", first = payload.First, second = payload.Second, third = payload.Third,
                        bottom = payload.Bottom, history = payload.History, seat = payload.Seat,
                        hand = payload.Hand, counts = payload.Counts,
                        legal = moves.Select(m => Encode(m.Cards)).ToArray(), known_world = true
                    }
                    : new
                    {
                        cmd = "decide", first = payload.First, second = payload.Second, third = payload.Third,
                        bottom = payload.Bottom, history = payload.History, seat = payload.Seat,
                        hand = payload.Hand, counts = payload.Counts,
                        legal = moves.Select(m => Encode(m.Cards)).ToArray()
                    };
                var json = JsonSerializer.Serialize(request);
                if (RemainingMs(deadline) <= 0) throw new TimeoutException("Max decision timed out before write");
                var write = Task.Run(() =>
                {
                    side.Process.StandardInput.WriteLine(json);
                    side.Process.StandardInput.Flush();
                });
                if (!((IAsyncResult)write).AsyncWaitHandle.WaitOne(Math.Max(1, RemainingMs(deadline))))
                    throw new TimeoutException("Max decision timed out while writing");
                write.GetAwaiter().GetResult();
                trace.RequestSent = true;
                int left = RemainingMs(deadline);
                if (left <= 0) throw new TimeoutException("Max decision timed out");
                var line = TakeLine(side, left, cancel) ?? throw new TimeoutException("Max decision timed out");
                using var doc = JsonDocument.Parse(line);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("ok", out var ok) ||
                    ok.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new InvalidDataException("Max reply is not a valid protocol object");
                if (ok.ValueKind != JsonValueKind.True)
                    throw new InvalidDataException(
                        root.TryGetProperty("error", out var err) && err.ValueKind == JsonValueKind.String
                            ? err.GetString() ?? "Max error" : "Max error");
                var action = ReadAction(root);
                bool hasStats = root.TryGetProperty("stats", out var stats);
                if (hasStats) ValidateStats(stats);
                var cards = Decode(action) ?? throw new InvalidDataException("Invalid card in Max action");
                foreach (var m in moves)
                {
                    if (m.Cards != cards) continue;
                    // Commit counters only after the entire reply has been validated,
                    // so every request ends in exactly one state (success / failure / cancel).
                    _successes++;
                    _lastElapsedMs = Stopwatch.GetElapsedTime(started).TotalMilliseconds;
                    trace.ActualPolicy = "max";
                    trace.ElapsedMs = _lastElapsedMs;
                    trace.RequestSent = true;
                    if (root.TryGetProperty("trace", out var tr) && tr.ValueKind == JsonValueKind.Object)
                        ApplySidecarTrace(tr, trace);
                    else if (string.IsNullOrEmpty(trace.Source))
                        trace.Source = "max_unknown";
                    if (hasStats)
                    {
                        _lastNote = Note(stats);
                        trace.Note = _lastNote;
                        _decisions++;
                        if (GetInt(stats, "endgame_search") > 0) _endgames++;
                        if (GetInt(stats, "dag_search") > 0) _dags++;
                        _overrides += GetInt(stats, "eg_override") + GetInt(stats, "dag_override");
                    }
                    else
                    {
                        _lastNote = "max";
                        trace.Note = "max";
                    }
                    trace.PriorMove = trace.BpMove;
                    trace.SearchFallback = false;
                    trace.Overridden = trace.EgOverride || trace.DagOverride;
                    if (_knownPartnerMode)
                    {
                        trace.KnownUsed = trace.SidecarKnownWorldUsed == true;
                        trace.KnownSkip = trace.KnownUsed ? null : (trace.SidecarKnownSkip ?? "prior-only");
                    }
                    _lastTrace = trace;
                    if (Environment.GetEnvironmentVariable("MAX_DEBUG") == "1")
                        Console.Error.WriteLine($"[max] cards={cards} ms={_lastElapsedMs:F0} note={_lastNote}");
                    return m;
                }
                throw new InvalidDataException("Max move is not legal: " + cards);
            }
            catch (OperationCanceledException) when (cancel.IsCancellationRequested)
            {
                trace.ActualPolicy = "cancelled";
                trace.FallbackReason = "cancelled";
                trace.Note = "cancelled";
                _lastTrace = trace;
                Detach(side);
                BackgroundRestart();
                throw;
            }
            catch (Exception ex) when (ex is TimeoutException or IOException or InvalidDataException or InvalidOperationException
                                           or JsonException or ArgumentException or ObjectDisposedException)
            {
                _failures++;
                Detach(side);
                BackgroundRestart();
                if (_knownPartnerMode && trace.KnownSkip == null)
                    trace.KnownSkip = ex is InvalidOperationException && ex.Message.Contains("known partner hand", StringComparison.Ordinal)
                        ? "invalid-known" : "fallback";
                return Fallback(p, moves, cancel, "max-fallback", $"{ex.GetType().Name}: {ex.Message}", trace);
            }
        }
    }

    // Known mode requires an exact, internally consistent partner hand; rejection
    // is surfaced as InvalidOperationException and tagged invalid-known instead of
    // silently sampling an ordinary world.
    private Payload BuildPayload(Position p)
    {
        if (!_knownPartnerMode) return Build(p);
        if (KnownPartnerHand is not { } kp) throw new InvalidOperationException("known partner hand missing");
        if (!KnownHands.TryBuild(p, kp, out _, out var error))
        {
            throw new InvalidOperationException("known partner hand invalid: " + error);
        }
        return Build(p, kp);
    }

    private static void ApplySidecarTrace(JsonElement tr, DecisionTrace trace)
    {
        trace.Source = StrOrNull(tr, "source");
        trace.LegalCountEffective = IntOrNull(tr, "legal_count_effective");
        // The sidecar speaks the AlphaDou env encoding; convert its blueprint move
        // into the host's C# rank codes so JSONL has exactly one move encoding.
        var bpEnv = IntArrayOrNull(tr, "bp_move");
        if (bpEnv != null)
        {
            var bpCards = Decode(bpEnv);
            trace.BpMove = bpCards is { } bc ? bc.Ranks(descending: true).ToArray() : bpEnv;
        }
        trace.BpTopP = DoubleOrNull(tr, "bp_top_p");
        trace.SearchAttempted = BoolOrFalse(tr, "search_attempted");
        trace.EgTried = BoolOrFalse(tr, "eg_tried");
        trace.DagTried = BoolOrFalse(tr, "dag_tried");
        trace.EgOverride = BoolOrFalse(tr, "eg_override");
        trace.DagOverride = BoolOrFalse(tr, "dag_override");
        trace.FinishPython = BoolOrNull(tr, "finish_python");
        trace.EgUnknown = BoolOrNull(tr, "eg_unknown");
        trace.SidecarKnownWorld = BoolOrNull(tr, "known_world");
        trace.SidecarKnownWorldUsed = BoolOrNull(tr, "known_world_used");
        trace.SidecarKnownSkip = StrOrNull(tr, "known_skip");
    }

    private static string? StrOrNull(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int? IntOrNull(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : null;

    private static double? DoubleOrNull(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d) ? d : null;

    private static bool BoolOrFalse(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static bool? BoolOrNull(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;

    private static int[]? IntArrayOrNull(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.Array) return null;
        var list = new List<int>();
        foreach (var item in v.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var n)) return null;
            list.Add(n);
        }
        return [.. list];
    }

    private static int RemainingMs(long deadline)
    {
        double ms = (deadline - Stopwatch.GetTimestamp()) * 1000.0 / Stopwatch.Frequency;
        return ms <= 0 ? 0 : (int)Math.Ceiling(ms);
    }

    private static int[] ReadAction(JsonElement root)
    {
        if (!root.TryGetProperty("action", out var el) || el.ValueKind != JsonValueKind.Array)
            throw new InvalidDataException("Max reply is missing a valid action");
        var action = new List<int>();
        foreach (var item in el.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Number || !item.TryGetInt32(out var value))
                throw new InvalidDataException("Max action contains a non-integer card");
            action.Add(value);
        }
        return action.ToArray();
    }

    private static readonly string[] StatFields = ["endgame_search", "dag_search", "eg_override", "dag_override"];

    private static void ValidateStats(JsonElement stats)
    {
        if (stats.ValueKind != JsonValueKind.Object) throw new InvalidDataException("Max reply has malformed stats");
        foreach (var name in StatFields)
        {
            if (!stats.TryGetProperty(name, out var v)) continue;
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out _))
                throw new InvalidDataException("Max reply has malformed stats field: " + name);
        }
    }

    private static int GetInt(JsonElement stats, string name) =>
        stats.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : 0;

    private static string Note(JsonElement stats) =>
        GetInt(stats, "dag_search") > 0 ? "max-dag" : GetInt(stats, "endgame_search") > 0 ? "max-eg" : "max";

    // Create the process and start its readers without waiting for ready.
    private Sidecar Launch()
    {
        var python = Runtime(_folder) ?? throw new FileNotFoundException(Tr("未找到带 torch 的 Python。", "No Python with torch found."));
        var script = Path.Combine(_maxDir, "max_sidecar.py");
        var psi = new ProcessStartInfo(python)
        {
            WorkingDirectory = _maxDir, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add("-u");
        psi.ArgumentList.Add(script);
        psi.ArgumentList.Add("--model-dir");
        psi.ArgumentList.Add(_maxDir);
        psi.ArgumentList.Add("--objective");
        psi.ArgumentList.Add(_objective);
        foreach (var arg in _extraArgs) psi.ArgumentList.Add(arg);
        psi.Environment["PYTHONIOENCODING"] = "utf-8";
        psi.Environment["PYTHONUTF8"] = "1";
        var lines = new BlockingCollection<string>();
        var errors = new Queue<string>();
        var process = new Process { StartInfo = psi };
        process.OutputDataReceived += (_, e) =>
        {
            if (e.Data == null) { try { lines.CompleteAdding(); } catch (ObjectDisposedException) { } return; }
            try { lines.Add(e.Data); } catch (ObjectDisposedException) { } catch (InvalidOperationException) { }
        };
        process.ErrorDataReceived += (_, e) =>
        {
            if (e.Data == null) return;
            lock (errors) { errors.Enqueue(e.Data); while (errors.Count > 30) errors.Dequeue(); }
        };
        process.Start();
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        int generation;
        lock (_life) generation = ++_generation;
        return new Sidecar { Process = process, Lines = lines, Errors = errors, Generation = generation };
    }

    private bool HasFlag(string flag) => _extraArgs.Contains(flag, StringComparer.Ordinal);

    private string Option(string name, string fallback)
    {
        int i = Array.IndexOf(_extraArgs, name);
        return i >= 0 && i + 1 < _extraArgs.Length ? _extraArgs[i + 1] : fallback;
    }

    // Cross-check the sidecar's own declaration of what it loaded against the
    // flags this host asked for, so an option that silently does not take effect
    // (e.g. --blueprint-only, --midgame-dag on WP) fails loudly instead of
    // quietly producing a different arm.
    private string ValidateReady(string line)
    {
        using var doc = JsonDocument.Parse(line);
        var root = doc.RootElement;
        string Str(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() ?? "" : throw new InvalidDataException("Max ready is missing " + name);
        bool Bool(string name) => root.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean() : throw new InvalidDataException("Max ready is missing " + name);
        double Num(string name) => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetDouble(out var d)
            ? d : throw new InvalidDataException("Max ready is missing " + name);
        if (Num("protocol") < 2) throw new InvalidDataException("Max sidecar protocol is too old");
        if (Str("objective") != _objective) throw new InvalidDataException("Max objective mismatch: " + Str("objective"));
        if (Bool("blueprint_only") != HasFlag("--blueprint-only")) throw new InvalidDataException("Max blueprint_only mismatch");
        if (Bool("force_search") != HasFlag("--force-search")) throw new InvalidDataException("Max force_search mismatch");
        if (Bool("midgame_dag_requested") != HasFlag("--midgame-dag")) throw new InvalidDataException("Max midgame_dag mismatch");
        if (Str("farmer_mode") != Option("--farmer-mode", "strict_eg16")) throw new InvalidDataException("Max farmer_mode mismatch: " + Str("farmer_mode"));
        if ((int)Math.Round(Num("endgame_cards")) != int.Parse(Option("--endgame-cards", "24"), CultureInfo.InvariantCulture))
            throw new InvalidDataException("Max endgame_cards mismatch");
        if (Math.Abs(Num("conf_landlord") - double.Parse(Option("--conf-landlord", "0.80"), CultureInfo.InvariantCulture)) > 1e-9)
            throw new InvalidDataException("Max conf_landlord mismatch");
        if (Math.Abs(Num("conf_farmer") - double.Parse(Option("--conf-farmer", "0.68"), CultureInfo.InvariantCulture)) > 1e-9)
            throw new InvalidDataException("Max conf_farmer mismatch");
        if ((int)Math.Round(Num("node_budget")) != 30000) throw new InvalidDataException("Max node_budget is not 30000");
        if (root.TryGetProperty("digests", out var dg) && dg.ValueKind == JsonValueKind.Object &&
            dg.TryGetProperty("doudizhu_rs.pyd", out var pyd) && pyd.ValueKind == JsonValueKind.String)
            _extensionDigest = pyd.GetString();
        return line;
    }

    private string? _extensionDigest;

    // Wait for the ready line. Must NOT be called while holding _life: the
    // background restart path uses it so Choose can fall back immediately.
    private static string WaitReady(Sidecar side, CancellationToken cancel)
    {
        long deadline = Environment.TickCount64 + ReadyTimeoutMs;
        while (true)
        {
            cancel.ThrowIfCancellationRequested();
            int left = (int)(deadline - Environment.TickCount64);
            if (left <= 0) throw new TimeoutException("HyperDou-Max sidecar ready timeout");
            if (!side.Lines.TryTake(out var line, Math.Min(left, 400), cancel))
            {
                if (side.Lines.IsCompleted) throw new IOException("Sidecar exited: " + side.ErrorTail());
                continue;
            }
            using var doc = JsonDocument.Parse(line);
            if (!doc.RootElement.TryGetProperty("ready", out var ready) || !ready.GetBoolean())
                throw new InvalidDataException(doc.RootElement.TryGetProperty("error", out var err) ? err.GetString() ?? "Max sidecar error" : line);
            side.Ready = true;
            return line;
        }
    }

    // Detach any dead/unready sidecar and launch a fresh one off-thread. Never
    // blocks the caller; concurrent requests immediately fall back to Net.
    private void BackgroundRestart()
    {
        Sidecar? stale = null;
        lock (_life)
        {
            if (_disposed || _starting) return;
            if (_sidecar is { Ready: true } healthy && !healthy.Process.HasExited) return;
            stale = _sidecar;
            _sidecar = null;
            _starting = true;
        }
        stale?.Kill();
        _ = Task.Run(() =>
        {
            Sidecar? side = null;
            try
            {
                side = Launch();
                lock (_life)
                {
                    if (_disposed)
                    {
                        side.Kill();
                        return;
                    }
                    _sidecar = side;
                }
                var readyLine = ValidateReady(WaitReady(side, CancellationToken.None));
                lock (_life)
                {
                    if (ReferenceEquals(_sidecar, side)) _readyInfo = readyLine;
                }
            }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or TimeoutException or InvalidDataException
                                           or System.ComponentModel.Win32Exception or JsonException or OperationCanceledException)
            {
                if (side != null)
                {
                    lock (_life)
                    {
                        if (ReferenceEquals(_sidecar, side)) _sidecar = null;
                    }
                    side.Kill();
                }
                if (Environment.GetEnvironmentVariable("MAX_DEBUG") == "1")
                    Console.Error.WriteLine($"[max] restart failed: {ex.GetType().Name}: {ex.Message}");
            }
            finally
            {
                lock (_life) _starting = false;
            }
        });
    }

    private static string? TakeLine(Sidecar side, int timeoutMs, CancellationToken cancel)
    {
        if (side.Lines.TryTake(out var line, Math.Clamp(timeoutMs, 1, 120_000), cancel)) return line;
        if (side.Lines.IsCompleted) throw new IOException("Sidecar exited: " + side.ErrorTail());
        return null;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            Sidecar? side;
            lock (_life)
            {
                _disposed = true;
                side = _sidecar;
                _sidecar = null;
            }
            side?.Kill();
            _net.Dispose();
        }
    }
}
