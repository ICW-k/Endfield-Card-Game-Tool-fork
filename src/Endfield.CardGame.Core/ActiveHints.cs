// SPDX-License-Identifier: AGPL-3.0-only
using static Endfield.CardGame.UiText;

namespace Endfield.CardGame.Core;

public sealed record HintOption(Move Move, double Probability);

// How much extra model information a decision should carry:
// None = automatic play (unchanged fast path), Basic = hints mode (show the
// model's tendency for its own choice), Active = hints mode with "play first"
// ranking of the best non-pass candidates.
public enum PickHint { None, Basic, Active }

public static class HintLabels
{
    public static string Short(Move m)
    {
        if (m.Kind == Kind.Pass) return Tr("不出", "Stand");
        string rank = Cards.Label(m.High);
        return m.Kind switch
        {
            Kind.Single => (English ? "Single " : "单 ") + rank,
            Kind.Pair => (English ? "Pair " : "对 ") + rank,
            Kind.Triple => (English ? "Triple " : "三张 ") + rank,
            Kind.Bomb => (English ? "Bomb " : "炸弹 ") + rank,
            Kind.Rocket => Tr("王炸", "Rocket"),
            Kind.TripleSingle => Tr("三带一 ", "Triple+1 ") + rank,
            Kind.TriplePair => Tr("三带二 ", "Triple+2 ") + rank,
            Kind.Straight => Tr("顺子 ", "Straight ") + rank,
            Kind.Pairs => Tr("连对 ", "Pairs ") + rank,
            Kind.Plane or Kind.PlaneSingles or Kind.PlanePairs => m.Name,
            _ => m.Name
        };
    }
}
