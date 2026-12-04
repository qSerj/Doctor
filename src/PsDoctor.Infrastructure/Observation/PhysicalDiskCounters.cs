using System.Globalization;
using System.Management;
using System.Runtime.Versioning;

namespace PsDoctor.Infrastructure.Observation;

public sealed record PhysicalDiskCounters(long ReadBytes, long WrittenBytes, long Reads, long Writes,
    ulong? Idle = null, ulong? IdleBase = null)
{
    [SupportedOSPlatform("windows")]
    public static Dictionary<int, PhysicalDiskCounters> Read()
    {
        const string query = "SELECT Name, DiskReadBytesPersec, DiskWriteBytesPersec, DiskReadsPersec, DiskWritesPersec, "
            + "PercentIdleTime, PercentIdleTime_Base "
            + "FROM Win32_PerfRawData_PerfDisk_PhysicalDisk";
        using var search = new ManagementObjectSearcher(query);
        search.Options.Timeout = TimeSpan.FromSeconds(4);
        var disks = new Dictionary<int, PhysicalDiskCounters>();
        using var results = search.Get();
        foreach (var item in results)
        {
            using (item)
            {
                if (item["Name"] is not string name) continue;
                var separator = name.IndexOf(' ');
                if (!int.TryParse(separator < 0 ? name.AsSpan() : name.AsSpan(0, separator),
                        NumberStyles.None, CultureInfo.InvariantCulture, out var number)) continue;
                if (item["DiskReadBytesPersec"] is not ulong readBytes || item["DiskWriteBytesPersec"] is not ulong writtenBytes
                    || item["DiskReadsPersec"] is not uint reads || item["DiskWritesPersec"] is not uint writes
                    || readBytes > long.MaxValue || writtenBytes > long.MaxValue) continue;
                disks[number] = new PhysicalDiskCounters((long)readBytes, (long)writtenBytes, reads, writes,
                    item["PercentIdleTime"] as ulong?, item["PercentIdleTime_Base"] as ulong?);
            }
        }
        return disks;
    }

    public PhysicalDiskDelta? Since(PhysicalDiskCounters previous)
    {
        if (ReadBytes < previous.ReadBytes || WrittenBytes < previous.WrittenBytes || Reads < previous.Reads || Writes < previous.Writes)
            return null;
        double? busyFraction = null;
        if (Idle is { } idle && previous.Idle is { } beforeIdle && idle >= beforeIdle &&
            IdleBase is { } idleBase && previous.IdleBase is { } beforeBase && idleBase > beforeBase &&
            idle - beforeIdle <= idleBase - beforeBase)
            busyFraction = 1 - (idle - beforeIdle) / (double)(idleBase - beforeBase);
        return new PhysicalDiskDelta(ReadBytes - previous.ReadBytes, WrittenBytes - previous.WrittenBytes,
            Reads - previous.Reads, Writes - previous.Writes, busyFraction);
    }
}

public sealed record PhysicalDiskDelta(long ReadBytes, long WrittenBytes, long Reads, long Writes, double? BusyFraction);
