using System.Globalization;
using System.Numerics;
using System.Text;
using Winder.Core.GCode;
using Winder.Core.Geometry;
using Winder.Core.Models;
using Winder.Core.Planning;
using Winder.Simulator;
namespace Winder.Tests
{
    public class GeometryAndBrakeTests
    {
        [Fact]
        public void Brake_50Grams_ReturnsExpectedCurrent()
        {
            var br = new BrakeProfile();
            var res = br.Tension(50);
            Assert.InRange(res.EffectiveCurrentMa, 600.0, 601.5);
            Assert.False(res.IsClampedLow);
            Assert.False(res.IsClampedHigh);
        }

        [Fact]
        public void Brake_VeryLowTension_ClampsToMinCurrent()
        {
            var br = new BrakeProfile();
            var res = br.Tension(5.0);
            Assert.Equal(100.0, res.EffectiveCurrentMa);
            Assert.True(res.IsClampedLow);
        }

        [Fact]
        public void SquareBobbin_FullRounding_MatchesRoundBobbin()
        {
            var r = new RoundBobbin(20, 40, 15);
            var s = new SquareBobbin(20, 20, 15, 10, 10);
            var rw = r.GetRadius(0.7, 2.0);
            var sw = s.GetRadius(0.7, 2.0);
            Assert.Equal(rw, sw, precision: 6);
            Assert.Equal(r.GetLayerPerimeter(2.0), s.GetLayerPerimeter(2.0), precision: 6);
        }

        [Fact]
        public void SquareBobbin_SharpCorners_MatchesWallAndDiagonal()
        {
            var s = new SquareBobbin(20, 20, 15, 10, 0);
            double wallRadius = s.GetRadius(0, 0);
            double cornerRadius = s.GetRadius(Math.PI / 4.0, 0);

            Assert.Equal(10.0, wallRadius, precision: 6);
            Assert.Equal(10.0 * Math.Sqrt(2.0), cornerRadius, precision: 6);
        }

        [Fact]
        public void Plan_ByTurns_StopsAtExactTurnCountAndAlternatesDirection()
        {
            var r = new RoundBobbin(20, 40, 15);
            var d = new WireSpec
            {
                BareDiameterMm = 0.5,
                OuterDiameterMm = 0.55
            };
            var job = new WindingJob
            {
                Wire = d,
                TargetType = WindingTargetType.ByTurns,
                TargetTurns = 100
            };
            var config = new MachineConfig();
            var planner = new Planner();
            var plan = planner.Plan(r, job, config);
            Assert.Equal(100, plan.TotalTurns);
            Assert.True(plan.TotalLayers >= 2);
            Assert.Equal(1, plan.Layers[0].Direction);
            Assert.Equal(-1, plan.Layers[1].Direction);
            Assert.True(plan.Electrical.ResistanceDc > 0);
            Assert.True(plan.Electrical.Inductance > 0);
        }

        [Fact]
        public void Plan_FillBobbin_NeverExceedsBobbinHeight()
        {
            var bobbin = new RoundBobbin(20, 40, 15);
            var wire = new WireSpec
            {
                BareDiameterMm = 0.5,
                OuterDiameterMm = 0.55
            };
            var job = new WindingJob
            {
                Wire = wire,
                TargetType = WindingTargetType.FillBobbin,
                BobbinFillFactor = 0.9
            };
            var config = new MachineConfig();
            var planner = new Planner();

            var plan = planner.Plan(bobbin, job, config);

            Assert.False(plan.ExceedsBobbinHeight);
            Assert.True(plan.FinalBuildHeight <= bobbin.MaxBuildHeight * 0.9);
            Assert.InRange(plan.Electrical.CopperFillFactor, 0.1, 0.91);
        }

        [Fact]
        public void Plan_TensionTaper_DecreasesTensionOnNextLayers()
        {
            var bobbin = new RoundBobbin(20, 40, 15);
            var wire = new WireSpec
            {
                BareDiameterMm = 0.5,
                OuterDiameterMm = 0.55
            };
            var job = new WindingJob
            {
                Wire = wire,
                TargetType = WindingTargetType.ByLayers,
                TargetLayers = 5,
                TensionOverrideGrams = 50.0,
                TensionTaperFactor = 0.05
            };
            var config = new MachineConfig();
            var planner = new Planner();

            var plan = planner.Plan(bobbin, job, config);

            Assert.Equal(5, plan.TotalLayers);
            Assert.True(plan.Layers[4].TargetTension < plan.Layers[0].TargetTension);
        }

