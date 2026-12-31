// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;
using static Endfield.CardGame.UiText;

namespace Endfield.CardGame.Core;

public sealed class Tracker
{
    private Observation? _previous;
    private readonly bool[] _passSeen = new bool[3];
    private long _lastFrame = -1;
    private TimeSpan? _mismatch;
    private TimeSpan? _conflict;
    private TimeSpan? _stuck;
    private int _resyncSerial;
    private bool _outside;
    public Deal? Game { get; private set; }
    // Set whenever an existing (usually full) record is replaced by a partial resync.
    public TrackerResync? Resync { get; private set; }
    public Position? Current => Game?.Current;
    public string? Warning { get; private set; }
    public bool Ready { get; private set; }
    public bool Outside => _outside;

    public void Reset()
    {
        Game = null;
        Array.Clear(_passSeen);
        _outside = false;
        Invalidate();
    }

    public void Invalidate()
    {
        Ready = false;
        Warning = null;
        _previous = null;
        _mismatch = null;
        _conflict = null;
        _stuck = null;
        _lastFrame = -1;
    }

    public void Revise(DealStart start, Turn[] events)
    {
        if (Game == null)
        {
            var revised = new Deal(start);
            if (events.Length > 0) revised.Revise(start, events);
            Game = revised;
        }
        else Game.Revise(start, events);
        Invalidate();
        _outside = false;
        Array.Clear(_passSeen);
        foreach (var turn in events) _passSeen[(int)turn.Seat] = turn.Cards.Empty;
    }

