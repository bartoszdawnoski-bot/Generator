using System.Reflection;
using Winder.Core.Geometry;
using Winder.Core.Models;
namespace Winder.Core.Planning;

/// <summary>
/// Mózg CAM-a. Bierze IBobbinGeometry + WindingJob + MachineConfig 
/// i przelicza wszystko na warstwy oraz parametry elektryczne.
/// </summary>
public sealed class Planner
{
    public WindingPlan Plan (IBobbinGeometry bobbin, WindingJob job, MachineConfig conf)
    {
        if (job.TargetType == WindingTargetType.ByLayers && job.TargetLayers <= 0)
            throw new ArgumentOutOfRangeException(nameof(job.TargetLayers));
        if (job.TargetType == WindingTargetType.ByTurns && job.TargetTurns <= 0)
            throw new ArgumentOutOfRangeException(nameof(job.TargetTurns));

        double d = job.Wire.OuterDiameterMm; // Średnica z emalią
        double pitchX = d; //krok posuwu
        double layerStepY = job.Mode == WindingMode.Orthocyclic ? d * Math.Sqrt(3.0) / 2.0 : d;
        int maxTurnsPerLayer = (int)Math.Floor(bobbin.WindowWidth / pitchX);

        if (maxTurnsPerLayer <= 0)
            throw new InvalidOperationException("Drut nie mieści się w oknie karkasu");

        double maxAllowedHeight = bobbin.MaxBuildHeight * job.BobbinFillFactor; //limit wysokości
        
        var layers = new List<LayerPlan>();
        int totalTurns = 0;
        double totalWireLength = 0.0;

        for (int lIndex = 0; ; lIndex++)
        {
            double heightOffset = (d / 2.0) + (lIndex * layerStepY);

            if (job.TargetType == WindingTargetType.FillBobbin && heightOffset + (d / 2.0) > maxAllowedHeight)
                break;
            if (job.TargetType == WindingTargetType.ByLayers && lIndex >= job.TargetLayers)
                break;
            if (job.TargetType == WindingTargetType.ByTurns && totalTurns >= job.TargetTurns)
                break;

            int capacity = (job.Mode == WindingMode.Orthocyclic && lIndex % 2 == 1) ? Math.Max(1, maxTurnsPerLayer - 1) : maxTurnsPerLayer;
            int turnCount = capacity;

            if (job.TargetType == WindingTargetType.ByTurns)
            {
                turnCount = Math.Min(capacity, (job.TargetTurns ?? 0) - totalTurns);
            }

            int dir = (lIndex % 2 == 0) ? 1 : -1;
            double layerWidth = (turnCount - 1) * pitchX;
            double margin = (bobbin.WindowWidth - layerWidth) / 2.0;
            double zoneWidth = job.ActiveZoneWidthMm.HasValue ? Math.Min(bobbin.WindowWidth, job.ActiveZoneWidthMm.Value): bobbin.WindowWidth;

            double leftOffset = job.Alignment switch
            {
                WindingAlignment.Left => d / 2.0,
                WindingAlignment.Right => bobbin.WindowWidth - layerWidth - (d / 2.0),
                _ => (bobbin.WindowWidth - layerWidth) / 2.0
            };

            // Jeśli używasz ActiveZoneWidthMm, upewnij się, że nie wychodzi poza okno
            leftOffset = Math.Clamp(leftOffset, 0.0, Math.Max(0.0, bobbin.WindowWidth - layerWidth));

            double startX = (dir == 1) ? leftOffset : (leftOffset + layerWidth);
            double endX = startX + (dir * layerWidth);
            double targetTension = (job.TensionOverrideGrams ?? job.Wire.AutoTensionGrams) * Math.Pow(1.0 - job.TensionTaperFactor, lIndex);
            BrakeSolution brake = conf.Brake.Tension(targetTension);

            LayerPlan layer = new LayerPlan
            {
                LayerIndex = lIndex,
                TurnCount = turnCount,
                Direction = dir,
                StartX = startX,
                EndX = endX,
                HeightOffset = heightOffset,
                LayerPerimeter = bobbin.GetLayerPerimeter(heightOffset),
                TargetTension = targetTension,
                Break = brake
            };
            layers.Add(layer);
            totalTurns += turnCount;  
            totalWireLength += layer.WireLength;
        }

        double lengthM = totalWireLength / 1000.0;
        double bareAreaMm2 = Math.PI * Math.Pow(job.Wire.BareDiameterMm / 2.0, 2);
        double resistanceDc = 0.01724 * (lengthM / bareAreaMm2);
        double copperMassGrams = bareAreaMm2 * totalWireLength * 0.00896;
        double copperFillFactor = (totalTurns * bareAreaMm2) / (bobbin.WindowWidth * bobbin.MaxBuildHeight);
        double fluxAreaTurnsM2 = 0;
        foreach (LayerPlan l in layers)
        {
            double Res = l.LayerPerimeter / (2 * Math.PI);
            fluxAreaTurnsM2 += (l.TurnCount * Math.PI * (Res * Res));
        }
        fluxAreaTurnsM2 *= 0.000001;
        double harvesterPowerFactor = resistanceDc > 0 ? (fluxAreaTurnsM2 * fluxAreaTurnsM2) / (4.0 * resistanceDc) : 0.0;
        double meanRadiusMm = totalTurns > 0 ? (totalWireLength / totalTurns) / (2.0 * Math.PI) : 0.0;

        double finalBuildHeight = layers.Count > 0 ? layers[layers.Count - 1].HeightOffset + (d / 2.0) : 0.0;
        double denominator = (6.0 * meanRadiusMm) + (9.0 * bobbin.WindowWidth) + (10.0 * finalBuildHeight);
        double inductanceUh = denominator > 0 ? (0.0315 * meanRadiusMm * meanRadiusMm * totalTurns * totalTurns) / denominator : 0.0;
        bool exceedsBobbinHeight = finalBuildHeight > bobbin.MaxBuildHeight;

        return new WindingPlan
        {
            Layers = layers,
            Electrical = new CoilElectricalSpecs
            {
                ResistanceDc = resistanceDc,
                Inductance = inductanceUh,
                CopperFillFactor = copperFillFactor,
                FluxAreaTurnsM2 = fluxAreaTurnsM2,
                HarvesterPowerFactor = harvesterPowerFactor,
                CopperMassGrams = copperMassGrams
            },
            TotalTurns = totalTurns,
            TotalWireLength = totalWireLength,
            FinalBuildHeight = finalBuildHeight,
            ExceedsBobbinHeight = exceedsBobbinHeight
        };
    }
}