        [Fact]
        public void Generate_ProtocolHeaderFooterAndLineLimits()
        {
            var bobbin = new RoundBobbin(20, 40, 15);
            var wire = new WireSpec
            {
                BareDiameterMm = 0.5,
                OuterDiameterMm = 0.55
            };
            var job = new WindingJob
            {
                Wire = wire,
                TargetType = WindingTargetType.ByLayers,
                TargetLayers = 5,
                TensionOverrideGrams = 50.0,
                TensionTaperFactor = 0.05
            };
            var planner = new Planner();
            var conf = new MachineConfig();
            var plan = planner.Plan(bobbin, job, conf);
            var gc = new GCodeGenerator();
            List<string> gcode = gc.Generate(bobbin, job, conf, plan);
            Assert.Equal("M17", gcode[0]);
            Assert.Equal("G90", gcode[1]);
            Assert.Equal("G92", gcode[2]);
            Assert.True(gcode.Last() == "M18");
            Assert.DoesNotContain(gcode, linegc => linegc.Contains(",") || linegc.Contains(";"));
            Assert.All(gcode, line => { Assert.False(string.IsNullOrWhiteSpace(line)); Assert.True(Encoding.ASCII.GetByteCount(line) <= conf.MaxGcodeLineBytes); });
        }
        private static double? TryGetWord(string line, char word)
        {
            foreach (var token in line.Split(' '))
            {
                if (token.Length > 1 && token[0] == word &&
                    double.TryParse(token.AsSpan(1), CultureInfo.InvariantCulture, out double val))
                    return val;
            }
            return null;
        }

        [Fact]
        public void Generate_RoundBobbin_Helical_ModalOutputAndZeroDrift()
        {
            var bobbin = new RoundBobbin(20, 40, 15);
            var wire = new WireSpec
            {
                BareDiameterMm = 0.5,
                OuterDiameterMm = 0.55
            };
            var job = new WindingJob
            {
                Wire = wire,
                TargetType = WindingTargetType.ByLayers,
                Mode = WindingMode.Helical,
                TargetLayers = 5,
                TensionOverrideGrams = 50.0,
                TensionTaperFactor = 0.05,
                StartOffsetMm = 2.0,
                BacklashXMm = 0.0
            };
            var planner = new Planner();
            var conf = new MachineConfig();
            var plan = planner.Plan(bobbin, job, conf);
            var gc = new GCodeGenerator();
            List<string> gcode = gc.Generate(bobbin, job, conf, plan);
            var yMoves = gcode.Where(l => TryGetWord(l, 'Y').HasValue).ToList();
            double? lastY = TryGetWord(yMoves.Last(), 'Y');
            Assert.Equal(plan.TotalLayers, yMoves.Count);
            Assert.NotNull(lastY);
            Assert.Equal(plan.TotalTurns, lastY.Value, tolerance: 1e-3);
            var xMoves = gcode.Where(l => TryGetWord(l, 'X').HasValue).ToList();
            double? lastX = TryGetWord(xMoves.Last(), 'X');
            Assert.NotNull(lastX);
            Assert.Equal(job.StartOffsetMm + plan.Layers[^1].EndX, lastX.Value, precision: 3);
            var zMoves = gcode.Where(line => TryGetWord(line, 'Z').HasValue).ToList();
            Assert.Equal(plan.TotalLayers, zMoves.Count);
            Assert.All(yMoves, line => Assert.Null(TryGetWord(line, 'Z')));
        }


