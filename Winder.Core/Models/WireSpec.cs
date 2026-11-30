namespace Winder.Core.Models;
/// <summary>
/// Parametry drutu nawojowego 
/// (średnica gołej miedzi, średnica z emalią, automatyczny bezpieczny naciąg AutoTensionGrams).
/// </summary>
public sealed record WireSpec
{
    /// <summary>
    /// Średnica gołej miedzu [mm]
    /// </summary>
    public required double BareDiameterMm { get; init; }
    /// <summary>
    /// Średnica z emalia [mm]
    /// </summary>
    public required double OuterDiameterMm { get; init; }
    /// <summary>
    /// Wpółczynnik tolerancji ułożenia
    /// </summary>
    public double PackingTolerance { get; init; } = 1.03;
    /// <summary>
    /// Naprężenie robocze
    /// </summary>
    public double TargetStressMPa { get; init; } = 45;
    /// <summary>
    /// Pole przekroju poprzecznego w mm2
    /// </summary>
    public double CrossSectionMm2 => Math.Pow(BareDiameterMm / 2.0, 2.0);
    /// <summary>
    /// Rezystywność miedz
    /// </summary>
    public double ResistivityOhmMm2PerM { get; init; } = 0.01724;
    /// <summary>
    /// Docelowy naciąg roboczy
    /// </summary>
    public double AutoTensionGrams => (CrossSectionMm2 * TargetStressMPa * 1000)/9.80665;
    /// <summary>
    /// Eketywny skok [mm] 
    /// </summary>
    public double EffectivePitchMm => OuterDiameterMm * PackingTolerance;
    /// <summary>
    /// Maksymalne upakowanie zwojów 
    /// </summary>
    public double OrthocyclicLayerHeightMm => OuterDiameterMm * (Math.Sqrt(3.0) / 2.0);
}
