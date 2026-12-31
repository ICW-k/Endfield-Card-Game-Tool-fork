// SPDX-License-Identifier: AGPL-3.0-only
using System.Text.Json;
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using static Endfield.CardGame.Core.Cards;

namespace Endfield.CardGame.Tests;

// Offline regression for the weak-partner hint on the real 26 farmer games
// logged in %LOCALAPPDATA%/Dr-hydra/EndfieldCardGame/session-*.jsonl.
// bench/assist/watch_offline.py rebuilds the fixture from those logs; this
// test replays every turn through the real Deal/Rules and PartnerWatch code.
// The fixture is optional (skipped when the workspace bench folder is absent).
public class PartnerWatchReplayTests
{
    [Fact]
    public void RealFarmerGamesReplayThroughPartnerWatch()
    {
        var fixture = FindFixture();
        if (fixture == null) return;
        using var doc = JsonDocument.Parse(File.ReadAllText(fixture));
        var games = doc.RootElement.GetProperty("games").EnumerateArray().ToList();
        Assert.Equal(26, games.Count);
        int triggeredGames = 0, totalEvents = 0;
        foreach (var g in games)
        {
            var id = g.GetProperty("id").GetString();
            var landlord = Enum.Parse<Seat>(g.GetProperty("landlord").GetString()!);
            var deal = new Deal(DealStart.New(landlord, Parse(g.GetProperty("hand").GetString()!),
                Parse(g.GetProperty("bottom").GetString()!)));
            int firstTrigger = 0;
            foreach (var t in g.GetProperty("turns").EnumerateArray())
            {
                var seat = Enum.Parse<Seat>(t.GetProperty("seat").GetString()!);
                var cards = Parse(t.GetProperty("cards").GetString()!);
                deal.Commit(seat, cards, TimeSpan.Zero, Evidence.Vision);
                var watch = PartnerWatch.Evaluate(deal.Current);
                if (firstTrigger == 0 && watch.Triggered) firstTrigger = deal.Current.History.Length;
            }
            var final = PartnerWatch.Evaluate(deal.Current);
            var exp = g.GetProperty("expected");
            Assert.True(exp.GetProperty("count").GetInt32() == final.Count,
                $"{id}: count {final.Count} != {exp.GetProperty("count").GetInt32()}");
            Assert.True(exp.GetProperty("triggered").GetBoolean() == final.Triggered,
                $"{id}: triggered {final.Triggered} != {exp.GetProperty("triggered").GetBoolean()}");
            int expectedFirst = exp.GetProperty("firstTurn").ValueKind == JsonValueKind.Number
                ? exp.GetProperty("firstTurn").GetInt32() : 0;
            Assert.True(expectedFirst == firstTrigger, $"{id}: first trigger {firstTrigger} != {expectedFirst}");
            var expectedTurns = exp.GetProperty("eventTurns").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            Assert.Equal(expectedTurns, final.Events.Select(e => e.TurnNumber).ToArray());
            if (final.Triggered) triggeredGames++;
            totalEvents += final.Count;
        }
        Assert.Equal(7, triggeredGames);
        Assert.Equal(14, totalEvents);
    }

    private static string? FindFixture()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        for (int i = 0; i < 12 && dir != null; i++, dir = dir.Parent)
        {
            var candidate = Path.Combine(dir.FullName, "bench", "assist", "farmer26_watch.json");
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }
}
