using System.Globalization;
using Winder.Core.Geometry;
using Winder.Core.Models;
using Winder.Core.Planning;
using System.Text;

namespace Winder.Core.GCode;

public class GCodeGenerator
{
    public List<string> Generate(IBobbinGeometry bobbin, WindingJob job, MachineConfig config, WindingPlan plan)
    {
        List<string> lines = new List<string>();
        int MaxLineB = config.MaxGcodeLineBytes;
        CultureInfo culture = CultureInfo.InvariantCulture;

        double currX = 0.0, currY = 0.0;
        double? currZ = null, currF = null;
        int? lastDir = null;

        int completedTurns = 0;
        double pitchX = job.Wire.OuterDiameterMm;
        bool isSquare = bobbin is SquareBobbin;
        int seqPerTurn = isSquare ? Math.Max(4, job.SegmentsPerTurnSquare) : 1;

        lines.Add("M17");
        lines.Add("G90");
        lines.Add("G92");

        void EmitRaw(String cmd)
        {
            if (Encoding.ASCII.GetByteCount(cmd) > MaxLineB)
                throw new InvalidOperationException($"komenda nie zmieści sie w pakiecie :MAX : {MaxLineB} < CMD : {Encoding.ASCII.GetByteCount(cmd)}");
            lines.Add(cmd);
        }

        void EmitMove(double? targetX = null, double? targetY = null, double? targetZ = null, double spindleRpm = 0.0, bool isRapid = false)
        {
            double nextX = targetX ?? currX;
            double nextY = targetY ?? currY;
            double? nextZ = targetZ ?? currZ;

            double dx = nextX - currX;
            double dy = nextY - currY;
            bool zChanged = nextZ.HasValue  && (!currZ.HasValue || Math.Abs(nextZ.Value - currZ.Value) > 1e-6);
            double distVec = Math.Sqrt(dx * dx + dy * dy);
            if (distVec < 1e-6 && !zChanged)
                return;
            double feedrate;
            if (Math.Abs(dy) > 1e-6)
                feedrate = spindleRpm * (distVec / Math.Abs(dy));
            else
                feedrate = isRapid ? 150.0 : spindleRpm;

            var sb = new StringBuilder("G1");
            if (Math.Abs(dx) > 1e-6)
                sb.AppendFormat(culture, " X{0:0.###}", nextX);
            if (Math.Abs(dy) > 1e-6)
                sb.AppendFormat(culture, " Y{0:0.###}", nextY);
            if (zChanged)
                sb.AppendFormat(culture, " Z{0:0.###}", nextZ!.Value);
            if (distVec > 1e-6 && (!currF.HasValue || Math.Abs(feedrate - currF.Value) > 1e-2))
            {
                currF = feedrate;
                sb.AppendFormat(culture, " F{0:0.##}", currF.Value);
            }
            EmitRaw(sb.ToString());
            currX = nextX;
            currY = nextY;
            if (zChanged) currZ = nextZ;
        }

        foreach (var line in plan.Layers)
        {
            double rpmLin = line.LayerPerimeter > 0 ? (job.TargetLinearSpeedMmPerSec * 60) / line.LayerPerimeter : job.MaxSpindleRpm;
            double rpm = Math.Min(job.MaxSpindleRpm, rpmLin);
            double targetZ = line.TargetTension;

            double layerStartX = job.StartOffsetMm + line.StartX;
            if (lastDir.HasValue && lastDir.Value != line.Direction && job.BacklashXMm > 0)
                EmitMove(layerStartX - (line.Direction * job.BacklashXMm), null, null ,rpm, true);
            EmitMove(layerStartX, null, targetZ, rpm, true);
            lastDir = line.Direction;

            switch (job.Mode)
            {
                case WindingMode.Helical:
                    if (!isSquare)
                        EmitMove(job.StartOffsetMm + line.EndX, completedTurns + line.TurnCount, null, rpm);
                    else
                    {
                        double totalSeg = line.TurnCount * seqPerTurn;
                        double layerEndX = job.StartOffsetMm + line.EndX;
                        for (int s = 1; s <= totalSeg; s++)
                        {
                            double progress = (double)s / totalSeg;
                            double segX = layerStartX + (layerEndX - layerStartX) * progress;
                            double segY = completedTurns + (line.TurnCount * progress);
                            EmitMove(segX, segY , null, rpm);
                        }
                    }
                    break;
                case WindingMode.Orthocyclic:
                    double crossoverFrac = Math.Clamp(job.CrossoverAngleDeg, 5.0, 180.0) / 360.0;
                    double parallerlFrac = 1.0 - crossoverFrac;
                    for (int t = 0; t < line.TurnCount; t++)
                    {
                        double turnX = layerStartX + (line.Direction * t * pitchX);
                        double nextTurnX = (t < line.TurnCount - 1) ? layerStartX + (line.Direction * (t + 1) * pitchX) : turnX;
                        int turnStartY = completedTurns + t;
                        if(!isSquare)
                        {
                            EmitMove(turnX, turnStartY + parallerlFrac, null, rpm);
                            EmitMove(nextTurnX, turnStartY + 1.0, null, rpm);
                        }
                        else
                        {
                            for (int s = 1; s <= seqPerTurn; s++)
                            {
                                double frac = (double)s / seqPerTurn;
                                double segY = turnStartY + frac;
                                double segX = 0;
                                if (frac <= parallerlFrac || t == line.TurnCount - 1)
                                    segX = turnX;
                                else
                                {
                                    double crossProgress = (frac - parallerlFrac) / crossoverFrac;
                                    segX = turnX + (nextTurnX - turnX) * crossProgress;
                                }
                                EmitMove(segX, segY, null, rpm);
                            }
                        }
                    }
                    break;
            }
            completedTurns += line.TurnCount;
        }
        EmitRaw("M18");
        return lines;
    }
}
