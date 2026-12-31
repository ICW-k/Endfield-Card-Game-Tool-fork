// SPDX-License-Identifier: AGPL-3.0-only
using Endfield.CardGame.Cloud;
using Endfield.CardGame.Core;
using OpenCvSharp;

namespace Endfield.CardGame.Vision;

internal sealed class CardReader(Mat frame, Mat green, Layout layout)
{
    private readonly record struct Glyph(int Rank, Rect Box, double Quality)
    {
        public double X => Box.X + Box.Width * 0.5;
    }

    private List<Glyph> Scan(Rect search, int top, int tolerance, int height, bool hand = false, int? cut = null, int? classifyCut = null)
    {
        int dark = cut ?? (hand ? 109 : 125);
        int classifyDark = classifyCut ?? dark;
        int maxH = height + Math.Max(3, height / 7);
        var found = GlyphReader.Components(green, search, false, dark, height / 2 - 2, maxH)
            .Where(r => (Math.Abs(r.Y - top) <= tolerance || hand && Math.Abs(r.Y - top + 23) <= tolerance)
                      && r.Width >= height * 0.22 && r.Width <= height * 1.57)
            .ToArray();
        List<Glyph> result = [];
        // Overlapping raised jokers can contribute a second letter at baseline height.
        for (int i = 0; i < found.Length; ++i)
        {
            var box = found[i];
            // A joker has a short initial J followed by vertical lettering. The
            // second letter of a raised joker can be in the unraised row.
            if (box.Height < height * 0.76)
            {
                if (found.Any(g => Math.Abs(g.X - box.X) < 6 && g.Y < box.Y - 12)) continue;
                if (box.Width > height * 0.62 || box.Height > height * 0.70) continue;
                using var above = green[new Rect(box.X, box.Y - 3, box.Width, 3)];
                if (above.Mean().Val0 < 161) continue;
                using var below = green[new Rect(box.X, box.Bottom + 1, box.Width, box.Height + 2)];
                if (below.Mean().Val0 > 212) continue;
                // A real joker prints its rank as a vertical letter stack; a
                // clipped fragment of a normal desk card must not read as a joker.
                int chain = 0;
                double cx = box.X + box.Width * 0.5;
                var column = new Rect(box.X - 12, box.Y, box.Width + 24, Math.Max(1, search.Bottom - box.Y));
                foreach (var r in GlyphReader.Components(green, column, false, dark,
                    Math.Max(4, box.Height / 2), Math.Max(box.Height, height)))
                {
                    if (r.Y <= box.Y + 2) continue;
                    double rcx = r.X + r.Width * 0.5;
                    if (Math.Abs(rcx - cx) > 8) continue;
                    if (r.Width < box.Width * 0.5 || r.Width > box.Width * 2 + 6) continue;
                    if (r.Height < box.Height * 0.45 || r.Height > box.Height * 1.8) continue;
                    chain++;
                }
                if (chain < 2) continue;
                using var letter = frame[box];
                var color = letter.Mean();
                int joker = color.Val2 - color.Val1 > 27 ? Cards.Big : Cards.Small;
                result.Add(new(joker, box, 0.92));
                continue;
            }
            // The 1 and the 0 may touch at low resolution, or form separate components.
            if (box.Width < box.Height * 0.47 && i + 1 < found.Length)
            {
                var zero = found[i + 1];
                if (zero.X - box.Right is >= -2 and <= 7 && Math.Abs(zero.Y - box.Y) <= 3 &&
                    Math.Abs(zero.Height - box.Height) <= 3)
                {
                    box = box.Union(zero);
                    i++;
                }
            }
            if (box.Width < box.Height * 0.45) continue;
            int rank = GlyphReader.Classify(green, box, false, classifyDark, out double confidence);
            if (confidence >= 0.50) result.Add(new(rank, box, confidence));
        }
        return result.OrderBy(g => g.X).ToList();
    }

    public Cards? Bottom(out double confidence)
    {
        confidence = 0;
        var glyphs = Scan(Layout.Zones[Area.Bottom].Box, 74, 4, 34);
        if (glyphs.Count != 3 || glyphs.Where((g,i) => Math.Abs(g.X - (884 + 102*i)) > 16).Any()) return null;
        confidence = glyphs.Min(g => g.Quality);
        return Combine(glyphs);
    }

