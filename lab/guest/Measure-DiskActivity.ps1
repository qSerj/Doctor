# Зонд опыта: сравнение счётчиков дисковой активности Windows.
param(
    [ValidateSet('Control', 'Pdh', 'Cim', 'Process', 'Combined')]
    [string]$Mode = 'Combined',
    [ValidateRange(1, 120)] [int]$IntervalSeconds = 10,
    [ValidateRange(2, 360)] [int]$Samples = 30
)

$ErrorActionPreference = 'Stop'
if (-not $IsWindows) { throw 'Зонд запускается в Windows.' }

Add-Type -TypeDefinition @'
using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Text;
using Microsoft.Win32.SafeHandles;

public static class DiskActivityProbe
{
    [ThreadStatic] private static StringBuilder imagePath;

    [StructLayout(LayoutKind.Sequential)]
    public struct Io
    {
        public ulong ReadOperations, WriteOperations, OtherOperations;
        public ulong ReadBytes, WriteBytes, OtherBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RawCounter
    {
        public uint Status;
        public int TimestampLow, TimestampHigh;
        public long First, Second;
        public uint MultipleCount;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct FormattedCounter
    {
        [FieldOffset(0)] public uint Status;
        [FieldOffset(8)] public double Value;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LastInput
    {
        public uint Size;
        public uint Tick;
    }

    public sealed class ProcessSample
    {
        public int Pid { get; set; }
        public DateTime StartedUtc { get; set; }
        public string Path { get; set; }
        public ulong ReadBytes { get; set; }
        public ulong WriteBytes { get; set; }
        public ulong ReadOperations { get; set; }
        public ulong WriteOperations { get; set; }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int id);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited,
        out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessIoCounters(SafeProcessHandle process, out Io counters);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder path, ref int length);
    [DllImport("user32.dll")]
    private static extern bool GetLastInputInfo(ref LastInput input);

    public static double? InputIdleSeconds()
    {
        var input = new LastInput { Size = (uint)Marshal.SizeOf<LastInput>() };
        return GetLastInputInfo(ref input)
            ? (double?)(unchecked((uint)Environment.TickCount - input.Tick) / 1000.0)
            : null;
    }

    public static Io OwnIo(SafeProcessHandle process)
    {
        if (!GetProcessIoCounters(process, out var io)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return io;
    }

    public static ProcessSample ReadProcess(int id)
    {
        const uint queryLimitedInformation = 0x1000;
        using (var process = OpenProcess(queryLimitedInformation, false, id))
        {
            if (process.IsInvalid || !GetProcessTimes(process, out var created, out _, out _, out _) ||
                !GetProcessIoCounters(process, out var io)) return null;

            if (imagePath == null) imagePath = new StringBuilder(32768);
            imagePath.Clear();
            int length = imagePath.Capacity;
            return new ProcessSample
            {
                Pid = id,
                StartedUtc = DateTime.FromFileTimeUtc(created),
                Path = QueryFullProcessImageNameW(process, 0, imagePath, ref length) ? imagePath.ToString() : null,
                ReadBytes = io.ReadBytes,
                WriteBytes = io.WriteBytes,
                ReadOperations = io.ReadOperations,
                WriteOperations = io.WriteOperations,
            };
        }
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhOpenQueryW(string source, IntPtr userData, out IntPtr query);
    [DllImport("pdh.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint PdhAddEnglishCounterW(IntPtr query, string path, IntPtr userData, out IntPtr counter);
    [DllImport("pdh.dll")]
    private static extern uint PdhCollectQueryData(IntPtr query);
    [DllImport("pdh.dll")]
    private static extern uint PdhGetRawCounterValue(IntPtr counter, out uint type, out RawCounter value);
    [DllImport("pdh.dll")]
    private static extern uint PdhGetFormattedCounterValue(IntPtr counter, uint format, out uint type, out FormattedCounter value);
    [DllImport("pdh.dll")]
    private static extern uint PdhCloseQuery(IntPtr query);

    public sealed class DiskQuery : IDisposable
    {
        private readonly IntPtr query;

        public DiskQuery() => Check(PdhOpenQueryW(null, IntPtr.Zero, out query), "PdhOpenQuery");

        public IntPtr Add(string path)
        {
            Check(PdhAddEnglishCounterW(query, path, IntPtr.Zero, out var counter), path);
            return counter;
        }

        public void Collect() => Check(PdhCollectQueryData(query), "PdhCollectQueryData");

        public static long? Raw(IntPtr counter) =>
            PdhGetRawCounterValue(counter, out _, out var value) == 0 && value.Status <= 1 ? (long?)value.First : null;

        public static double? IdlePercent(IntPtr counter)
        {
            const uint doubleUncapped = 0x8200;
            return PdhGetFormattedCounterValue(counter, doubleUncapped, out _, out var value) == 0 &&
                value.Status <= 1 && value.Value >= 0 && value.Value <= 100 ? (double?)value.Value : null;
        }

        public void Dispose() => PdhCloseQuery(query);

        private static void Check(uint status, string action)
        {
            if (status != 0) throw new InvalidOperationException($"{action}: PDH 0x{status:X8}");
        }
    }
}
'@

$usePdh = $Mode -in 'Pdh', 'Combined'
$useProcess = $Mode -in 'Process', 'Combined'
$diskClass = 'Win32_PerfRawData_PerfDisk_PhysicalDisk'
$diskProperties = 'Name', 'DiskReadBytesPersec', 'DiskWriteBytesPersec', 'DiskReadsPersec', 'DiskWritesPersec', 'PercentIdleTime', 'PercentIdleTime_Base'
$inventory = @(Get-CimInstance Win32_DiskDrive -Property Index, Model, InterfaceType, Size |
    Select-Object Index, Model, InterfaceType, Size)
$os = Get-CimInstance Win32_OperatingSystem -Property Caption, Version, BuildNumber |
    Select-Object Caption, Version, BuildNumber
$query = $null
$self = [Diagnostics.Process]::GetCurrentProcess()
$rows = [Collections.Generic.List[object]]::new()

try {
    $disks = if ($usePdh) {
        $query = [DiskActivityProbe+DiskQuery]::new()
        foreach ($disk in Get-CimInstance $diskClass -Property Name) {
            if ($disk.Name -notmatch '^\d+(?:\s|$)') { continue }
            $prefix = "\PhysicalDisk($($disk.Name))"
            @{
                Instance = $disk.Name
                ReadBytes = $query.Add("$prefix\Disk Read Bytes/sec")
                WriteBytes = $query.Add("$prefix\Disk Write Bytes/sec")
                ReadOperations = $query.Add("$prefix\Disk Reads/sec")
                WriteOperations = $query.Add("$prefix\Disk Writes/sec")
                Idle = $query.Add("$prefix\% Idle Time")
            }
        }
    }
    if ($usePdh -and -not $disks) { throw 'Нет доступных экземпляров счётчика PhysicalDisk.' }

    $startIo = [DiskActivityProbe]::OwnIo($self.SafeHandle)
    $cpuStart = $self.TotalProcessorTime.TotalSeconds
    $clock = [Diagnostics.Stopwatch]::StartNew()
    $started = [DateTime]::UtcNow
    $workingSetPeak = 0L
    $privateMemoryPeak = 0L

    for ($i = 0; $i -lt $Samples; $i++) {
        $before = $clock.Elapsed.TotalSeconds
        $utc = [DateTime]::UtcNow
        $inputIdle = [DiskActivityProbe]::InputIdleSeconds()
        $skipped = 0
        $diskRows = @()
        $processRows = @()
        if ($usePdh) {
            $query.Collect()
            $diskRows = @(foreach ($disk in $disks) {
                @{
                    instance = $disk.Instance
                    readBytes = [DiskActivityProbe+DiskQuery]::Raw($disk.ReadBytes)
                    writeBytes = [DiskActivityProbe+DiskQuery]::Raw($disk.WriteBytes)
                    readOperations = [DiskActivityProbe+DiskQuery]::Raw($disk.ReadOperations)
                    writeOperations = [DiskActivityProbe+DiskQuery]::Raw($disk.WriteOperations)
                    idlePercent = [DiskActivityProbe+DiskQuery]::IdlePercent($disk.Idle)
                }
            })
        }
        if ($Mode -eq 'Cim') {
            $diskRows = @(foreach ($disk in Get-CimInstance $diskClass -Property $diskProperties) {
                if ($disk.Name -notmatch '^\d+(?:\s|$)') { continue }
                @{
                    instance = $disk.Name
                    readBytes = $disk.DiskReadBytesPersec
                    writeBytes = $disk.DiskWriteBytesPersec
                    readOperations = $disk.DiskReadsPersec
                    writeOperations = $disk.DiskWritesPersec
                    idleTimeRaw = $disk.PercentIdleTime
                    idleTimeBase = $disk.PercentIdleTime_Base
                }
            })
        }
        if ($useProcess) {
            $processRows = @(foreach ($process in [Diagnostics.Process]::GetProcesses()) {
                try {
                    $row = [DiskActivityProbe]::ReadProcess($process.Id)
                    if ($null -eq $row) { $skipped++; continue }
                    $row
                }
                finally { $process.Dispose() }
            })
        }

        $self.Refresh()
        $workingSetPeak = [Math]::Max($workingSetPeak, $self.WorkingSet64)
        $privateMemoryPeak = [Math]::Max($privateMemoryPeak, $self.PrivateMemorySize64)
        $rows.Add(@{
            utc = $utc
            elapsedSeconds = $before
            inputIdleSeconds = $inputIdle
            collectionMilliseconds = 1000 * ($clock.Elapsed.TotalSeconds - $before)
            disks = $diskRows
            processes = $processRows
            unreadableProcesses = $skipped
        })

        if ($i -lt $Samples - 1) {
            $remaining = ($i + 1) * $IntervalSeconds - $clock.Elapsed.TotalSeconds
            if ($remaining -gt 0) { Start-Sleep -Seconds $remaining }
        }
    }

    $elapsed = $clock.Elapsed.TotalSeconds
    $cpu = $self.TotalProcessorTime.TotalSeconds - $cpuStart
    $endIo = [DiskActivityProbe]::OwnIo($self.SafeHandle)
    @{
        schema = 1
        mode = $Mode
        os = $os
        inventory = $inventory
        startedUtc = $started
        intervalSeconds = $IntervalSeconds
        samples = $rows
        probe = @{
            elapsedSeconds = $elapsed
            cpuSeconds = $cpu
            logicalProcessors = [Environment]::ProcessorCount
            sampledWorkingSetPeakBytes = $workingSetPeak
            sampledPrivateMemoryPeakBytes = $privateMemoryPeak
            processIo = @{
                readBytes = $endIo.ReadBytes - $startIo.ReadBytes
                writeBytes = $endIo.WriteBytes - $startIo.WriteBytes
                otherBytes = $endIo.OtherBytes - $startIo.OtherBytes
                readOperations = $endIo.ReadOperations - $startIo.ReadOperations
                writeOperations = $endIo.WriteOperations - $startIo.WriteOperations
                otherOperations = $endIo.OtherOperations - $startIo.OtherOperations
            }
        }
    } | ConvertTo-Json -Depth 7 -Compress
}
finally {
    if ($null -ne $query) { $query.Dispose() }
    $self.Dispose()
}