    public Position? Push(Observation o)
    {
        if (o.Frame <= _lastFrame) return Current;
        _lastFrame = o.Frame;
        var prev = _previous;
        _previous = o;
        if (prev != null && (o.Counts != prev.Counts || o.Hand != prev.Hand || o.Clock != prev.Clock ||
            o.Stage != prev.Stage || o.PlayVisible != prev.PlayVisible))
            _conflict = null;
        Ready = false;
        Warning = null;
        if (o.Stage != Stage.Playing)
        {
            if (o.Stage != Stage.Covered && (o.Stage != Stage.Lobby || o.Entry != Entry.None) &&
                prev?.Stage == o.Stage && Game != null)
            {
                _outside = true;
                if (o.Stage is Stage.Dealing or Stage.Bidding) Game = null;
            }
            return Current;
        }
        if (prev is not { Stage: Stage.Playing } || o.Time <= prev.Time || o.Time - prev.Time > TimeSpan.FromSeconds(1))
            return Current;
        if (o.Landlord == null || prev.Landlord != o.Landlord) return Current;

        // A stable initial deal is a stronger new-game signal than a scene change.
        if (o.Complete && prev.Complete && prev.Counts == o.Counts && prev.Bottom == o.Bottom && prev.Hand == o.Hand)
        {
            bool initial = DealStart.InitialCounts(o.Landlord.Value) == o.Counts;
            if (initial && (Game == null || _outside || Game.Current.Finished ||
                            Game.Current.Landlord != o.Landlord || Game.Current.Start.Bottom != o.Bottom))
            {
                try { Start(DealStart.New(o.Landlord.Value, o.Hand!.Value, o.Bottom!.Value), o); }
                catch (InvalidOperationException ex) { Warning = ex.Message; return Current; }
            }
            else if (!initial && Game == null && o.Clock.HasValue && o.Clock == prev.Clock)
                Join(o, prev);
        }
        if (Current is not { Finished: false } p || p.Landlord != o.Landlord || _outside) return Current;

        // Clear a pass latch only when that seat gets a new turn or the old label actually disappears.
        foreach (var seat in Enum.GetValues<Seat>())
            if (o.Clock == seat && prev.Clock == seat ||
                o.At(seat).Kind is DeskKind.Empty or DeskKind.Cards && prev.At(seat).Kind == o.At(seat).Kind)
                _passSeen[(int)seat] = false;

        if (o.Counts != prev.Counts || o.Counts is { Self: < 0 } or { Left: < 0 } or { Right: < 0 } ||
            o.Hand == null || prev.Hand != o.Hand)
        {
            // A readable frame matching the tracked counts means the table agrees
            // again; only a mismatch that keeps disagreeing should count as stuck.
            if (o.Counts == p.Counts && o.Hand == p.Hand) _stuck = null;
            return Current;
        }
        if (o.Bottom != null && p.Start.Bottom != o.Bottom)
        {
            Warning = Tr("底牌与本局不符", "Bonus cards do not match this game");
            return Current;
        }

        // Only commit a play after the correct seat lost exactly this multiset
        // (or this count for an opponent). Never charge from an input attempt.
        var active = p.Active;
        var desk = o.At(active);
        bool stable = desk.Kind == prev.At(active).Kind && desk.Cards == prev.At(active).Cards;
        var delta = p.Counts.Get(active) - o.Counts.Get(active);
        bool sameHand = o.Hand == p.Hand;
        if (delta > 0 && stable && desk.Kind == DeskKind.Cards && desk.Cards.Count == delta
            && (active != Seat.Self ? sameHand : p.Hand.Contains(desk.Cards) && p.Hand - desk.Cards == o.Hand))
        {
            Commit(active, desk.Cards, o, Evidence.Vision);
            if (Warning == null) return Current;
        }

        if (o.Counts == p.Counts && sameHand && !p.ToBeat.Empty && o.Clock != active)
        {
            if (stable && desk.Kind == DeskKind.Pass && !_passSeen[(int)active])
            {
                Commit(active, default, o, Evidence.Vision);
                return Current;
            }
            // Missing pass animations can be recovered only from an unambiguous
            // next clock plus unchanged counts. A pass can never start a trick.
            if (o.Clock == prev.Clock && (o.Clock == active.Next() ||
                o.Clock == active.Previous() && p.Passes == 0 && p.Leader == o.Clock))
            {
                Commit(active, default, o, Evidence.Rotation);
                return Current;
            }
        }

        bool off = o.Counts != p.Counts || !sameHand || (o.Clock.HasValue && o.Clock != active && o.Clock == prev.Clock);
        bool badTarget = o.Clock == Seat.Self && o.PlayVisible && !MatchesTarget(p,o);
        if (off || badTarget)
        {
            _mismatch ??= o.Time;
            _stuck ??= o.Time;
            // A resync must follow a stable conflicting view: a single unreadable-hand
            // gap must not let an old mismatch timer fire on the first readable frame.
            bool resyncable = o.Complete && prev.Complete && o.Counts == prev.Counts && o.Hand == prev.Hand &&
                o.Clock == prev.Clock && o.Clock == Seat.Self && o.PlayVisible && prev.PlayVisible &&
                o.Bottom == prev.Bottom && p.Hand.Contains(o.Hand.Value) &&
                o.Counts.Left <= p.Counts.Left && o.Counts.Right <= p.Counts.Right &&
                o.Counts is { Self: > 0, Left: > 0, Right: > 0 };
            _conflict = resyncable ? (_conflict ?? o.Time) : null;
            if (o.Time - _mismatch > TimeSpan.FromMilliseconds(630))
            {
                // A long animation may cover the desk after the hand has settled.
                // Only our own hand gives exact ranks independently of the desk.
                if (active == Seat.Self && delta >= 2 && p.Hand.Contains(o.Hand.Value) &&
                    o.Counts.Left == p.Counts.Left && o.Counts.Right == p.Counts.Right)
                {
                    var played = p.Hand - o.Hand.Value;
                    bool Consistent(Observation frame) => frame.Complete && frame.Confidence >= .64 &&
                        frame.Bottom == p.Start.Bottom && !frame.PlayVisible && frame.Clock != Seat.Self &&
                        frame.At(Seat.Self) is { Kind: not DeskKind.Pass } seen &&
                        seen.Cards.Count < delta && played.Contains(seen.Cards);
                    if (played.Count == delta && Consistent(prev) && Consistent(o) &&
                        Rules.Parse(played).Any(m => m.MayAnimate))
                    {
                        Commit(active,played,o,Evidence.HandDelta);
                        return Current;
                    }
                }
                Warning = delta > 0 && desk.Cards.Count != delta
                    ? (English ? $"{active.Label()} played {delta} cards. Could not read all ranks." : $"{active.Label()}少了 {delta} 张，桌面牌未读全")
                    : Tr("正在重新核对余数与待压牌", "Rechecking counts and previous play");
                if (o.Complete && prev.Complete && o.Clock == prev.Clock && o.Clock != null &&
                    o.Bottom == prev.Bottom && p.Hand.Contains(o.Hand.Value) &&
                    o.Counts.Left <= p.Counts.Left && o.Counts.Right <= p.Counts.Right &&
                    o.Counts is { Self: > 0, Left: > 0, Right: > 0 })
                {
                    if (RecoverRotation(p,o,prev)) Warning = null;
                    else if (_conflict is { } since && o.Time - since > TimeSpan.FromMilliseconds(940))
                        Join(o,prev);
                }
                // A misread desk or overflow can keep the tracker stuck while the
                // clock moves on (so the stable-conflict gate never fires). After a
                // sustained mismatch, accept a stable readable own turn even if the
                // old full record can no longer be reconciled.
                bool desksSame = true;
                for (int i = 0; i < 3; i++)
                    if (o.Desks[i].Kind != prev.Desks[i].Kind || o.Desks[i].Cards != prev.Desks[i].Cards) desksSame = false;
                if (desksSame && _stuck is { } stuck && o.Time - stuck > TimeSpan.FromMilliseconds(1500) &&
                    o.Stage == Stage.Playing && o.Clock == Seat.Self && prev.Clock == Seat.Self &&
                    o.PlayVisible && prev.PlayVisible &&
                    o.Counts == prev.Counts && o.Hand == prev.Hand && o.Selected == prev.Selected &&
                    o.Pass == prev.Pass && o.Hand is { } stuckHand && stuckHand.Count == o.Counts.Self &&
                    p.Hand.Contains(stuckHand) && o.Counts is { Self: > 0, Left: > 0, Right: > 0 } &&
                    o.Counts.Left <= p.Counts.Left && o.Counts.Right <= p.Counts.Right)
                    Join(o, prev, requireStable: false);
            }
            return Current;
        }
        _mismatch = null;
        _conflict = null;
        _stuck = null;
        Ready = o.Clock == Seat.Self && prev.Clock == Seat.Self && o.PlayVisible && prev.PlayVisible &&
                o.Complete && prev.Complete && o.Bottom == p.Start.Bottom && prev.Bottom == p.Start.Bottom &&
                o.Selected == prev.Selected && o.Pass == prev.Pass && o.PlayLit == prev.PlayLit &&
                MatchesTarget(p, o) && MatchesTarget(p, prev);
        return Current;
    }

