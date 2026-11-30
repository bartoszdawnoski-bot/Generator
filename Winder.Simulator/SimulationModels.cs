using Winder.Core.Models;

namespace Winder.Simulator;

/// <summary>
/// Punkt 3D w milimetrach (X = oś wzdłuż karkasu, Y/Z = płaszczyzna obrotu wrzeciona).
/// </summary>
public readonly record struct SimPoint3D(double X, double Y, double Z);

/// <summary>
/// Parametry kinematyczne odpowiadające strukturze MachineSettings / factor w gcode.cpp.
/// </summary>
public sealed class SimMachineLimits
{
    public double MaxSpeedXMmPerSec { get; init; } = 12.0;    // config.json: max_speed_x [mm/s]
    public double MaxSpeedYRotPerSec { get; init; } = 8.0;    // config.json: max_speed_y [obr/s] = 480 RPM
    public double MaxBrakeCurrentMa { get; init; } = 1500.0;  // config.json: max_z [mA]
    public int MaxLineBytes { get; init; } = 63;               // limit pakietu WebSocket

    public static SimMachineLimits FromMachineConfig(MachineConfig config)
    {
        return new SimMachineLimits
        {
            MaxLineBytes = config.MaxGcodeLineBytes,
            MaxSpeedXMmPerSec = config.MaxSpeedX,
            MaxSpeedYRotPerSec = config.MaxSpeedY,
            MaxBrakeCurrentMa = config.Brake.MaxCurrentMa
        };
    }
}

/// <summary>
/// Pojedynczy wykonany odcinek ruchu G0/G1 (lub zmiana samego naciągu Z).
/// </summary>
public sealed record SimSegment(
    int LineNumber,
    string RawCommand,
    double StartX,
    double EndX,
    double StartY,
    double EndY,
    double StartTensionGrams,
    double EndTensionGrams,
    double BrakeCurrentMa,
    double Feedrate,
    double VxMmPerSec,
    double VyRpm,
    double DurationSec,
    bool SpeedClamped,
    bool IsWindingMove
);

/// <summary>
/// Kompletny raport z symulacji programu G-code.
/// </summary>
public sealed class SimulationResult
{
    public List<SimSegment> Segments { get; } = new();
    public List<string> Warnings { get; } = new();

    public double TotalDurationSec { get; internal set; }
    public double TotalTurns { get; internal set; }
    public double MinX { get; internal set; }
    public double MaxX { get; internal set; }
    public double MaxTensionGrams { get; internal set; }
    public double MaxBrakeCurrentMa { get; internal set; }
    public int ClampedMovesCount { get; internal set; }
    public bool EndedWithMotorsDisabled { get; internal set; }
}