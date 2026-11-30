namespace Winder.Core.Geometry;

public sealed class RoundBobbin : IBobbinGeometry
{
    public double WindowWidth { get; }
    public double CoreDiameter { get; }
    public double FlangeDiameter { get; }
    public double FlangeThickness { get; }

    public double MaxBuildHeight => (FlangeDiameter - CoreDiameter) / 2.0;
    public bool RequiresVelocityModulation => false;

    public RoundBobbin (double coreDiameter, double flangeDiameter, double windowWidth, double flangeThickness = 1.5)
    {
        if(coreDiameter <= 0 || flangeDiameter <= coreDiameter)  
            throw new ArgumentException("Kołnierz musi być większy niż rdzeń", nameof(coreDiameter));
        if(windowWidth <= 0 || flangeThickness < 0)
            throw new ArgumentException( "Wymiary karkasu nie mogą być ujemne", nameof(windowWidth));
        
        CoreDiameter = coreDiameter;
        WindowWidth = windowWidth;
        FlangeDiameter = flangeDiameter;
        FlangeThickness = flangeThickness;
    }
    public double GetRadius(double thetaRad, double layerHeightOffset) => (CoreDiameter / 2) + layerHeightOffset;
    public double GetLayerPerimeter(double layerHeightOffset) => 2.0 * Math.PI * GetRadius(0, layerHeightOffset);

}
