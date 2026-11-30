using System.Diagnostics;
using System.Windows.Media;
using System.Windows.Media.Media3D;
using HelixToolkit.Wpf;
using Winder.Core.Geometry;
using Winder.Core.Models;
using Winder.Simulator;

namespace Winder.UI.Rendering;

public sealed class WinderScene3DController : IDisposable
{
    private readonly record struct SegmentFrame(
        double StartTime,
        double EndTime,
        int StartPointIndex,
        int EndPointIndex,
        SimSegment Segment
    );

    private readonly HelixViewport3D _viewport;
    private readonly WirePath3DBuilder _wireBuilder = new();
    private readonly Stopwatch _frameWatch = new();

    private readonly ModelVisual3D _bobbinVisual = new();
    private readonly ModelVisual3D _guideVisual = new();
    private readonly LinesVisual3D _wireVisual;
    private readonly LinesVisual3D _feedWireVisual;
    private readonly GridLinesVisual3D _gridVisual;

    private readonly AxisAngleRotation3D _bobbinRotation = new(new Vector3D(1, 0, 0), 0.0);
    private readonly RotateTransform3D _bobbinRotationTransform;
    private readonly TranslateTransform3D _guideTranslateTransform = new();

    private readonly List<SegmentFrame> _timeline = new();
    private Point3D[] _wirePoints = Array.Empty<Point3D>();

    private double _totalDurationSec;
    private double _simTimeSec;
    private double _speedMultiplier = 1.0;
    private double _guideNozzleY = 28.0;
    private double _startOffsetX;
    private int _lastRenderedPointCount = -1;
    private bool _hasFittedCameraOnce;

    public bool IsPlaying { get; private set; }
    public bool IsLiveMode { get; private set; }

    public event Action<double, double, double>? ProgressChanged;

    public WinderScene3DController(HelixViewport3D viewport)
    {
        _viewport = viewport;
        _bobbinRotationTransform = new RotateTransform3D(_bobbinRotation);

        _gridVisual = new GridLinesVisual3D
        {
            Width = 200,
            Length = 200,
            MinorDistance = 5,
            MajorDistance = 20,
            Thickness = 0.08,
            Fill = new SolidColorBrush(Color.FromArgb(70, 160, 160, 160)),
            Normal = new Vector3D(0, 0, 1),
            Center = new Point3D(15, 0, -25)
        };

        _bobbinVisual.Transform = _bobbinRotationTransform;
        _guideVisual.Transform = _guideTranslateTransform;

        _wireVisual = new LinesVisual3D
        {
            Color = Color.FromRgb(224, 126, 58),
            Thickness = 2.0,
            Transform = _bobbinRotationTransform
        };

        _feedWireVisual = new LinesVisual3D
        {
            Color = Color.FromRgb(255, 196, 120),
            Thickness = 1.8
        };

        _viewport.Children.Add(_gridVisual);
        _viewport.Children.Add(_bobbinVisual);
        _viewport.Children.Add(_wireVisual);
        _viewport.Children.Add(_guideVisual);
        _viewport.Children.Add(_feedWireVisual);

        CompositionTarget.Rendering += OnCompositionRendering;
    }