        [Fact]
        public void Generate_VectorFeedrate_CompensatesIn2DOnly()
        {
            var bobbin = new RoundBobbin(20, 40, 15);
            var wire = new WireSpec
            {
                BareDiameterMm = 0.5,
                OuterDiameterMm = 0.55
            };
            var job = new WindingJob
            {
                Wire = wire,
                TargetType = WindingTargetType.ByLayers,
                Mode = WindingMode.Helical,
                TargetLayers = 1,
                TensionOverrideGrams = 50.0,
                TensionTaperFactor = 0.05,
                StartOffsetMm = 2.0,
                BacklashXMm = 0.0,
                TargetLinearSpeedMmPerSec = 200,
                MaxSpindleRpm = 500
            };
            var planner = new Planner();
            var conf = new MachineConfig();
            var plan = planner.Plan(bobbin, job, conf);
            var gc = new GCodeGenerator();
            List<string> gcode = gc.Generate(bobbin, job, conf, plan);
            var layer = plan.Layers[0];
            double dx = layer.EndX - layer.StartX;
            double dy = layer.TurnCount;
            double rpm = Math.Min(job.MaxSpindleRpm, (job.TargetLinearSpeedMmPerSec * 60.0) / layer.LayerPerimeter);
            double expectedF = rpm * (Math.Sqrt(dx * dx + dy * dy) / Math.Abs(dy));
            string yMove = gcode.Single(l => TryGetWord(l, 'Y').HasValue);
            double? yF = TryGetWord(yMove, 'F');
            Assert.NotNull(yF);
            Assert.Equal(expectedF, yF.Value, tolerance: 0.05);
        }

        [Fact]
        public void Generate_Orthocyclic_RoundBobbin_ParallelAndCrossoverSegments()
        {
            var bobbin = new RoundBobbin(20, 40, 5);
            var wire = new WireSpec
            {
                BareDiameterMm = 0.8,
                OuterDiameterMm = 1.0
            };
            var job = new WindingJob
            {
                Wire = wire,
                TargetType = WindingTargetType.ByTurns,
                Mode = WindingMode.Orthocyclic,
                TargetTurns = 5,
                StartOffsetMm = 0.0,
                BacklashXMm = 0.0,
                TensionOverrideGrams = 50.0,
                TensionTaperFactor = 0.0,
                CrossoverAngleDeg = 36,
                
            };
            var planner = new Planner();
            var conf = new MachineConfig();
            var plan = planner.Plan(bobbin, job, conf);
            var gc = new GCodeGenerator();
            List<string> gcode = gc.Generate(bobbin, job, conf, plan);
            var yMoves = gcode.Where(l => TryGetWord(l, 'Y').HasValue).ToList();
            var turnC = plan.Layers[0].TurnCount;
            double layerStartX = job.StartOffsetMm + plan.Layers[0].StartX;
            Assert.Equal(turnC * 2, yMoves.Count);
            for (int t = 0; t < turnC; t++)
            {
                double? yr = TryGetWord(yMoves[2 * t], 'Y');
                double? xr = TryGetWord(yMoves[2 * t], 'X');
                double? yp = TryGetWord(yMoves[2 * t + 1], 'Y');
                double? xp = TryGetWord(yMoves[2 * t + 1], 'X');
                Assert.NotNull(yr);
                Assert.Equal(t + 0.9, yr.Value, precision: 3);
                Assert.Null(xr);

                Assert.NotNull(yp);
                Assert.Equal(t + 1.0, yp.Value, precision: 3);

                if (t < turnC - 1)
                {
                    Assert.NotNull(xp);
                    Assert.Equal(layerStartX + (t + 1) * wire.OuterDiameterMm, xp.Value, precision: 3);
                }
                else
                {
                    Assert.Null(xp);
                }
            }
        }