    public static bool MatchesTarget(Position p, Observation o)
    {
        if (p.Leader is { } leader)
        {
            var last = o.At(leader);
            if (last.Kind != DeskKind.Cards || last.Cards.Empty || last.Confidence < .58) return false;
            if (last.Cards != p.ToBeat)
            {
                // A later partial corner reading must not turn an already
                // confirmed pair into a single. Require the exact ledger turn
                // and unchanged player, hand, counts and bottom cards.
                if (!p.ToBeat.Contains(last.Cards) || p.Active != Seat.Self || o.Clock != Seat.Self ||
                    o.Hand != p.Hand || o.Counts != p.Counts || o.Landlord != p.Landlord ||
                    o.Bottom != p.Start.Bottom || p.History.Length <= p.Passes) return false;
                var turn = p.History[^(p.Passes + 1)];
                if (turn.Seat != leader || turn.Cards != p.ToBeat || turn.Remaining != o.Counts.Get(leader)) return false;
            }
            if (p.Passes == 1 && o.At(leader.Next()).Kind != DeskKind.Pass) return false;
            return o.Pass != PassButton.Absent;
        }
        return o.Pass == PassButton.Absent && o.At(Seat.Left).Kind == DeskKind.Empty && o.At(Seat.Right).Kind == DeskKind.Empty;
    }

    private void Start(DealStart start, Observation o)
    {
        Game = new Deal(start);
        _outside = false;
        _mismatch = null;
        _conflict = null;
        _stuck = null;
        for (int i = 0; i < 3; ++i) _passSeen[i] = o.Desks[i].Kind == DeskKind.Pass;
    }

