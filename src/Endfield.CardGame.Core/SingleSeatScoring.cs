// SPDX-License-Identifier: AGPL-3.0-only
namespace Endfield.CardGame.Core;

// v2 single-seat scoring (see bench/analyze_single.py and PLAN_TOP23.md v2):
//   unitScore[v]      = (candidate side won ? +1 : -1) * 2^min(bombs, 5)   (no seat weight)
//   seatScore[v]      = 2*u0 for v=0, u2/u3 for v=2/3, null for v=1 (candidate controls both farmers)
//   controlledScore[v]= 2*u0 (v0), 2*u1 (v1), u2 (v2), u3 (v3)
//   Td                = 2*u0 + u2 + u3 = seatScore[0] + seatScore[2] + seatScore[3]
//   Yd                = Td / 3            (per seat-game; 300 deals -> denominator 900)
public static class Scoring
{
    public const string Version = "seat-v2";
    public static readonly int[] VariantCandidateSeats0 = [0];
    public static readonly int[] VariantCandidateSeats1 = [1, 2];
    public static readonly int[] VariantCandidateSeats2 = [1];
    public static readonly int[] VariantCandidateSeats3 = [2];

    public static int[] CandidateSeats(int variant) => variant switch
    {
        0 => VariantCandidateSeats0, 1 => VariantCandidateSeats1, 2 => VariantCandidateSeats2, _ => VariantCandidateSeats3
    };

    public static int Unit(bool candidateWon, int bombs) => (candidateWon ? 1 : -1) * (1 << Math.Min(bombs, 5));
    public static int? SeatScore(int variant, int unit) => variant switch { 0 => 2 * unit, 1 => null, _ => unit };
    public static int ControlledScore(int variant, int unit) => variant is 0 or 1 ? 2 * unit : unit;
    public static int Td(int u0, int u2, int u3) => 2 * u0 + u2 + u3;
    public static double Yd(int td) => td / 3.0;
}
