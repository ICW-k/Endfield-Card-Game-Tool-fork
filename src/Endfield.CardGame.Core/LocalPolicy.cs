// SPDX-License-Identifier: AGPL-3.0-only
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using Endfield.CardGame.Cloud;
using static Endfield.CardGame.UiText;

namespace Endfield.CardGame.Core;

public interface ILocalPolicy : IDisposable
{
    string Name { get; }
    Move Choose(Position p, Move[] moves, CancellationToken cancel, TimeSpan? budget = null);
}

// Structured per-decision record used by the offline arena (JSONL / attribution).
// Counters stay in the integer stats; anything that is not an integer counter lives here.
public sealed class DecisionTrace
{
    public string? Gate { get; set; }
    public string? RequestedPolicy { get; set; }
    public string? ActualPolicy { get; set; }
    public string? FallbackReason { get; set; }
    public bool RequestSent { get; set; }
    public int ProcessGeneration { get; set; }
    public int? BudgetMs { get; set; }
    public int? RequestCapMs { get; set; }
    public double? ElapsedMs { get; set; }
    public string? Source { get; set; }
    public int? LegalCountEffective { get; set; }
    public bool? FinishPython { get; set; }
    public bool? EgUnknown { get; set; }
    public bool SearchAttempted { get; set; }
    public bool EgTried { get; set; }
    public bool DagTried { get; set; }
    public bool EgOverride { get; set; }
    public bool DagOverride { get; set; }
    public int[]? BpMove { get; set; }
    public double? BpTopP { get; set; }
    public string? Note { get; set; }
    // Partner-aware rollout guard (PLAN_WEAK_PARTNER.md v2).
    public bool? PaTriggered { get; set; }
    public bool? PaApplied { get; set; }
    public string? PaReason { get; set; }
    public int? PaWorlds { get; set; }
    public int? PaPassWins { get; set; }
    public int? PaAltWins { get; set; }
    public int? PaBudgetMs { get; set; }
    public double? PaMs { get; set; }
    public int[]? PaBaseMove { get; set; }
    public int[]? PaAltMove { get; set; }
    // Known partner hand experiments (PLAN_ASSIST_KNOWN_PHASE2.md §2.4).
    public bool KnownMode { get; set; }
    public bool KnownInput { get; set; }
    public bool KnownUsed { get; set; }
    public string? KnownSkip { get; set; }
    public bool? SidecarKnownWorld { get; set; }
    public bool? SidecarKnownWorldUsed { get; set; }
    public string? SidecarKnownSkip { get; set; }
    public int[]? PriorMove { get; set; }
    public int? SearchWorlds { get; set; }
    public int? SearchCandidates { get; set; }
    public bool? SearchFallback { get; set; }
    public bool? Overridden { get; set; }

    public DecisionTrace Clone() => (DecisionTrace)MemberwiseClone();
}

public interface ITraceablePolicy : ILocalPolicy
{
    DecisionTrace? LastTrace { get; }
}

// Engine whose identity is verified after the sidecar ready handshake (objective,
// flags, farmer mode, node budget, thread counts, file digests...).
public interface IVerifiedPolicy : ILocalPolicy
{
    string Identity { get; }
    string? ReadyInfoJson { get; }
}

internal static class Inference
{
    public static InferenceSession Open(string path, int threads = 2)
    {
        using var options = new SessionOptions { IntraOpNumThreads = threads, InterOpNumThreads = 1 };
        options.AddSessionConfigEntry("session.intra_op.allow_spinning", "0");
        return new InferenceSession(path, options);
    }

    public static float[] Run(InferenceSession model, params NamedOnnxValue[] inputs)
    {
        using var results = model.Run(inputs);
        var scores = results.Single().AsTensor<float>().ToArray();
        if (scores.Any(x => !float.IsFinite(x))) throw new InvalidDataException(Tr("模型评分无效。", "Invalid model scores."));
        return scores;
    }

    public static NamedOnnxValue Tensor<T>(string name, T[] data, params int[] shape) =>
        NamedOnnxValue.CreateFromTensor(name, new DenseTensor<T>(data, shape));
}

// Reference policy for conversion checks and matched-deal evaluation.
// Folder layout: <folder>/<variant>/<seat>.onnx, or flat <folder>/<seat>.onnx for old builds.
public sealed class DouZeroPolicy : ILocalPolicy
{
    private readonly Dictionary<string, InferenceSession> _models = [];
    private readonly string _folder;
    private readonly string _variant;
    private readonly int _threads;

    public string Name { get; }