    public void LoadSimulation(IBobbinGeometry bobbin, WindingJob job, SimulationResult sim, BobbinProfile3D profile)
    {
        StopPlayback();

        _startOffsetX = job.StartOffsetMm;
        _totalDurationSec = sim.TotalDurationSec;
        _simTimeSec = 0.0;
        _lastRenderedPointCount = -1;

        // Dobór gęstości punktów pod płynne 60+ FPS nawet przy dużych cewkach
        int pointsPerTurn = sim.TotalTurns switch
        {
            > 1500 => 6,
            > 600 => 12,
            > 250 => 18,
            _ => 30
        };

        var wireResult = _wireBuilder.Build(sim, profile, pointsPerTurn);
        _wirePoints = new Point3D[wireResult.Points.Count];
        for (int i = 0; i < wireResult.Points.Count; i++)
        {
            var p = wireResult.Points[i];
            _wirePoints[i] = new Point3D(p.X, p.Y, p.Z);
        }

        // Mapowanie przedziałów czasu symulacji na dokładny indeks punktów ścieżki drutu
        _timeline.Clear();
        double tCursor = 0.0;
        int ptCursor = 0;
        bool firstWinding = true;

        foreach (var seg in sim.Segments)
        {
            double tStart = tCursor;
            double tEnd = tStart + seg.DurationSec;
            int ptStart = ptCursor;
            int ptEnd = ptCursor;

            if (seg.IsWindingMove)
            {
                int steps = Math.Max(1, (int)Math.Ceiling(Math.Abs(seg.EndY - seg.StartY) * pointsPerTurn));
                int added = firstWinding ? steps + 1 : steps;
                firstWinding = false;
                ptCursor += added;
                ptEnd = Math.Min(ptCursor, _wirePoints.Length);
            }

            _timeline.Add(new SegmentFrame(tStart, tEnd, ptStart, ptEnd, seg));
            tCursor = tEnd;
        }

        double maxFlangeRadius = BuildBobbinModel(bobbin, job.StartOffsetMm);
        _guideNozzleY = maxFlangeRadius + 8.0;
        BuildGuideModel(_guideNozzleY);

        double centerX = job.StartOffsetMm + (bobbin.WindowWidth * 0.5);
        _gridVisual.Center = new Point3D(centerX, 0, -(maxFlangeRadius + 6.0));

        if (!IsLiveMode)
        {
            // Domyślnie po przeliczeniu pokazujemy pełny nawój, a kliknięcie Play startuje od 0%
            _simTimeSec = _totalDurationSec;
            ApplySimulationTime(_simTimeSec);
        }

        if (!_hasFittedCameraOnce)
        {
            ResetCamera(centerX, Math.Max(bobbin.WindowWidth, maxFlangeRadius * 2.0));
            _hasFittedCameraOnce = true;
        }
    }

    public void SetSpeedMultiplier(double multiplier)
    {
        _speedMultiplier = Math.Max(0.1, multiplier);
    }

    public void SetLiveMode(bool live)
    {
        IsLiveMode = live;
        if (live)
            StopPlayback();
        else
            ApplySimulationTime(_simTimeSec);
    }

    public void TogglePlayPause()
    {
        if (IsLiveMode || _totalDurationSec <= 1e-9)
            return;

        if (IsPlaying)
        {
            StopPlayback();
            return;
        }

        // Jeśli animacja stała na końcu (100%), startujemy od początku
        if (_simTimeSec >= _totalDurationSec - 1e-4)
            _simTimeSec = 0.0;

        IsPlaying = true;
        _frameWatch.Restart();
    }

    public void ResetAnimation()
    {
        StopPlayback();
        _simTimeSec = 0.0;
        if (!IsLiveMode)
            ApplySimulationTime(0.0);
    }

    public void SeekNormalized(double normalized01)
    {
        if (IsLiveMode || _totalDurationSec <= 1e-9)
            return;

        double clamped = Math.Clamp(normalized01, 0.0, 1.0);
        _simTimeSec = clamped * _totalDurationSec;
        ApplySimulationTime(_simTimeSec);
    }

    public void UpdateLivePose(double xMm, double yTurns)
    {
        if (!IsLiveMode)
            return;

        int visiblePoints = FindPointCountForTurns(yTurns);
        ApplyPose(xMm, yTurns, visiblePoints);
    }

    private void StopPlayback()
    {
        IsPlaying = false;
        _frameWatch.Stop();
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (!IsPlaying || IsLiveMode || _totalDurationSec <= 1e-9)
            return;

        double dt = _frameWatch.Elapsed.TotalSeconds;
        _frameWatch.Restart();

        // Ochrona przed skokiem po zawieszeniu okna
        if (dt > 0.1) dt = 0.1;

        _simTimeSec += dt * _speedMultiplier;
        if (_simTimeSec >= _totalDurationSec)
        {
            _simTimeSec = _totalDurationSec;
            StopPlayback();
        }

        ApplySimulationTime(_simTimeSec);
    }