        [Fact]
        public void Generate_SquareBobbin_SegmentsAndMonotonicInterpolation()
        {
            var bobbin = new SquareBobbin(20, 20, 15, 10, 10);
            var wire = new WireSpec
            {
                BareDiameterMm = 0.8,
                OuterDiameterMm = 1.0
            };
            var job1 = new WindingJob
            {
                Wire = wire,
                TargetType = WindingTargetType.ByTurns,
                Mode = WindingMode.Helical,
                TargetTurns = 2,
                StartOffsetMm = 5.0,
                BacklashXMm = 0.0,
                TensionOverrideGrams = 50.0,
                TensionTaperFactor = 0.0,
                CrossoverAngleDeg = 36,
                SegmentsPerTurnSquare = 8
            };
            var job2 = new WindingJob
            {
                Wire = wire,
                TargetType = WindingTargetType.ByLayers,
                Mode = WindingMode.Orthocyclic,
                TargetLayers = 1,
                StartOffsetMm = 5.0,
                BacklashXMm = 0.0,
                TensionOverrideGrams = 50.0,
                TensionTaperFactor = 0.0,
                CrossoverAngleDeg = 90,
                SegmentsPerTurnSquare = 8
            };
            var planner = new Planner();
            var conf = new MachineConfig();
            var plan1 = planner.Plan(bobbin, job1, conf);
            var plan2 = planner.Plan(bobbin, job2, conf);
            var gc = new GCodeGenerator();
            List<string> gcode1 = gc.Generate(bobbin, job1, conf, plan1);
            List<string> gcode2 = gc.Generate(bobbin, job2, conf, plan2);
            var yMoves1 = gcode1.Where(l => TryGetWord(l, 'Y').HasValue).ToList();
            double layerStartX1 = job1.StartOffsetMm + plan1.Layers[0].StartX;
            double layerEndX1 = job1.StartOffsetMm + plan1.Layers[0].EndX; ;
            Assert.Equal(plan1.Layers[0].TurnCount * job1.SegmentsPerTurnSquare, yMoves1.Count);
            var xMoves1 = gcode1.Where(l => TryGetWord(l, 'X').HasValue).ToList();
            Assert.Equal(layerStartX1, TryGetWord(xMoves1[0], 'X')!.Value, precision: 3);
            Assert.Equal(layerEndX1, TryGetWord(yMoves1.Last(), 'X')!.Value, precision: 3);
            double prevX1 = layerStartX1;
            foreach (var line in yMoves1)
            {
                double? currX = TryGetWord(line, 'X');
                Assert.NotNull(currX);
                Assert.True(currX.Value > prevX1);
                prevX1 = currX.Value;
            }
            var yMoves2 = gcode2.Where(l => TryGetWord(l, 'Y').HasValue).ToList();
            var layer2 = plan2.Layers[0];
            double layerStartX2 = job2.StartOffsetMm + layer2.StartX;
            int segPerTurn = job2.SegmentsPerTurnSquare;
            Assert.Equal(layer2.TurnCount * segPerTurn, yMoves2.Count);

            double prevX2 = layerStartX2;
            for (int i = 0; i < yMoves2.Count; i++)
            {
                // X jest modalne (na części równoległej go nie ma), więc bierzemy poprzednie X gdy jest null
                double currX = TryGetWord(yMoves2[i], 'X') ?? prevX2;

                // Dla Direction = +1 wózek nigdy nie może cofnąć się w lewo
                Assert.True(currX >= prevX2 - 1e-6);

                // Na ostatnim segmencie każdego zwoju (s == segPerTurn) sprawdzamy pozycję po przeskoku
                if ((i + 1) % segPerTurn == 0)
                {
                    int turnIndex = i / segPerTurn;
                    double expectedX = turnIndex < layer2.TurnCount - 1
                        ? layerStartX2 + (turnIndex + 1) * wire.OuterDiameterMm
                        : layerStartX2 + turnIndex * wire.OuterDiameterMm;
                    Assert.Equal(expectedX, currX, precision: 3);
                }

                prevX2 = currX;
            }

        }
        [Fact]
        public void Generate_BacklashCompensation_AppliedOnlyOnDirectionReversal()
        {
            var bobbin = new RoundBobbin(20, 40, 5);
            var wire = new WireSpec
            {
                BareDiameterMm = 0.8,
                OuterDiameterMm = 1.0
            };
            var job = new WindingJob
            {
                Wire = wire,
                TargetType = WindingTargetType.ByLayers,
                Mode = WindingMode.Helical,
                TargetLayers = 2,
                StartOffsetMm = 2.0,
                BacklashXMm = 0.5,
                TensionOverrideGrams = 50.0,
                TensionTaperFactor = 0.0,
            };
            var planner = new Planner();
            var conf = new MachineConfig();
            var plan = planner.Plan(bobbin, job, conf);
            var gc = new GCodeGenerator();
            List<string> gcode = gc.Generate(bobbin, job, conf, plan);

            double layer0StartX = job.StartOffsetMm + plan.Layers[0].StartX;
            double layer1StartX = job.StartOffsetMm + plan.Layers[1].StartX;
            int layer0MoveIdx = gcode.FindIndex(l => TryGetWord(l, 'Y').HasValue);
            int layer1MoveIdx = gcode.FindIndex(layer0MoveIdx + 1, l => TryGetWord(l, 'Y').HasValue);
            Assert.Equal(4, layer0MoveIdx);
            Assert.Equal(layer0StartX, TryGetWord(gcode[3], 'X')!.Value, precision: 3);
            Assert.Equal(layer0MoveIdx + 3, layer1MoveIdx);
            Assert.Equal(layer1StartX + job.BacklashXMm, TryGetWord(gcode[layer0MoveIdx + 1], 'X')!.Value, precision: 3);
            Assert.Equal(layer1StartX, TryGetWord(gcode[layer0MoveIdx + 2], 'X')!.Value, precision: 3);

        }