    // A missed pass can leave two exposed actions between stable frames.
    // Validate the whole sequence against the clock and all counts before committing.
    private bool RecoverRotation(Position p, Observation o, Observation prev)
    {
        var seat = p.Active;
        var moves = new List<(Seat Seat,Cards Cards)>();
        while (seat != o.Clock && moves.Count < 2)
        {
            var desk = o.At(seat);
            if (!desk.HasMove || desk.Kind != prev.At(seat).Kind || desk.Cards != prev.At(seat).Cards ||
                desk.Cards.Count != p.Counts.Get(seat) - o.Counts.Get(seat)) return false;
            moves.Add((seat,desk.Cards));
            seat = seat.Next();
        }
        if (moves.Count == 0) return false;
        try
        {
            var probe = new Deal(p.Start);
            foreach (var t in p.History) probe.Commit(t.Seat,t.Cards,t.Time,t.Source,t.Frame);
            foreach (var m in moves) probe.Commit(m.Seat,m.Cards,o.Time,Evidence.Rotation,o.Frame);
            if (probe.Current.Counts != o.Counts || probe.Current.Hand != o.Hand ||
                o.Clock == Seat.Self && !MatchesTarget(probe.Current,o)) return false;
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException) { return false; }
        foreach (var m in moves) Commit(m.Seat,m.Cards,o,Evidence.Rotation);
        return true;
    }

    private void Join(Observation o, Observation prev, bool requireStable = true)
    {
        if (o.Clock is not { } active) return;
        Play? target = null;
        int passes = 0;
        foreach (var seat in new[] { active.Previous(), active.Next() })
        {
            var d = o.At(seat);
            if (d.Kind == DeskKind.Unclear) return;
            if (requireStable && (prev.At(seat).Kind != d.Kind || prev.At(seat).Cards != d.Cards)) return;
            if (d.Kind == DeskKind.Pass) passes++;
            else if (d.Kind == DeskKind.Cards)
            {
                target = new(seat, d.Cards.Tokens());
                break;
            }
            else break;
        }
        if (target == null && active == Seat.Self && o.Pass != PassButton.Absent) return;
        try
        {
            var prior = Game?.Current;
            if ((o.Landlord ?? prior?.Landlord) is not { } landlord ||
                (o.Bottom ?? prior?.Start.Bottom) is not { } bottom || o.Hand is not { } hand) return;
            var start = new DealStart(landlord, hand, bottom, o.Counts, active, target, false,
                target == null ? 0 : passes, Carry(prior, target, o.Counts));
            if (Game != null)
            {
                // A partial row can itself look like a legal straight. Never
                // resync to it if the missing play is the only count change.
                var before = Game.Current;
                if (before.Active == active && before.Counts == o.Counts && before.Hand == o.Hand) return;
                if (target != null && before.Active == target.Seat &&
                    before.Counts.Total() - o.Counts.Total() == before.Counts.Get(target.Seat) - o.Counts.Get(target.Seat) &&
                    before.Counts.Total() - o.Counts.Total() != target.Cards.Length) return;
                var sample = new Deal(start).Current;
                if (!MatchesTarget(sample,o) || requireStable && !MatchesTarget(sample,prev) ||
                    o.Pass != prev.Pass || o.Selected != prev.Selected || o.Confidence < .64) return;
                if (o.Pass == PassButton.NoMove && sample.Legal().Length > 1) return;
            }
            var old = Game?.Current;
            Start(start,o);
            if (old != null)
                Resync = new(++_resyncSerial, old.Full, old.History.Length, old.Counts.Total(), o.Counts.Total(), target == null ? "" : string.Join(" ", target.Cards));
            Warning = null;
        }
        catch (InvalidOperationException ex) { Warning = ex.Message; }
    }

