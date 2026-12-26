namespace FanPilot.Service.Control;

public sealed class ControlStatus
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public required string SensorName { get; init; }
    public required string HardwareName { get; init; }
    /// <summary>Configured mode in the active profile: default | manual | curve.</summary>
    public required string Mode { get; init; }
    /// <summary>What is actually happening: bios | paused | manual | curve | cool | safety | boost | calibrating | sensor-lost.</summary>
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
    /// <summary>The fixed speed on BIOS of a device without an automatic mode, once FanPilot has controlled it.</summary>
    public double? RestPercent { get; init; }
    /// <summary>no-rpm: driven, but no speed was ever read here. no-reaction: spins, but Identify could not change its speed.</summary>
    public string? Issue { get; init; }
    /// <summary>Treated as a pump: never tested or run by Keep Cool below 60 %.</summary>
    public bool Pump { get; init; }
    /// <summary>Fans without an output of their own that follow this one.</summary>
    public List<string> FollowerFanIds { get; init; } = [];
}

public sealed class CurveLive
{
    public double? Temp { get; init; }
    public double? Output { get; init; }
    public bool SensorLost { get; init; }
}

public sealed class KeepCoolStatus
{
    /// <summary>Number of fans Keep Cool is driving.</summary>
    public int Fans { get; init; }
    public List<CoolPartStatus> Parts { get; init; } = [];
    /// <summary>Fan being tested to learn how much it matters, if any.</summary>
    public string? Testing { get; init; }
    /// <summary>A cool graphics card is running its own fans for now, so it can stop them.</summary>
    public bool Resting { get; init; }
}

public sealed class CoolPartStatus
{
    public required string Name { get; init; }
    public required string SensorId { get; init; }
    /// <summary>Smoothed, °C.</summary>
    public double Temp { get; init; }
    /// <summary>Target zone: the top third of the cool range.</summary>
    public double From { get; init; }
    public double To { get; init; }
    /// <summary>When above the zone: what running every fan at full speed would reach.</summary>
    public double? AtFullSpeed { get; init; }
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
    public bool Notify { get; init; }
}

/// <summary>Something that goes on being wrong. Level and kind as in the event log.</summary>
public sealed record Problem(string Level, string Kind, string Message);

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