        [Fact]
        public void Generate_LineExceedsMaxBytes_ThrowsInvalidOperationException()
        {
            var bobbin = new RoundBobbin(20, 40, 15);
            var wire = new WireSpec
            {
                BareDiameterMm = 0.5,
                OuterDiameterMm = 0.55
            };
            var job = new WindingJob
            {
                Wire = wire,
                Mode = WindingMode.Helical,
                TargetType = WindingTargetType.ByLayers,
                TargetLayers = 1,
                StartOffsetMm = 2.0,
                TensionOverrideGrams = 50.0
            };

            var config = new MachineConfig { MaxGcodeLineBytes = 10 };
            var plan = new Planner().Plan(bobbin, job, config);
            var gc = new GCodeGenerator();

            Assert.Throws<InvalidOperationException>(() => gc.Generate(bobbin, job, config, plan));
        }


        [Fact]
        public void Generate_GCodeWithoutWarnings()
        {
            var bobbinS = new SquareBobbin(20, 20, 15, 10, 10);
            var bobbinR = new RoundBobbin(20, 40, 15);
            var wire = new WireSpec
            {
                BareDiameterMm = 0.5,
                OuterDiameterMm = 0.55
            };
            var job1 = new WindingJob
            {
                Wire = wire,
                Mode = WindingMode.Helical,
                TargetType = WindingTargetType.ByLayers,
                TargetLayers = 1,
                StartOffsetMm = 2.0,
                TensionOverrideGrams = 50.0
            };
            var job2 = new WindingJob
            {
                Wire = wire,
                Mode = WindingMode.Helical,
                TargetType = WindingTargetType.ByTurns,
                TargetTurns = 10,
                StartOffsetMm = 2.0,
                TensionOverrideGrams = 50.0
            };
            var config = new MachineConfig();
            var plan1 = new Planner().Plan(bobbinS, job1, config);
            var plan2 = new Planner().Plan(bobbinR, job2, config);
            var gc1 = new GCodeGenerator().Generate(bobbinS, job1, config, plan1);
            var gc2 = new GCodeGenerator().Generate(bobbinR, job2, config, plan2);

            var limits = SimMachineLimits.FromMachineConfig(config);
            var sim1 = new GCodeSimulator().Simulate(gc1 , limits);
            var sim2 = new GCodeSimulator().Simulate(gc2, limits);

            Assert.Empty(sim1.Warnings);
            Assert.True(sim1.EndedWithMotorsDisabled);
            Assert.Empty(sim2.Warnings);
            Assert.True(sim2.EndedWithMotorsDisabled);

            var bobbinProfilS = new BobbinProfile3D(
                IsSquare: true,
                CoreWidthMm: bobbinS.CoreWidth,
                CoreHeightMm: bobbinS.CoreHeight,
                CornerRadiusMm: bobbinS.CornerRadius,
                WireOuterDiameterMm: wire.OuterDiameterMm
             );

            var bobbinProfilR = new BobbinProfile3D(
                IsSquare: false,
                CoreWidthMm: bobbinR.CoreDiameter,
                CoreHeightMm: bobbinR.CoreDiameter,
                CornerRadiusMm: 0.0,
                WireOuterDiameterMm: wire.OuterDiameterMm
            );

            var builder = new WirePath3DBuilder().Build(sim1, bobbinProfilS);
            var builder2 = new WirePath3DBuilder().Build(sim2, bobbinProfilS);
            Assert.Equal(sim1.TotalTurns, plan1.TotalTurns);
            Assert.Equal(builder.EstimatedWireLengthMm, plan1.TotalWireLength, tolerance: 2);
            Assert.Equal(sim2.TotalTurns, plan2.TotalTurns);
            Assert.Equal(builder2.EstimatedWireLengthMm, plan2.TotalWireLength, tolerance: 2);
        }
    }
}