    // PLAN_PARTIAL_CARRY.md: salvage the old deal's recorded cumulative stats
    // (including what an earlier partial deal already carried) for the new
    // partial start. The table target is counted exactly once: HyperDouPolicy's
    // Trace.RestoreTarget adds it to the played counts, so when the old record's
    // latest play is exactly that target it is removed from the carried totals.
    // The encoded totals of the old record are Carried + (its own table target
    // when partial) + History, so a chained re-anchor restores the old target
    // before removing the new one.
    internal static CarriedStats? Carry(Position? prior, Play? target, CardCounts? nextCounts = null)
    {
        if (prior == null && target == null) return null;
        Play? oldTarget = null;
        if (prior is { Full: false, Start.Target: { Seat: not Seat.Self } first }) oldTarget = first;
        if (prior != null && prior.Start.Carried == null && prior.History.Length == 0 && oldTarget == null && target == null) return null;
        var played = new Cards[3];
        var bombs = new int[3];
        int turns = 0;
        if (prior?.Start.Carried is { } earlier)
        {
            for (int i = 0; i < 3; i++)
            {
                played[i] = earlier.Played((Seat)i);
                bombs[i] = earlier.Bombs((Seat)i);
            }
            turns = earlier.Turns;
        }
        Cards oldTargetCards = default;
        if (oldTarget != null)
        {
            oldTargetCards = Cards.Parse(string.Join(" ", oldTarget.Cards));
            played[(int)oldTarget.Seat] = Cards.AddClamped(played[(int)oldTarget.Seat], oldTargetCards);
            // Its bomb and turn were already counted when it was first carried.
        }
        if (prior != null)
            foreach (var t in prior.History)
            {
                played[(int)t.Seat] = Cards.AddClamped(played[(int)t.Seat], t.Cards);
                if (IsBomb(t.Cards)) bombs[(int)t.Seat]++;
                turns++;
            }
        if (target != null && target.Seat != Seat.Self)
        {
            var cards = Cards.Parse(string.Join(" ", target.Cards));
            Turn? last = null;
            if (prior != null)
                for (int i = prior.History.Length - 1; i >= 0; i--)
                    if (!prior.History[i].Cards.Empty) { last = prior.History[i]; break; }
            Seat? latestSeat = last?.Seat ?? oldTarget?.Seat;
            Cards latestCards = last?.Cards ?? oldTargetCards;
            // Same seat and same cards is not enough when that seat has played
            // again since the record was taken (then the desk target is a new play).
            bool playedAgain = nextCounts is { } nc && latestSeat is { } ls && prior != null && nc.Get(ls) < prior.Counts.Get(ls);
            bool recorded = latestSeat == target.Seat && latestCards == cards && !playedAgain &&
                played[(int)target.Seat].Contains(cards);
            // Same seat, changed cards and an unchanged count is a corrected
            // misread of the record's latest play: swap the recorded cards for
            // the desk ones (RestoreTarget adds the latter) and keep the turn.
            bool corrected = !recorded && prior != null && nextCounts is { } sc && latestSeat == target.Seat &&
                latestCards != cards && sc.Get(target.Seat) == prior.Counts.Get(target.Seat);
            if (recorded)
                played[(int)target.Seat] -= cards;
            else if (corrected)
            {
                int seat = (int)target.Seat;
                if (!latestCards.Empty && played[seat].Contains(latestCards)) played[seat] -= latestCards;
                if (!latestCards.Empty && IsBomb(latestCards)) bombs[seat] = Math.Max(0, bombs[seat] - 1);
                if (IsBomb(cards)) bombs[seat]++;
            }
            else
            {
                // A different seat, or the same seat with a count drop, means the
                // desk target is a play the old record missed: RestoreTarget adds
                // its cards, and its turn/bomb are counted here.
                turns++;
                if (IsBomb(cards)) bombs[(int)target.Seat]++;
            }
        }
        return new CarriedStats(played[0], played[1], played[2], bombs[0], bombs[1], bombs[2], turns);
    }

    private static bool IsBomb(Cards cards) =>
        cards.Count == 4 && Enumerable.Range(0, 13).Any(r => cards[r] == 4) ||
        cards.Count == 2 && cards[13] == 1 && cards[14] == 1;

    private void Commit(Seat active, Cards cards, Observation o, Evidence source)
    {
        try
        {
            Game!.Commit(active, cards, o.Time, source, o.Frame);
            _passSeen[(int)active] = cards.Empty;
            _mismatch = null;
            _conflict = null;
            _stuck = null;
        }
        catch (InvalidOperationException ex) { Warning = ex.Message; }
    }
}

public sealed record TrackerResync(int Serial, bool PreviousFull, int PreviousTurns, int PreviousTotal, int NewTotal, string Target);