    public DouZeroPolicy(string folder, string variant = "douzero_WP", string? name = null, int threads = 2)
    {
        _folder = folder;
        _variant = variant;
        _threads = threads;
        Name = name ?? (variant.Contains("ADP", StringComparison.OrdinalIgnoreCase) ? "DouZero-ADP" : "DouZero-WP");
    }

    public static string Model(Seat landlord) => landlord switch
    {
        Seat.Self => "landlord", Seat.Left => "landlord_up", _ => "landlord_down"
    };

    private string Resolve(string role)
    {
        var nested = Path.Combine(_folder, _variant, role + ".onnx");
        return File.Exists(nested) ? nested : Path.Combine(_folder, role + ".onnx");
    }

    public bool Available => File.Exists(Resolve("landlord")) && File.Exists(Resolve("landlord_up")) &&
                             File.Exists(Resolve("landlord_down"));

    public static (float[] X, float[] Z) Encode(Position p, Move[] moves)
    {
        var cards = new Cards[3];
        var last = new Cards[3];
        int bombs = 0;
        foreach (var t in p.History)
        {
            cards[(int)t.Seat] += t.Cards;
            last[(int)t.Seat] = t.Cards;
            if (t.Cards.Count == 4 && t.Cards[t.Cards.Highest] == 4 ||
                t.Cards.Count == 2 && t.Cards[Cards.Small] + t.Cards[Cards.Big] == 2) bombs++;
        }

        var stride = p.Landlord == Seat.Self ? 373 : 484;
        var x = new float[stride * moves.Length];
        var z = new float[810 * moves.Length];
        int index = 0;
        void WriteCount(Seat seat, int slots)
        {
            x[index + p.Counts.Get(seat) - 1] = 1;
            index += slots;
        }
        void Write(Cards set)
        {
            WriteCards(x, index, set);
            index += 54;
        }

        Write(p.Hand);
        Write(p.Outside ?? throw new InvalidOperationException(Tr("历史不完整，无法还原模型输入。", "Cannot reconstruct the model input from partial history.")));
        if (p.Landlord == Seat.Self)
        {
            Write(p.ToBeat);
            Write(cards[(int)Seat.Right]);
            Write(cards[(int)Seat.Left]);
            WriteCount(Seat.Right, 17);
            WriteCount(Seat.Left, 17);
        }
        else
        {
            var partner = p.Landlord == Seat.Left ? Seat.Right : Seat.Left;
            Write(cards[(int)p.Landlord]);
            Write(cards[(int)partner]);
            Write(p.ToBeat);
            Write(last[(int)p.Landlord]);
            Write(last[(int)partner]);
            WriteCount(p.Landlord, 20);
            WriteCount(partner, 17);
        }
        x[index + bombs] = 1;
        for (int i = 0; i < Math.Min(15, p.History.Length); i++)
            WriteCards(z, (14 - i) * 54, p.History[^(i + 1)].Cards);
        for (int i = 0; i < moves.Length; i++)
        {
            if (i > 0)
            {
                Array.Copy(z, 0, z, i * 810, 810);
                Array.Copy(x, 0, x, i * stride, stride - 54);
            }
            WriteCards(x, (i + 1) * stride - 54, moves[i].Cards);
        }
        return (x, z);
    }

    private static void WriteCards(float[] dest, int offset, Cards set)
    {
        for (int r = 0; r < 15; ++r)
            Array.Fill(dest, 1f, offset + Math.Min(4 * r, 53), set[r]);
    }

    private InferenceSession Load(string role)
    {
        if (!_models.TryGetValue(role, out var model))
            _models[role] = model = Inference.Open(Resolve(role), _threads);
        return model;
    }

    // Raw Q values per legal move (one network call); higher is better.
    public float[] Scores(Position p, Move[] moves, CancellationToken cancel)
    {
        cancel.ThrowIfCancellationRequested();
        if (moves.Length == 0) return [];
        var model = Load(Model(p.Landlord));
        var (x, z) = Encode(p, moves);
        var scores = Inference.Run(model,
            Inference.Tensor("x", x, moves.Length, x.Length / moves.Length),
            Inference.Tensor("z", z, moves.Length, 5, 162));
        cancel.ThrowIfCancellationRequested();
        return scores;
    }

    // Ensure all three seat networks are ready (mainly for timed search workers).
    public void Preload()
    {
        foreach (var role in new[] { "landlord", "landlord_up", "landlord_down" }) Load(role);
    }

    public Move Choose(Position p, Move[] moves, CancellationToken cancel, TimeSpan? budget = null)
    {
        var scores = Scores(p, moves, cancel);
        return moves[Array.IndexOf(scores, scores.Max())];
    }

    public void Dispose()
    {
        foreach (var model in _models.Values) model.Dispose();
        _models.Clear();
    }
}
