namespace Winder.Core.Geometry;

public sealed class SquareBobbin : IBobbinGeometry
{
    public double WindowWidth { get; }
    public double CoreWidth { get; }
    public double CoreHeight { get; }
    public double CornerRadius { get; }
    public double FlangeThickness { get; }
    public double MaxBuildHeight { get; }
    public bool RequiresVelocityModulation => true;
    private readonly double _cx, _cy;
    public SquareBobbin(double coreWidth, double coreHeight, double windowWidth, double maxBuildHeight, double cornerRadius = 0.5, double flangeThickness = 1.5)
    {
        if (coreWidth <= 0)
            throw new ArgumentException("Szerokość rdzenia nie może być ujemnych", nameof(coreWidth));
        if (coreHeight <= 0)
            throw new ArgumentException("Wysokość rdzenia nie może być ujemnych", nameof(coreHeight));
        if (cornerRadius < 0 || cornerRadius > Math.Min(coreWidth, coreHeight) / 2.0)
            throw new ArgumentException($"promień zaokrąglenia rogów {cornerRadius} jest nieprawidłowy", nameof(cornerRadius));
        if (windowWidth <= 0 || maxBuildHeight <= 0 || flangeThickness < 0)
            throw new ArgumentException("Wymiary karkasu nie mogą być ujemne");
        WindowWidth = windowWidth;
        CoreWidth = coreWidth;
        CoreHeight = coreHeight;
        CornerRadius = cornerRadius;
        FlangeThickness = flangeThickness;
        MaxBuildHeight = maxBuildHeight;
        _cx = (coreWidth / 2.0) - cornerRadius;
        _cy = (coreHeight / 2.0) - cornerRadius;
    }

    public double GetRadius(double thetaRad, double layerHeightOffset)
    {
        double u = Math.Abs(Math.Cos(thetaRad));
        double v = Math.Abs(Math.Sin(thetaRad));
        double rLayer = CornerRadius + layerHeightOffset;
        double halfW = _cx + rLayer, halfH = _cy + rLayer;
        double rWallX, rWallY;
        if (u > 1e-12)
        {
            rWallX = halfW / u;
            if (rWallX * v <= _cy)
                return rWallX;
        }
        if (v > 1e-12)
        {
            rWallY = halfH / v;
            if (rWallY * u <= _cx)
                return rWallY;
        }
        double b = (u * _cx) + (v * _cy);
        double c = (_cx * _cx) + (_cy * _cy) - (rLayer * rLayer);
        double delta = Math.Max(0.0, (b * b) - c);
        return b + Math.Sqrt(delta);
    }

    public double GetLayerPerimeter(double layerHeightOffset)
    {
        double rLayer = CornerRadius + layerHeightOffset;
        return (4.0 * _cx) + (4.0 * _cy) + (2.0 * Math.PI * rLayer);
    }
}