    public (Cards? Hand, CardSlot[] Slots, string? Issue) Hand(int count)
    {
        // Adjacent 10s can touch at the default threshold on some rendered frames;
        // retry with darker component cuts (classification keeps 109) before failing.
        string? primary = null;
        foreach (int componentCut in new[] { 109, 100, 95, 90, 85 })
        {
            var glyphs = Scan(new(428,647,1064,138), 694, 6, 43, true, componentCut, 109);
            if (count == 0 && glyphs.Count == 0) return (default(Cards), [], null);
            string Detail(string why) => $"{why} expected={count} found={glyphs.Count} ranks=[" +
                string.Join(" ", glyphs.Select(g => Cards.Names[g.Rank])) + "] x=[" +
                string.Join(" ", glyphs.Select(g => g.X.ToString("0.0"))) + "]";
            if ((count > 0 && glyphs.Count != count) || glyphs.Count is < 1 or > 20)
            {
                primary ??= Detail("glyph-count");
                continue;
            }
            // A centered row fans out up to its maximum width; the last card has a full face.
            List<CardSlot> slots = [];
            bool ok = true;
            string? issue = null;
            for (int i = 0; i < glyphs.Count; i++)
            {
                if (i > 0 && glyphs[i - 1].Rank < glyphs[i].Rank) { ok = false; issue = Detail($"rank-order i={i}"); break; }
                bool raised = glyphs[i].Box.Y < 684;
                slots.Add(new(glyphs[i].Rank, raised, layout.Map(Area.Hand, glyphs[i].X, glyphs[i].Box.Y - 6),
                    layout.Map(Area.Hand, glyphs[i].X, glyphs[i].Box.Y + 24), glyphs[i].Quality));
            }
            if (!ok) { primary ??= issue; continue; }
            bool Aligned(int slotsCount)
            {
                double span = Math.Min(850, (slotsCount - 1) * 55);
                int slot = 0;
                for (int i = 0; i < glyphs.Count; i++)
                {
                    double best = double.MaxValue;
                    int bestSlot = -1;
                    for (int j = slot; j < slotsCount && j - i <= 2; j++)
                    {
                        var expectedX = 930 - span/2 + j * span / Math.Max(1, slotsCount - 1);
                        double dev = Math.Abs(glyphs[i].X - expectedX);
                        if (dev < best) { best = dev; bestSlot = j; }
                        if (expectedX > glyphs[i].X + 18) break;
                    }
                    if (bestSlot < 0 || best > 18) return false;
                    slot = bestSlot + 1;
                }
                return slot - glyphs.Count <= 1;
            }
            // A card being played can still occupy its old slot above the row;
            // try the one-hole (count+1) layout when the plain layout does not fit.
            if (!Aligned(glyphs.Count) && !Aligned(glyphs.Count + 1))
            {
                double span = Math.Min(850, (glyphs.Count - 1) * 55);
                var expected = 930 - span/2;
                primary ??= Detail($"x-offset i=0 dev={glyphs[0].X - expected:0.0}");
                continue;
            }
            var cards = Combine(glyphs);
            if (cards.HasValue) return (cards, slots.ToArray(), null);
            primary ??= Detail("duplicate-rank");
        }
        return (null, [], primary ?? "glyph-count");
    }

    private static Cards? Combine(IEnumerable<Glyph> glyphs)
    {
        Cards cards = default;
        foreach (var g in glyphs)
        {
            var next = Cards.Of(g.Rank);
            if (!cards.CanAdd(next)) return null;
            cards += next;
        }
        return cards;
    }

    public bool HasPassLabel(Seat seat)
    {
        bool me = seat == Seat.Self;
        var center = seat switch { Seat.Left => 663, Seat.Right => 1257, _ => 960 };
        int y = me ? 589 : 393;
        var badge = new Rect(center - 72, y - 25, 144, 50);
        var glyphs = GlyphReader.Components(green, badge, true, 161, 14, 38);
        var caption = glyphs.Where(b => b.Height >= 26 && b.Width is >= 26 and <= 40 &&
            Math.Abs(b.Y + b.Height / 2 - y) < 4).ToArray();
        if (caption.Length == 2 && Math.Abs(caption[0].X - center + 35) < 5 &&
            Math.Abs(caption[1].X - center - 3) < 4) return true;

        // English "Forfeit" has seven letters on a common baseline. The
        // initial F and central f extend above the lowercase letters.
        if (glyphs.Count != 7) return false;
        int half = me ? 63 : 58;
        return Math.Abs(glyphs[0].X - center + half) <= 5 &&
            Math.Abs(glyphs[6].Right - center - half) <= 5 &&
            Math.Abs(glyphs[3].X - center) <= 4 && glyphs[5].Width <= 8 &&
            glyphs[0].Height >= 22 && glyphs[3].Height >= 23 &&
            glyphs[1].Height <= 22 && glyphs[4].Height <= 22 &&
            glyphs.All(g => g.Width <= 23 && Math.Abs(g.Bottom - y - 13) <= 3);
    }

