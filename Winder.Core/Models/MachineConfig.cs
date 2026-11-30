namespace Winder.Core.Models;

/// <summary>
/// Stałe parametry fizyczne nawijarki, Ustawiane raz lub po zmianie ustawień.
/// </summary>
public sealed record MachineConfig
{
    public double MaxSpeedX { get; init; } = 12.0;
    public double MaxSpeedY { get; init; } = 8.0;
    public double StepsPerMmX { get; init; } = 50.0;
    public double StepsPerRotationY { get; init; } = 200.0;
    public int Microsteps { get; init; } = 16;
    public int CommandBufferCapacity { get; init; } = 512;
    public int MaxGcodeLineBytes { get; init; } = 63;
    public BrakeProfile Brake { get; init; } = new BrakeProfile();
    public double MaxSpindleRpm => MaxSpeedY;
    public int rampSteps { get; init; } = 600;
    public int chunkSize { get; init; } = 25;
    public double vMin { get; init; } = 0.02;
}