    private void ApplySimulationTime(double tSec)
    {
        if (_timeline.Count == 0)
        {
            ApplyPose(_startOffsetX, 0.0, 0);
            ProgressChanged?.Invoke(0.0, 0.0, 0.0);
            return;
        }

        double currX = _startOffsetX;
        double currY = 0.0;
        int visiblePoints = 0;

        if (tSec <= 0.0)
        {
            var first = _timeline[0].Segment;
            currX = first.StartX;
            currY = first.StartY;
            visiblePoints = 0;
        }
        else if (tSec >= _totalDurationSec)
        {
            var last = _timeline[^1].Segment;
            currX = last.EndX;
            currY = last.EndY;
            visiblePoints = _wirePoints.Length;
        }
        else
        {
            int idx = FindSegmentIndexByTime(tSec);
            var frame = _timeline[idx];
            double dur = frame.EndTime - frame.StartTime;
            double frac = dur > 1e-9 ? Math.Clamp((tSec - frame.StartTime) / dur, 0.0, 1.0) : 1.0;

            currX = frame.Segment.StartX + (frame.Segment.EndX - frame.Segment.StartX) * frac;
            currY = frame.Segment.StartY + (frame.Segment.EndY - frame.Segment.StartY) * frac;
            visiblePoints = frame.StartPointIndex + (int)((frame.EndPointIndex - frame.StartPointIndex) * frac);
        }

        ApplyPose(currX, currY, visiblePoints);

        double progress01 = _totalDurationSec > 1e-9 ? Math.Clamp(tSec / _totalDurationSec, 0.0, 1.0) : 0.0;
        ProgressChanged?.Invoke(progress01, tSec, _totalDurationSec);
    }

    private void ApplyPose(double xMm, double yTurns, int visiblePointCount)
    {
        // Ujemny kąt obrotu utrzymuje bieżący punkt nawoju naprzeciw prowadnika (+Y)
        _bobbinRotation.Angle = -yTurns * 360.0;
        _guideTranslateTransform.OffsetX = xMm;

        int clampedCount = Math.Clamp(visiblePointCount, 0, _wirePoints.Length);
        UpdateWireVisual(clampedCount);
        UpdateFeedWireVisual(xMm, clampedCount);
    }

    private void UpdateWireVisual(int pointCount)
    {
        if (pointCount == _lastRenderedPointCount)
            return;

        _lastRenderedPointCount = pointCount;

        if (pointCount < 2)
        {
            _wireVisual.Points = null;
            return;
        }

        int segmentCount = pointCount - 1;
        var col = new Point3DCollection(segmentCount * 2);
        for (int i = 0; i < segmentCount; i++)
        {
            col.Add(_wirePoints[i]);
            col.Add(_wirePoints[i + 1]);
        }

        col.Freeze();
        _wireVisual.Points = col;
    }

    private void UpdateFeedWireVisual(double guideX, int visiblePointCount)
    {
        if (visiblePointCount < 1 || _wirePoints.Length == 0)
        {
            _feedWireVisual.Points = null;
            return;
        }

        Point3D localTip = _wirePoints[Math.Min(visiblePointCount - 1, _wirePoints.Length - 1)];
        Point3D worldTip = _bobbinRotationTransform.Transform(localTip);
        Point3D nozzle = new(guideX, _guideNozzleY, 0.0);

        var col = new Point3DCollection(2) { nozzle, worldTip };
        col.Freeze();
        _feedWireVisual.Points = col;
    }