    public Desk DeskFor(Seat seat)
    {
        if (HasPassLabel(seat)) return new(DeskKind.Pass, default, .95);
        bool me = seat == Seat.Self;
        int cx = seat switch { Seat.Left => 768, Seat.Right => 1152, _ => 960 };
        Rect search = me ? Layout.Zones[Area.Self].Box : Layout.Zones[seat == Seat.Left ? Area.Left : Area.Right].Box;

        using var table = green[new Rect(cx - 25, me ? 551 : 383, 50, 54)];
        using var white = table.Threshold(182,255,ThresholdTypes.Binary);
        double ratio = white.CountNonZero() / 2700d;
        if (ratio < .23) return default;
        if (ratio < .35) return new(DeskKind.Unclear);
        Desk best = new(DeskKind.Unclear);
        // Two overlapping rows share the same horizontal centre. A row is
        // only part of the move (e.g. 6 + 2 or 6 + 5), so test the combined
        // ranks before treating either row as a complete play.
        int height = me ? 26 : 22;
        int highY = me ? 518 : 355, lowY = me ? 560 : 390;
        List<Glyph>? upper = null, lower = null;
        foreach (int threshold in new[] { 126, 145, 109, 158 })
        {
            var body = Scan(search, highY, 11, height, cut: threshold);
            if (body.Count < 3 || !Aligned(body,cx) || Combine(body) is not { } head) continue;
            var row = Scan(search, lowY, 10, height, cut: threshold);
            if (row.Count == 0) continue;
            if (upper == null || body.Count > upper.Count) (upper,lower) = (body,row);

            // Exposed suit marks beside the shorter second row can look
            // like extra glyphs. Only consider a centred, contiguous run.
            var nearest = row.OrderBy(g=>Math.Abs(g.X - cx + 24)).ToArray();
            for (int n = Math.Min(row.Count,20-body.Count); n >= 1; n--)
            {
                var tail = nearest.Take(n).OrderBy(g=>g.X).ToList();
                if (!Aligned(tail,cx) || Combine(tail) is not { } extra || !head.CanAdd(extra)) continue;
                var together = head + extra;
                bool valid = Rules.Parse(together).Any(m => m.Kind switch
                {
                    Kind.Straight or Kind.Pairs or Kind.Plane =>
                        body.Concat(tail).Select(g=>g.Rank).SequenceEqual(together.Ranks(true)),
                    Kind.PlaneSingles or Kind.PlanePairs or Kind.FourPairs or Kind.FourSingles => m.Wings == extra,
                    _ => false
                });
                if (!valid) continue;
                double score = Math.Min(body.Min(g=>g.Quality), tail.Min(g=>g.Quality));
                if (together.Count > best.Cards.Count || together.Count == best.Cards.Count && score > best.Confidence)
                    best = new(DeskKind.Cards,together,score)
                        { CandidateRows = $"{Describe(body)} / {Describe(tail)}" };
                break;
            }
            if (best.Confidence > .8) break;
        }
        if (best.Kind == DeskKind.Cards) return best;
        if (upper != null && lower != null)
            return best with { CandidateRows = $"{Describe(upper)} / {Describe(lower)}" };

        // A blurred downscaled corner needs a higher threshold than a crisp native glyph.
        List<Glyph>? single = null;
        foreach (int threshold in new[] { 126, 145, 109, 158 })
        {
            var glyphs = Scan(search, me ? 540 : 375, 13, height, cut: threshold);
            if (glyphs.Count == 0) continue;
            if (single == null || glyphs.Count > single.Count) single = glyphs;
            var desk = ReadGroup(cx, glyphs);
            if (desk.Cards.Count > best.Cards.Count || desk.Cards.Count == best.Cards.Count && desk.Confidence > best.Confidence)
                best = desk;
            // A partial 10 can read as a single alongside another faint 10.
            // Check other thresholds when the lone rank is off-centre.
            if (best.Confidence > .77 && (best.Cards.Count > 1 ||
                glyphs.Count == 1 && Math.Abs(glyphs[0].X - (cx-24)) < 8)) break;
        }
        return best.Kind == DeskKind.Unclear && single != null ? best with { CandidateRows = Describe(single) } : best;
    }

    private static string Describe(List<Glyph> row) => string.Join(" ",row.Select(g=>Cards.Names[g.Rank]));

    private static bool Aligned(List<Glyph> row, int cx)
    {
        if (Math.Abs((row[0].X + row[^1].X) / 2 - (cx - 24)) > 15) return false;
        for (int i=1; i<row.Count; ++i)
            if (row[i].X-row[i-1].X is < 20 or > 49 || Math.Abs(row[i].Box.Y - row[i-1].Box.Y) > 6) return false;
        return true;
    }

    private static Desk ReadGroup(int cx, List<Glyph> glyphs)
    {
        var cards = Combine(glyphs);
        if (!cards.HasValue || Rules.Parse(cards.Value).Length == 0) return new(DeskKind.Unclear);
        double mid = (glyphs.First().X + glyphs.Last().X) / 2;
        if (Math.Abs(mid - (cx - 21)) > 14) return new(DeskKind.Unclear);
        for (var i = 1; i < glyphs.Count; i++)
        {
            var delta = glyphs[i].X - glyphs[i - 1].X;
            if (delta < 14 || delta > 48) return new(DeskKind.Unclear);
        }
        return new(DeskKind.Cards, cards.Value, glyphs.Min(g => g.Quality));
    }
}
