namespace Winder.Simulator;

/// <summary>
/// Geometria rdzenia karkasu do odtworzenia trajektorii 3D drutu.
/// Dla okrągłego: IsSquare = false, CoreWidthMm = CoreHeightMm = średnica rdzenia.
/// Dla kwadratowego/prostokątnego: IsSquare = true, CoreWidthMm / CoreHeightMm = wymiary rdzenia.
/// </summary>
public sealed record BobbinProfile3D(
    bool IsSquare,
    double CoreWidthMm,
    double CoreHeightMm,
    double CornerRadiusMm,
    double WireOuterDiameterMm
);

public sealed record WirePath3DResult(
    List<SimPoint3D> Points,
    double EstimatedWireLengthMm,
    int DetectedLayers
);

public sealed class WirePath3DBuilder
{
    /// <summary>
    /// Buduje polilinię 3D na podstawie samych ruchów roboczych z symulacji G-code.
    /// Kolejne warstwy wykrywa automatycznie po zmianie kierunku osi X podczas nawijania.
    /// </summary>
    public WirePath3DResult Build(SimulationResult simulation, BobbinProfile3D profile, int pointsPerTurn = 36)
    {
        if (pointsPerTurn < 4) pointsPerTurn = 4;

        var points = new List<SimPoint3D>();
        double wireLengthMm = 0.0;

        int layerIndex = 0;
        int lastWindingDir = 0;
        bool hasAnyWinding = false;

        foreach (var seg in simulation.Segments)
        {
            if (!seg.IsWindingMove)
                continue;

            hasAnyWinding = true;

            double dx = seg.EndX - seg.StartX;
            double dy = seg.EndY - seg.StartY;

            // Wykrycie zmiany warstwy po odwróceniu kierunku posuwu X podczas nawijania
            if (Math.Abs(dx) > 1e-6)
            {
                int dir = Math.Sign(dx);
                if (lastWindingDir != 0 && dir != lastWindingDir)
                {
                    layerIndex++;
                }
                lastWindingDir = dir;
            }

            // Promień osi drutu na bieżącej warstwie
            double radialOffset = (layerIndex + 0.5) * profile.WireOuterDiameterMm;

            int steps = Math.Max(1, (int)Math.Ceiling(Math.Abs(dy) * pointsPerTurn));
            int startStep = points.Count == 0 ? 0 : 1;

            for (int s = startStep; s <= steps; s++)
            {
                double t = (double)s / steps;
                double x = seg.StartX + dx * t;
                double yTurns = seg.StartY + dy * t;
                double theta = yTurns * 2.0 * Math.PI;

                double radius = GetRadiusAtAngle(profile, theta, radialOffset);
                var pt = new SimPoint3D(
                    X: x,
                    Y: radius * Math.Cos(theta),
                    Z: radius * Math.Sin(theta)
                );

                if (points.Count > 0)
                {
                    var prev = points[^1];
                    double px = pt.X - prev.X;
                    double py = pt.Y - prev.Y;
                    double pz = pt.Z - prev.Z;
                    wireLengthMm += Math.Sqrt(px * px + py * py + pz * pz);
                }

                points.Add(pt);
            }
        }

        return new WirePath3DResult(
            Points: points,
            EstimatedWireLengthMm: wireLengthMm,
            DetectedLayers: hasAnyWinding ? layerIndex + 1 : 0
        );
    }

    private static double GetRadiusAtAngle(BobbinProfile3D profile, double theta, double radialOffset)
    {
        if (!profile.IsSquare)
        {
            return (profile.CoreWidthMm * 0.5) + radialOffset;
        }

        double hx = profile.CoreWidthMm * 0.5;
        double hy = profile.CoreHeightMm * 0.5;
        double rc = Math.Clamp(profile.CornerRadiusMm, 0.0, Math.Min(hx, hy));

        // Środek łuku narożnika oraz efektywny promień narożnika z narostem warstw
        double bx = hx - rc;
        double by = hy - rc;
        double rCorner = rc + radialOffset;
        double ox = bx + rCorner;
        double oy = by + rCorner;

        double c = Math.Abs(Math.Cos(theta));
        double s = Math.Abs(Math.Sin(theta));

        double tx = c > 1e-9 ? ox / c : double.PositiveInfinity;
        double ty = s > 1e-9 ? oy / s : double.PositiveInfinity;
        double tBox = Math.Min(tx, ty);

        double px = tBox * c;
        double py = tBox * s;

        // Jeśli promień trafia w zaokrąglony narożnik, liczymy dokładne przecięcie z okręgiem narożnika
        if (px > bx && py > by)
        {
            double bProj = (bx * c) + (by * s);
            double disc = (bProj * bProj) - ((bx * bx) + (by * by) - (rCorner * rCorner));
            return bProj + Math.Sqrt(Math.Max(0.0, disc));
        }

        return tBox;
    }
}