    private int FindSegmentIndexByTime(double tSec)
    {
        int lo = 0;
        int hi = _timeline.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            var f = _timeline[mid];
            if (tSec < f.StartTime)
                hi = mid - 1;
            else if (tSec > f.EndTime)
                lo = mid + 1;
            else
                return mid;
        }
        return Math.Clamp(lo, 0, _timeline.Count - 1);
    }

    private int FindPointCountForTurns(double yTurns)
    {
        if (_timeline.Count == 0 || yTurns <= 0.0)
            return 0;

        foreach (var frame in _timeline)
        {
            if (!frame.Segment.IsWindingMove)
                continue;

            double minY = Math.Min(frame.Segment.StartY, frame.Segment.EndY);
            double maxY = Math.Max(frame.Segment.StartY, frame.Segment.EndY);
            if (yTurns >= minY && yTurns <= maxY)
            {
                double span = maxY - minY;
                double frac = span > 1e-9 ? Math.Clamp((yTurns - minY) / span, 0.0, 1.0) : 1.0;
                return frame.StartPointIndex + (int)((frame.EndPointIndex - frame.StartPointIndex) * frac);
            }
        }

        var last = _timeline[^1].Segment;
        return yTurns >= last.EndY ? _wirePoints.Length : 0;
    }

    private void ResetCamera(double centerX, double span)
    {
        double dist = Math.Max(55.0, span * 2.1);
        _viewport.Camera = new PerspectiveCamera
        {
            Position = new Point3D(centerX + dist * 0.55, dist * 1.15, dist * 0.55),
            LookDirection = new Vector3D(-dist * 0.55, -dist * 1.15, -dist * 0.55),
            UpDirection = new Vector3D(0, 0, 1),
            FieldOfView = 42
        };
    }

    // =========================================================================
    // BUDOWANIE SIATEK 3D (KARKAS, WAŁEK, ZNACZNIK OBROTU, PROWADNIK)
    // =========================================================================

    private double BuildBobbinModel(IBobbinGeometry bobbin, double startX)
    {
        var group = new Model3DGroup();
        var bodyMesh = new MeshGeometry3D();
        var shaftMesh = new MeshGeometry3D();
        var markerMesh = new MeshGeometry3D();

        double windowW = bobbin.WindowWidth;
        double flangeT;
        double maxFlangeRadius;

        if (bobbin is RoundBobbin rb)
        {
            flangeT = Math.Max(0.2, rb.FlangeThickness);
            double coreR = rb.CoreDiameter * 0.5;
            double flangeR = rb.FlangeDiameter * 0.5;
            maxFlangeRadius = flangeR;

            var coreRing = BuildCircleContour(coreR, 40);
            var flangeRing = BuildCircleContour(flangeR, 40);

            AddExtrudedPrismX(bodyMesh, coreRing, startX, startX + windowW);
            AddExtrudedPrismX(bodyMesh, flangeRing, startX - flangeT, startX);
            AddExtrudedPrismX(bodyMesh, flangeRing, startX + windowW, startX + windowW + flangeT);
        }
        else if (bobbin is SquareBobbin sb)
        {
            flangeT = Math.Max(0.2, sb.FlangeThickness);
            double flangeW = sb.CoreWidth + (2.0 * sb.MaxBuildHeight);
            double flangeH = sb.CoreHeight + (2.0 * sb.MaxBuildHeight);
            double flangeCornerR = sb.CornerRadius + sb.MaxBuildHeight;
            maxFlangeRadius = Math.Sqrt((flangeW * flangeW) + (flangeH * flangeH)) * 0.5;

            var coreRing = BuildRoundedRectContour(sb.CoreWidth, sb.CoreHeight, sb.CornerRadius);
            var flangeRing = BuildRoundedRectContour(flangeW, flangeH, flangeCornerR);

            AddExtrudedPrismX(bodyMesh, coreRing, startX, startX + windowW);
            AddExtrudedPrismX(bodyMesh, flangeRing, startX - flangeT, startX);
            AddExtrudedPrismX(bodyMesh, flangeRing, startX + windowW, startX + windowW + flangeT);
        }
        else
        {
            flangeT = 1.5;
            maxFlangeRadius = 20.0;
        }

        // Wałek wrzeciona przechodzący przez karkas
        double shaftR = Math.Clamp(maxFlangeRadius * 0.14, 1.5, 4.0);
        var shaftRing = BuildCircleContour(shaftR, 20);
        AddExtrudedPrismX(shaftMesh, shaftRing, startX - flangeT - 12.0, startX + windowW + flangeT + 12.0);

        // Czerwony znacznik obrotu na zewnętrznej ściance kołnierza (ułatwia obserwację obrotów)
        double markLen = maxFlangeRadius * 0.85;
        double markHalfW = Math.Max(0.6, maxFlangeRadius * 0.05);
        var markerContour = new List<(double y, double z)>
        {
            (0.0, -markHalfW),
            (markLen, -markHalfW),
            (markLen, markHalfW),
            (0.0, markHalfW)
        };
        AddExtrudedPrismX(markerMesh, markerContour, startX + windowW + flangeT, startX + windowW + flangeT + 0.5);

        bodyMesh.Freeze();
        shaftMesh.Freeze();
        markerMesh.Freeze();

        group.Children.Add(CreateSolidModel(bodyMesh, Color.FromRgb(185, 195, 208)));
        group.Children.Add(CreateSolidModel(shaftMesh, Color.FromRgb(85, 92, 102)));
        group.Children.Add(CreateSolidModel(markerMesh, Color.FromRgb(220, 65, 55)));

        _bobbinVisual.Content = group;
        return maxFlangeRadius;
    }

    private void BuildGuideModel(double nozzleY)
    {
        var group = new Model3DGroup();
        var nozzleMesh = new MeshGeometry3D();

        // Sam stożek dyszy skierowany od +Y w stronę osi karkasu
        AddConeAlongY(nozzleMesh, tipY: nozzleY, baseY: nozzleY + 11.0, baseRadius: 2.6, segments: 20);
        nozzleMesh.Freeze();

        group.Children.Add(CreateSolidModel(nozzleMesh, Color.FromRgb(235, 179, 52)));
        _guideVisual.Content = group;
    }

    private static GeometryModel3D CreateSolidModel(MeshGeometry3D mesh, Color color)
    {
        var matGroup = new MaterialGroup();
        matGroup.Children.Add(new DiffuseMaterial(new SolidColorBrush(color)));
        matGroup.Children.Add(new SpecularMaterial(new SolidColorBrush(Color.FromArgb(120, 255, 255, 255)), 40));
        matGroup.Freeze();

        return new GeometryModel3D
        {
            Geometry = mesh,
            Material = matGroup,
            BackMaterial = matGroup
        };
    }

    private static List<(double y, double z)> BuildCircleContour(double radius, int segments)
    {
        var pts = new List<(double y, double z)>(segments);
        for (int i = 0; i < segments; i++)
        {
            double a = (2.0 * Math.PI * i) / segments;
            pts.Add((radius * Math.Cos(a), radius * Math.Sin(a)));
        }
        return pts;
    }

    private static List<(double y, double z)> BuildRoundedRectContour(double width, double height, double cornerRadius)
    {
        double hx = width * 0.5;
        double hy = height * 0.5;
        double rc = Math.Clamp(cornerRadius, 0.0, Math.Min(hx, hy));

        if (rc <= 1e-4)
        {
            return
            [
                ( hx,  hy),
                (-hx,  hy),
                (-hx, -hy),
                ( hx, -hy)
            ];
        }

        double bx = hx - rc;
        double by = hy - rc;
        const int arcSteps = 6;
        var pts = new List<(double y, double z)>(arcSteps * 4 + 4);

        (double cy, double cz, double startAngle)[] corners =
        [
            ( bx,  by, 0.0),
            (-bx,  by, Math.PI * 0.5),
            (-bx, -by, Math.PI),
            ( bx, -by, Math.PI * 1.5)
        ];

        foreach (var (cy, cz, startAngle) in corners)
        {
            for (int i = 0; i <= arcSteps; i++)
            {
                double a = startAngle + (Math.PI * 0.5 * i / arcSteps);
                pts.Add((cy + rc * Math.Cos(a), cz + rc * Math.Sin(a)));
            }
        }

        return pts;
    }

    private static void AddExtrudedPrismX(MeshGeometry3D mesh, IReadOnlyList<(double y, double z)> contour, double x0, double x1)
    {
        int n = contour.Count;
        if (n < 3) return;

        // 1. Ściany boczne
        int sideBase = mesh.Positions.Count;
        for (int i = 0; i < n; i++)
        {
            mesh.Positions.Add(new Point3D(x0, contour[i].y, contour[i].z));
            mesh.Positions.Add(new Point3D(x1, contour[i].y, contour[i].z));
        }

        for (int i = 0; i < n; i++)
        {
            int next = (i + 1) % n;
            int p0 = sideBase + (i * 2);
            int q0 = p0 + 1;
            int p1 = sideBase + (next * 2);
            int q1 = p1 + 1;

            mesh.TriangleIndices.Add(p0);
            mesh.TriangleIndices.Add(p1);
            mesh.TriangleIndices.Add(q1);

            mesh.TriangleIndices.Add(p0);
            mesh.TriangleIndices.Add(q1);
            mesh.TriangleIndices.Add(q0);
        }

        // 2. Ścianka lewa (x0, normalna -X)
        int leftCenter = mesh.Positions.Count;
        mesh.Positions.Add(new Point3D(x0, 0, 0));
        int leftRing = mesh.Positions.Count;
        for (int i = 0; i < n; i++)
            mesh.Positions.Add(new Point3D(x0, contour[i].y, contour[i].z));

        for (int i = 0; i < n; i++)
        {
            int next = (i + 1) % n;
            mesh.TriangleIndices.Add(leftCenter);
            mesh.TriangleIndices.Add(leftRing + next);
            mesh.TriangleIndices.Add(leftRing + i);
        }

        // 3. Ścianka prawa (x1, normalna +X)
        int rightCenter = mesh.Positions.Count;
        mesh.Positions.Add(new Point3D(x1, 0, 0));
        int rightRing = mesh.Positions.Count;
        for (int i = 0; i < n; i++)
            mesh.Positions.Add(new Point3D(x1, contour[i].y, contour[i].z));

        for (int i = 0; i < n; i++)
        {
            int next = (i + 1) % n;
            mesh.TriangleIndices.Add(rightCenter);
            mesh.TriangleIndices.Add(rightRing + i);
            mesh.TriangleIndices.Add(rightRing + next);
        }
    }

    private static void AddConeAlongY(MeshGeometry3D mesh, double tipY, double baseY, double baseRadius, int segments)
    {
        int tipIdx = mesh.Positions.Count;
        mesh.Positions.Add(new Point3D(0, tipY, 0));

        int ringStart = mesh.Positions.Count;
        for (int i = 0; i < segments; i++)
        {
            double a = (2.0 * Math.PI * i) / segments;
            mesh.Positions.Add(new Point3D(baseRadius * Math.Cos(a), baseY, baseRadius * Math.Sin(a)));
        }

        int baseCenter = mesh.Positions.Count;
        mesh.Positions.Add(new Point3D(0, baseY, 0));

        for (int i = 0; i < segments; i++)
        {
            int next = (i + 1) % segments;

            mesh.TriangleIndices.Add(tipIdx);
            mesh.TriangleIndices.Add(ringStart + i);
            mesh.TriangleIndices.Add(ringStart + next);

            mesh.TriangleIndices.Add(baseCenter);
            mesh.TriangleIndices.Add(ringStart + next);
            mesh.TriangleIndices.Add(ringStart + i);
        }
    }

    public void Dispose()
    {
        StopPlayback();
        CompositionTarget.Rendering -= OnCompositionRendering;
    }
}