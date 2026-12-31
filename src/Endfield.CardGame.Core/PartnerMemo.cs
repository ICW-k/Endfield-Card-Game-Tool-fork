// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;
using static Endfield.CardGame.UiText;

namespace Endfield.CardGame.Core;

public enum MemoMode { Unknown, Min, Exact }
public enum MemoFrom { User, Bound, Opp, Hand }
public enum MemoAction { Inc, Dec, Toggle }

public sealed record MemoCellView(
    int Rank, int Total,
    MemoMode PartnerMode, int PartnerVal, MemoFrom PartnerFrom,
    MemoMode LandlordMode, int LandlordVal, MemoFrom LandlordFrom,
    string? Conflict, int? PartnerUpper, int? LandlordUpper)
{
    public bool PartnerLocked => Conflict == null && PartnerMode == MemoMode.Exact && PartnerFrom is MemoFrom.Bound or MemoFrom.Opp or MemoFrom.Hand;
    public bool LandlordLocked => Conflict == null && LandlordMode == MemoMode.Exact && LandlordFrom is MemoFrom.Bound or MemoFrom.Opp or MemoFrom.Hand;
}

public sealed record MemoView(MemoCellView[] Rows, string? Conflict, int PartnerKnown, int PartnerRemaining, int LandlordRemaining)
{
    public IEnumerable<int> AvailableQuickRanks
    {
        get
        {
            // Top ranks only, down to 9: keeps the quick row on one line.
            for (int r = 14; r >= 6; r--)
                if (Rows.Any(x => x.Rank == r && x.Total > 0)) yield return r;
        }
    }
}

// User-entered knowledge about how the unplayed pool splits between the partner
// and the landlord. "At least" and "exactly" are supported per rank; the opposite
// side is derived from the known remaining total. Purely advisory: it never
// changes the automatic engine.
public sealed class PartnerMemo
{
    private sealed class Cell
    {
        public MemoMode Mode;
        public int Val;
    }

    private readonly Cell?[] _partner = new Cell?[15];
    private readonly Cell?[] _landlord = new Cell?[15];
    private Guid _dealId;
    private DealStart? _start;
    private int _turns;
    private int? _bound;
    private bool _boundNeedsTop;
    private string? _stale;
    private MemoView? _last;

    public int? MaxBound => _bound;
    public bool HasData => _bound != null || _partner.Any(c => c != null) || _landlord.Any(c => c != null);

    private static string RankName(int r) => Cards.Label(r);

    public void ClearAll()
    {
        Array.Clear(_partner);
        Array.Clear(_landlord);
        _bound = null;
        _boundNeedsTop = true;
        _stale = null;
        _last = null;
    }

    public void ClearBound()
    {
        _bound = null;
        _boundNeedsTop = true;
        _last = null;
    }

    public void SetBound(int? rank)
    {
        _bound = rank;
        _boundNeedsTop = true;
        _last = null;
    }

    private void Reset(Position p)
    {
        ClearAll();
        _dealId = p.Version.Id;
        _start = p.Start;
        _turns = 0;
    }

    // Reconcile with the latest position: reset on a new deal / corrected history,
    // and subtract cards the partner or landlord already played from our notes.
    public bool Sync(Position p, Seat partner)
    {
        bool reset = _dealId != p.Version.Id || _start != p.Start || _turns > p.History.Length;
        if (reset) Reset(p);
        bool changed = reset;
        for (int i = _turns; i < p.History.Length; i++)
        {
            var turn = p.History[i];
            if (turn.Seat == partner)
            {
                ApplyPlay(_partner, turn.Cards);
                if (_bound is { } b)
                {
                    for (int r = b + 1; r < 15; r++)
                        if (turn.Cards[r] > 0) _stale = Tr($"搭档出了大于最大牌（{RankName(b)}）的牌，记录已失效", $"Partner played above the recorded max ({RankName(b)}); notes are stale");
                    if (turn.Cards[b] > 0) _boundNeedsTop = false;
                }
                changed = true;
            }
            else if (turn.Seat == p.Landlord)
            {
                ApplyPlay(_landlord, turn.Cards);
                changed = true;
            }
        }
        _turns = p.History.Length;
        if (changed) _last = null;
        return changed;
    }

