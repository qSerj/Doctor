namespace PsDoctor.Core.Observation;

public sealed record DiskTelemetrySettings(string? Directory = null, int[]? Disks = null, bool AutoCapture = false, bool Enabled = true);

/// <summary>Сводка физических операций Windows за наблюдавшуюся часть интервала.</summary>
public sealed record DiskMinute(int Disk, DateTimeOffset At, double Seconds, long ReadBytes, long WriteBytes,
    long ReadOps, long WriteOps, double PeakWriteBytesPerSecond, int Missing, int Samples,
    double? BusySeconds = null, double? BusySampleSeconds = null);

public sealed record DiskTelemetrySnapshot(string Computer, string State, string? Error,
    int[] Disks, DiskMinute[] Minutes, DateTimeOffset AsOf, DiskCaptureResult[]? Captures = null,
    bool CanCapture = false, bool AutoCapture = false, string? ProcessState = null, string? ProcessError = null);

public sealed record DiskCaptureRequest(int Disk, int Seconds);

public sealed record DiskCaptureResult(string Id, int Disk, DateTimeOffset At, string State, string Origin,
    string? Reason = null, double Seconds = 0, long Lost = 0, long WriteBytes = 0, long WriteOps = 0,
    long UnknownProcessBytes = 0, long UnknownFileBytes = 0, long UnrankedBytes = 0,
    DiskCaptureWrite[]? Processes = null, DiskCaptureWrite[]? Files = null, DiskWriteSecond[]? Timeline = null);

public sealed record DiskCaptureWrite(int Pid, string Process, string? Path, long Bytes, long Operations,
    string? ImagePath = null, string? CommandLine = null, DateTimeOffset? StartedAt = null, int? ParentPid = null);

public sealed record DiskWriteSecond(DateTimeOffset At, long Bytes, long Operations);

public static class DiskTelemetryStates
{
    public const string Disabled = "disabled";
    public const string Waiting = "waiting";
    public const string Recording = "recording";
    public const string Unavailable = "unavailable";
}
