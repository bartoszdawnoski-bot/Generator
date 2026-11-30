using System.Numerics;

namespace Winder.Core.Geometry;
/// <summary>
/// Opisuje fizyczny kształt karkasu. Udostępnia szerokość okna (WindowWidth),
/// maksymalną wysokość uzwojenia (MaxBuildHeight) oraz 
/// liczy obwód warstwy (GetLayerPerimeter) na dowolnej wysokości nad rdzeniem.
/// </summary>
public interface IBobbinGeometry
{
    /// <summary>
    /// Szerokość wewnętrzna między kołnierzami [mm]
    /// </summary>
    double WindowWidth { get; }
    /// <summary>
    /// Grubość pojedynczego kołnierza [mm]
    /// </summary>
    double FlangeThickness { get; }
    /// <summary>
    /// Wysokość kołnierza nad rdzeniem [mm]
    /// </summary>
    double MaxBuildHeight { get; }
    double TotalLength => WindowWidth + (2.0 * FlangeThickness);
    bool RequiresVelocityModulation { get; }
    double GetRadius(double thetaRad, double layerHeightOffsetMm);
    double GetLayerPerimeter(double layerHeightOffsetMm);
    Vector3 GetPoint3D(double xMm, double thetaRad, double layerHeightOffsetMm)
    {
        double r = GetRadius(thetaRad, layerHeightOffsetMm);
        return new Vector3(
            (float)xMm,
            (float)(r * Math.Cos(thetaRad)),
            (float)(r * Math.Sin(thetaRad)));
    }
}