    private void ApplyPlay(Cell?[] cells, Cards played)
    {
        for (int r = 0; r < 15; r++)
        {
            int n = played[r];
            if (n == 0 || cells[r] is not { } cell) continue;
            if (cell.Mode == MemoMode.Exact)
            {
                if (n > cell.Val)
                {
                    _stale = Tr("已记录的确定张数少于实际出牌，记录已失效", "Recorded exact counts are below the cards actually played; notes are stale");
                    cell.Val = 0;
                }
                else cell.Val -= n;
            }
            else if (cell.Mode == MemoMode.Min)
            {
                cell.Val = Math.Max(0, cell.Val - n);
                if (cell.Val == 0) cells[r] = null;
            }
        }
    }

    private sealed class Row
    {
        public int Rank, Total;
        public MemoMode PMode, LMode;
        public int PVal, LVal;
        public MemoFrom PFrom = MemoFrom.User, LFrom = MemoFrom.User;
        public string? Conflict;
        public int? PUpper, LUpper;
    }

    public MemoView Compute(Cards outside, int partnerRemaining, int landlordRemaining)
    {
        var rows = new List<Row>();
        for (int r = 14; r >= 0; r--)
        {
            int t = outside[r];
            var pc = _partner[r];
            var lc = _landlord[r];
            if (t == 0 && pc == null && lc == null) continue;
            rows.Add(new Row
            {
                Rank = r, Total = t,
                PMode = pc?.Mode ?? MemoMode.Unknown, PVal = pc?.Val ?? 0,
                LMode = lc?.Mode ?? MemoMode.Unknown, LVal = lc?.Val ?? 0
            });
        }

        if (_bound is { } bound)
        {
            string bn = RankName(bound);
            foreach (var row in rows)
            {
                if (row.Rank > bound)
                {
                    if (row.PMode is MemoMode.Min or MemoMode.Exact && row.PVal > 0)
                        row.Conflict ??= Tr($"与 搭档最大牌 = {bn} 冲突", $"Conflicts with partner max = {bn}");
                    else
                    {
                        row.PMode = MemoMode.Exact;
                        row.PVal = 0;
                        row.PFrom = MemoFrom.Bound;
                    }
                }
                else if (row.Rank == bound && row.Total > 0 && _boundNeedsTop)
                {
                    if (row.PMode == MemoMode.Unknown)
                    {
                        row.PMode = MemoMode.Min;
                        row.PVal = 1;
                        row.PFrom = MemoFrom.Bound;
                    }
                    else if (row.PMode == MemoMode.Exact && row.PVal == 0)
                        row.Conflict ??= Tr($"搭档最大牌 = {bn} 需要至少 1 张 {bn}", $"Partner max = {bn} needs at least one {bn}");
                }
            }
        }

        void Local()
        {
            foreach (var row in rows)
            {
                if (row.Conflict != null) continue;
                int t = row.Total;
                if (row.PMode == MemoMode.Min && row.PVal >= t)
                {
                    row.PMode = MemoMode.Exact;
                    row.PVal = t;
                }
                if (row.LMode == MemoMode.Min && row.LVal >= t)
                {
                    row.LMode = MemoMode.Exact;
                    row.LVal = t;
                }
            }
            foreach (var row in rows)
            {
                if (row.Conflict != null) continue;
                int t = row.Total;
                if (row.PMode == MemoMode.Exact && row.PVal > t)
                {
                    row.Conflict = Tr($"{RankName(row.Rank)}：搭档确定 {row.PVal} 张超过余 {t}", $"{RankName(row.Rank)}: partner exact {row.PVal} exceeds remaining {t}");
                    continue;
                }
                if (row.LMode == MemoMode.Exact && row.LVal > t)
                {
                    row.Conflict = Tr($"{RankName(row.Rank)}：地主确定 {row.LVal} 张超过余 {t}", $"{RankName(row.Rank)}: landlord exact {row.LVal} exceeds remaining {t}");
                    continue;
                }
                if (row.PMode == MemoMode.Exact && row.LMode == MemoMode.Exact)
                {
                    if (row.PVal + row.LVal != t)
                        row.Conflict = Tr($"{RankName(row.Rank)}：确定张数合计 {row.PVal + row.LVal} 不等于余 {t}", $"{RankName(row.Rank)}: exact total {row.PVal + row.LVal} does not equal remaining {t}");
                }
                else if (row.PMode == MemoMode.Exact)
                {
                    int lMin = row.LMode == MemoMode.Min ? row.LVal : 0;
                    if (row.PVal + lMin > t)
                        row.Conflict = Tr($"{RankName(row.Rank)}：确定与至少合计 {row.PVal + lMin} 超过余 {t}", $"{RankName(row.Rank)}: exact plus minimum {row.PVal + lMin} exceeds remaining {t}");
                    else { row.LMode = MemoMode.Exact; row.LVal = t - row.PVal; row.LFrom = MemoFrom.Opp; }
                }
                else if (row.LMode == MemoMode.Exact)
                {
                    int pMin = row.PMode == MemoMode.Min ? row.PVal : 0;
                    if (pMin + row.LVal > t)
                        row.Conflict = Tr($"{RankName(row.Rank)}：至少与确定合计 {pMin + row.LVal} 超过余 {t}", $"{RankName(row.Rank)}: minimum plus exact {pMin + row.LVal} exceeds remaining {t}");
                    else { row.PMode = MemoMode.Exact; row.PVal = t - row.LVal; row.PFrom = MemoFrom.Opp; }
                }
                else
                {
                    int pMin = row.PMode == MemoMode.Min ? row.PVal : 0;
                    int lMin = row.LMode == MemoMode.Min ? row.LVal : 0;
                    if (pMin + lMin > t)
                        row.Conflict = Tr($"{RankName(row.Rank)}：至少合计 {pMin + lMin} 超过余 {t}", $"{RankName(row.Rank)}: minimum total {pMin + lMin} exceeds remaining {t}");
                    else if (pMin + lMin == t && pMin > 0 && lMin > 0)
                    {
                        row.PMode = MemoMode.Exact; row.LMode = MemoMode.Exact;
                    }
                }
            }
        }

        Local();

        int pLowerOf(Row row) => row.PMode == MemoMode.Exact ? row.PVal : row.PMode == MemoMode.Min ? row.PVal : 0;
        int lLowerOf(Row row) => row.LMode == MemoMode.Exact ? row.LVal : row.LMode == MemoMode.Min ? row.LVal : 0;

        string? global = _stale;
        if (!rows.Any(r => r.Conflict != null))
        {
            int pLower = rows.Sum(pLowerOf), lLower = rows.Sum(lLowerOf);
            if (pLower > partnerRemaining) global ??= Tr($"搭档已填下限合计 {pLower} 张，超过搭档余牌 {partnerRemaining}", $"Partner minimums total {pLower}, above partner remaining {partnerRemaining}");
            else if (lLower > landlordRemaining) global ??= Tr($"地主已填下限合计 {lLower} 张，超过地主余牌 {landlordRemaining}", $"Landlord minimums total {lLower}, above landlord remaining {landlordRemaining}");
        }

        if (global == null && !rows.Any(r => r.Conflict != null))
        {
            if (!rows.Any(r => r.PMode == MemoMode.Min))
            {
                int sum = rows.Sum(r => r.PMode == MemoMode.Exact ? r.PVal : 0);
                if (sum > partnerRemaining) global = Tr($"搭档已确定 {sum} 张，超过搭档余牌 {partnerRemaining}", $"Partner exact total {sum} exceeds partner remaining {partnerRemaining}");
                else if (sum == partnerRemaining)
                {
                    bool changed = false;
                    foreach (var row in rows)
                        if (row.PMode == MemoMode.Unknown) { row.PMode = MemoMode.Exact; row.PVal = 0; row.PFrom = MemoFrom.Hand; changed = true; }
                    if (changed) Local();
                }
            }
        }
        if (global == null && !rows.Any(r => r.Conflict != null))
        {
            if (!rows.Any(r => r.LMode == MemoMode.Min))
            {
                int sum = rows.Sum(r => r.LMode == MemoMode.Exact ? r.LVal : 0);
                if (sum > landlordRemaining) global = Tr($"地主已确定 {sum} 张，超过地主余牌 {landlordRemaining}", $"Landlord exact total {sum} exceeds landlord remaining {landlordRemaining}");
                else if (sum == landlordRemaining)
                {
                    bool changed = false;
                    foreach (var row in rows)
                        if (row.LMode == MemoMode.Unknown) { row.LMode = MemoMode.Exact; row.LVal = 0; row.LFrom = MemoFrom.Hand; changed = true; }
                    if (changed) Local();
                }
            }
        }

        foreach (var row in rows)
        {
            if (row.Conflict != null) continue;
            int pMin = row.PMode == MemoMode.Min ? row.PVal : 0;
            int lMin = row.LMode == MemoMode.Min ? row.LVal : 0;
            if (row.PMode == MemoMode.Unknown) row.PUpper = row.Total - lMin;
            if (row.LMode == MemoMode.Unknown) row.LUpper = row.Total - pMin;
        }

        var conflictRow = rows.FirstOrDefault(r => r.Conflict != null);
        string? conflict = global ?? conflictRow?.Conflict;
        var views = rows.Select(r => new MemoCellView(r.Rank, r.Total, r.PMode, r.PVal, r.PFrom, r.LMode, r.LVal, r.LFrom,
            r.Conflict, r.PUpper, r.LUpper)).ToArray();
        int known = rows.Where(r => r.PMode == MemoMode.Exact).Sum(r => r.PVal);
        var view = new MemoView(views, conflict, known, partnerRemaining, landlordRemaining);
        _last = view;
        return view;
    }

