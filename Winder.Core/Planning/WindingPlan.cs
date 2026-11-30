using Winder.Core.Models;

namespace Winder.Core.Planning;


public sealed record CoilElectricalSpecs
{
    public double ResistanceDc { get; init; }
    public double Inductance { get; init; }
    public double CopperFillFactor { get; init; }
    public double FluxAreaTurnsM2 { get; init; }
    public double HarvesterPowerFactor { get; init; }
    public double CopperMassGrams { get; init; }

    public double TimeConstant => ResistanceDc > 0 ? Inductance / ResistanceDc : 0.0;
    public double GetQFactor(double freq) => ResistanceDc > 0 ? (2.0 * Math.PI * freq* (Inductance * 1e-6)) / ResistanceDc : 0.0;
}

public sealed record LayerPlan
{
    public int LayerIndex { get; init; }
    public int TurnCount { get; init; }
    public int Direction { get; init; }
    public double StartX { get; init; }
    public double EndX { get; init; }
    public double HeightOffset { get; init; }
    public double LayerPerimeter { get; init; }
    public double TargetTension { get; init; }
    public BrakeSolution Break { get; init; }
    public double WireLength => TurnCount * LayerPerimeter;
}

/// <summary>
/// Niemutowalny wynik planowania: 
/// lista warstw (LayerPlan) + parametry cewki (CoilElectricalSpecs) + flaga przepełnienia karkasu.   
/// </summary>
public sealed record WindingPlan
{
    public required IReadOnlyList<LayerPlan> Layers { get; init; }
    public required CoilElectricalSpecs Electrical { get; init; }
    public int TotalTurns { get; init; }
    public double TotalWireLength { get; init; }
    public double FinalBuildHeight { get; init; }
    public bool ExceedsBobbinHeight { get; init; }
    public int TotalLayers => Layers.Count;
}
