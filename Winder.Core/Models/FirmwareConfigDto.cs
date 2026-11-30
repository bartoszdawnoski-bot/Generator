using System.Text.Json;
using System.Text.Json.Serialization;

namespace Winder.Core.Models;

public class FirmwareConfigDto
{
    [JsonPropertyName("max_speed_x")]
    public double MaxSpeedX { get; init; } = 12.0;
    [JsonPropertyName("max_speed_Y")]
    public double MaxSpeedY { get; init; } = 8.0;
    [JsonPropertyName("max_z")]
    public double MaxZ { get; init; } = 1500.0;
    [JsonPropertyName("steps_mm")]
    public double stepsMm { get; init; } = 50.0;
    [JsonPropertyName("steps_rot")]
    public double stepsRot{ get; init; } = 200.0;
    [JsonPropertyName("curr_x")]
    public double currX { get; init; } = 2000.0;
    [JsonPropertyName("curr_y")]
    public double currY { get; init; } = 2000.0;
    [JsonPropertyName("ramp_steps")]
    public int rampSteps { get; init; } = 600;
    [JsonPropertyName("chunk_size")]
    public int chunkSize { get; init; } = 25;
    [JsonPropertyName("v_min")]
    public double vMin { get; init; } = 0.02;
    [JsonPropertyName("micro_steps")]
    public int microSteps { get; init; } = 16;

    public MachineConfig ToMachineConfig()
    {
        return new MachineConfig
        {
            MaxSpeedX = this.MaxSpeedX,
            MaxSpeedY = this.MaxSpeedY,
            StepsPerMmX = stepsMm,
            StepsPerRotationY = stepsRot,
            Microsteps = microSteps,
            Brake = new BrakeProfile
            {
                MaxCurrentMa = MaxZ
            },
            rampSteps = this.rampSteps,
            chunkSize = this.chunkSize,
            vMin = this.vMin
        };
    }
}