    // Apply one stepper click using the currently displayed effective value as
    // the starting point (so a bound-derived ">=1" becomes "=1" on tap instead
    // of "=0" with a conflict).
    public bool Act(int rank, bool partnerSide, MemoAction act, Cards outside, int partnerRemaining, int landlordRemaining)
    {
        var view = _last ?? Compute(outside, partnerRemaining, landlordRemaining);
        var row = view.Rows.FirstOrDefault(r => r.Rank == rank);
        if (row == null) return false;
        if (partnerSide ? row.PartnerLocked : row.LandlordLocked) return false;
        var cells = partnerSide ? _partner : _landlord;
        var stored = cells[rank];
        MemoMode effMode = partnerSide ? row.PartnerMode : row.LandlordMode;
        int effVal = partnerSide ? row.PartnerVal : row.LandlordVal;
        MemoFrom effFrom = partnerSide ? row.PartnerFrom : row.LandlordFrom;
        MemoMode mode;
        int val;
        if (stored != null) { mode = stored.Mode; val = stored.Val; }
        else if (effMode == MemoMode.Min && effFrom == MemoFrom.Bound) { mode = MemoMode.Min; val = effVal; }
        else { mode = MemoMode.Unknown; val = 0; }
        int t = outside[rank];
        switch (act)
        {
            case MemoAction.Inc:
                if (mode == MemoMode.Unknown) { mode = MemoMode.Min; val = 1; }
                else if (mode == MemoMode.Min)
                {
                    if (val + 1 >= t) { mode = MemoMode.Exact; val = t; }
                    else val++;
                }
                else val = Math.Min(t, val + 1);
                break;
            case MemoAction.Dec:
                if (mode == MemoMode.Unknown) { mode = MemoMode.Exact; val = 0; }
                else if (mode == MemoMode.Min) { if (val - 1 <= 0) { mode = MemoMode.Unknown; val = 0; } else val--; }
                else { if (val - 1 < 0) { mode = MemoMode.Unknown; val = 0; } else val--; }
                break;
            default:
                if (mode == MemoMode.Unknown) { mode = MemoMode.Exact; val = 0; }
                else if (mode == MemoMode.Min) { mode = MemoMode.Exact; }
                else if (val == 0) { mode = MemoMode.Unknown; val = 0; }
                else { mode = MemoMode.Min; }
                break;
        }
        if (mode == MemoMode.Unknown) cells[rank] = null;
        else cells[rank] = new Cell { Mode = mode, Val = Math.Max(0, val) };
        _last = null;
        return true;
    }
}
