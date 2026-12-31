// SPDX-License-Identifier: AGPL-3.0-only
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Endfield.CardGame.Core;

namespace ReplayCheck;

public sealed class DecisionRecord
{
    public int Turn { get; set; }
    [JsonPropertyName("seat")]
    public int SeatIndex { get; set; }
    public string Role { get; set; } = "";
    public string Engine { get; set; } = "";
    public string Shortcut { get; set; } = "";
    public double Ms { get; set; }
    public int LegalCountHost { get; set; }
    public bool FinishAvailable { get; set; }
    public bool FinishTaken { get; set; }
    public string? FinishSource { get; set; }
    public int[] FinalMove { get; set; } = [];
    public string? RequestedPolicy { get; set; }
    public string? ActualPolicy { get; set; }
    public string? Gate { get; set; }
    public string? FallbackReason { get; set; }
    public bool RequestSent { get; set; }
    public int? ProcessGeneration { get; set; }
    public int? BudgetMs { get; set; }
    public int? RequestCapMs { get; set; }
    public string? Source { get; set; }
    public bool? SearchAttempted { get; set; }
    public bool? EgTried { get; set; }
    public bool? DagTried { get; set; }
    public bool? EgOverride { get; set; }
    public bool? DagOverride { get; set; }
    public bool? EgUnknown { get; set; }
    public bool? FinishPython { get; set; }
    public int? LegalCountEffective { get; set; }
    public int[]? BpMove { get; set; }
    public double? BpTopP { get; set; }
    public string? Note { get; set; }
    public string? LeaderRole { get; set; }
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

    public static DecisionRecord From(int turn, int seat, Position pos, Move[] legal, Move selected, double ms, bool unique,
        ILocalPolicy engine, DecisionTrace? trace)
    {
        bool finishAvailable = false;
        foreach (var m in legal)
            if (!m.Cards.Empty && m.Cards == pos.Hand) { finishAvailable = true; break; }
        bool finishTaken = !selected.Cards.Empty && selected.Cards == pos.Hand;
        int[] finalMove = selected.Cards.Ranks(descending: true).ToArray();
        var rec = new DecisionRecord
        {
            Turn = turn,
            SeatIndex = seat,
            Role = pos.Landlord == Endfield.CardGame.Cloud.Seat.Self ? "landlord" : "farmer",
            Engine = engine.Name,
            Shortcut = unique ? "unique_host" : "",
            Ms = ms,
            LegalCountHost = legal.Length,
            FinishAvailable = finishAvailable,
            FinishTaken = finishTaken,
            FinalMove = finalMove,
            LeaderRole = pos.Target.Length == 0 || pos.Leader == null ? "lead"
                : pos.Leader == pos.Landlord ? "landlord" : "partner",
        };
        if (unique)
        {
            rec.ActualPolicy = "shortcut";
            rec.Source = "unique_host";
            rec.FinishSource = finishTaken ? "unique_host" : null;
            return rec;
        }
        if (trace == null)
        {
            rec.RequestedPolicy = "policy";
            rec.ActualPolicy = engine.Name;
            rec.Source = "native";
            return rec;
        }
        rec.RequestedPolicy = trace.RequestedPolicy;
        rec.ActualPolicy = trace.ActualPolicy;
        rec.Gate = trace.Gate;
        rec.FallbackReason = trace.FallbackReason;
        rec.RequestSent = trace.RequestSent;
        rec.ProcessGeneration = trace.ProcessGeneration;
        rec.BudgetMs = trace.BudgetMs;
        rec.RequestCapMs = trace.RequestCapMs;
        rec.Source = trace.Source;
        rec.SearchAttempted = trace.SearchAttempted;
        rec.EgTried = trace.EgTried;
        rec.DagTried = trace.DagTried;
        rec.EgOverride = trace.EgOverride;
        rec.DagOverride = trace.DagOverride;
        rec.EgUnknown = trace.EgUnknown;
        rec.FinishPython = trace.FinishPython;
        rec.LegalCountEffective = trace.LegalCountEffective;
        rec.BpMove = trace.BpMove;
        rec.BpTopP = trace.BpTopP;
        rec.Note = trace.Note;
        rec.PaTriggered = trace.PaTriggered;
        rec.PaApplied = trace.PaApplied;
        rec.PaReason = trace.PaReason;
        rec.PaWorlds = trace.PaWorlds;
        rec.PaPassWins = trace.PaPassWins;
        rec.PaAltWins = trace.PaAltWins;
        rec.PaBudgetMs = trace.PaBudgetMs;
        rec.PaMs = trace.PaMs;
        rec.PaBaseMove = trace.PaBaseMove;
        rec.PaAltMove = trace.PaAltMove;
        if (finishTaken)
            rec.FinishSource = trace.Source switch
            {
                "finish_host" => "host-shortcut",
                "finish_python" => "sidecar-shortcut",
                "unique_effective" => "sidecar-unique",
                _ => null
            };
        return rec;
    }
}

public sealed class GameRecord
{
    public int Variant { get; set; }
    public int[] CandidateSeats { get; set; } = [];
    public bool CandidateWon { get; set; }
    public bool LandlordWon { get; set; }
    public int Bombs { get; set; }
    public int Mult { get; set; }
    public int UnitScore { get; set; }
    public int? SeatScore { get; set; }
    public int ControlledScore { get; set; }
    public int Turns { get; set; }
    public int[][] Actions { get; set; } = [];
    public DecisionRecord[] CandidateDecisions { get; set; } = [];
}

public sealed class DealRecord
{
    public string Type { get; set; } = "deal";
    public int Seed { get; set; }
    public int Deal { get; set; }
    public int[] Deck { get; set; } = [];
    public int[] Bottom { get; set; } = [];
    public int[][] Hands { get; set; } = [];
    public int Td { get; set; }
    public double Yd { get; set; }
    public GameRecord[] Games { get; set; } = [];
}

public sealed class JsonlWriter : IDisposable
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false,
        NumberHandling = JsonNumberHandling.AllowNamedFloatingPointLiterals,
    };

    private readonly StreamWriter _writer;

    public string Path { get; }

    public JsonlWriter(string path)
    {
        Path = System.IO.Path.GetFullPath(path);
        var dir = System.IO.Path.GetDirectoryName(Path);
        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
        _writer = new StreamWriter(Path, false, new UTF8Encoding(false));
    }

    public void Write(object value) => _writer.WriteLine(JsonSerializer.Serialize(value, Options));

    public void Flush() => _writer.Flush();

    public void Dispose() => _writer.Dispose();
}
