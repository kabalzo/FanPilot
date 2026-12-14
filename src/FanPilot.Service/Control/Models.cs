namespace FanPilot.Service.Control;

public sealed class ControlStatus
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string SensorName { get; init; }
    public required string HardwareName { get; init; }
    /// <summary>Configured mode in the active profile: default | manual | curve.</summary>
    public required string Mode { get; init; }
    /// <summary>What is actually happening: bios | paused | manual | curve | safety | boost | calibrating | sensor-lost.</summary>
    public required string State { get; init; }
    public double? Percent { get; init; }
    public double? Target { get; init; }
    public string? CurveId { get; init; }
    public string? PairedFanId { get; init; }
    public bool PairGuessed { get; init; }
    public double? Rpm { get; init; }
    public double HwMin { get; init; }
    public double HwMax { get; init; }
    public bool Stalled { get; init; }
}

public sealed class CurveLive
{
    public double? Temp { get; init; }
    public double? Output { get; init; }
    public bool SensorLost { get; init; }
}

public sealed class SafetyStatus
{
    public bool Active { get; init; }
    public string? Reason { get; init; }
    public DateTimeOffset? Since { get; init; }
}

public sealed class ActiveAlert
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string SensorId { get; init; }
    public required string Level { get; init; }
    public required string Message { get; init; }
    public double? Value { get; init; }
    public DateTimeOffset Since { get; init; }
}

public sealed class JobStatus
{
    public required string Id { get; init; }
    public required string Kind { get; init; }
    public required string ControlId { get; init; }
    public required string ControlName { get; init; }
    public required string State { get; init; }   // running | done | failed | cancelled
    public string? Message { get; init; }
    public int Step { get; init; }
    public int TotalSteps { get; init; }
    public double Percent { get; init; }
    public double? Rpm { get; init; }
    public DateTimeOffset Started { get; init; }
    public string? PairedFanId { get; init; }
    public List<Config.CalibrationPoint>? Points { get; init; }
    public double? StopPercent { get; init; }
    public double? StartPercent { get; init; }
    /// <summary>Set when this job is one step of "identify all" / "calibrate all".</summary>
    public string? BatchKind { get; init; }
    public int BatchIndex { get; init; }
    public int BatchTotal { get; init; }
}
