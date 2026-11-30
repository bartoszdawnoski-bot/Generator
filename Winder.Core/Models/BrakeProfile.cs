namespace Winder.Core.Models;

public readonly record struct BrakeSolution(
    double RequestedGrams,
    double RawCurrentMa,
    double EffectiveCurrentMa,
    double EffectiveTensionGrams,
    bool IsClampedLow,
    bool IsClampedHigh
);

/// <summary>
/// Model hamulca naciągowego,
/// przelicza zadany naciąg w gramach na nastawy sprzętowe
/// </summary>
public sealed record BrakeProfile
{
    public const double StandardGravity = 9.80665;
    public double CoeffA { get; init; } = 0.00048;
    public double CoeffB { get; init; } = 0.22;
    public double CoeffC { get; init; } = 185.0;

    public double MinCurrentMa { get; init; } = 100.0;
    public double MaxCurrentMa { get; init; } = 1500.0;

    double CalcForceMn(double currMa) => (CoeffA * currMa * currMa) + (CoeffB * currMa) + CoeffC;
    public double CalcTensionG(double currMa) => CalcForceMn(currMa) / StandardGravity;

    public BrakeSolution Tension(double reqGr)
    {
        double targetForce = reqGr * StandardGravity;
        double rawCurrentMa;
        if (targetForce <= CoeffC)
            rawCurrentMa = 0.0;
        else
        {
            double delt = (CoeffB * CoeffB) - 4 * CoeffA * (CoeffC - targetForce);
            rawCurrentMa = (-CoeffB + Math.Sqrt(delt)) / (2 * CoeffA);
        }

        double effectiveCurr = Math.Clamp(rawCurrentMa, MinCurrentMa, MaxCurrentMa);

        return new BrakeSolution(
            reqGr,
            rawCurrentMa,
            effectiveCurr,
            CalcTensionG(effectiveCurr),
            rawCurrentMa < MinCurrentMa,
            rawCurrentMa > MaxCurrentMa
         );
    }
}
