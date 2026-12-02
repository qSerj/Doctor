# Разбор записи из трассы WPR с профилями DiskIO и FileIO.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string]$TracePath,
    [Parameter(Mandatory)] [string]$TraceEventDirectory,
    [Parameter(Mandatory)] [int]$DiskNumber,
    [Parameter(Mandatory)] [ValidatePattern('^[A-Za-z]:$')] [string]$Volume,
    [ValidateRange(1, 100)] [int]$Top = 15
)

$ErrorActionPreference = 'Stop'
Add-Type -Path (Join-Path $TraceEventDirectory 'Microsoft.Diagnostics.FastSerialization.dll')
Add-Type -Path (Join-Path $TraceEventDirectory 'Microsoft.Diagnostics.Tracing.TraceEvent.dll')

$diskWrites = @{}
$fileWrites = @{}
$volumeRoot = $Volume + '\'
$countWrite = {
    param($table, $record, [long]$bytes)

    $name = $record.ProcessName
    $path = $record.FileName
    if (!$path) { $path = '(путь неизвестен)' }
    if (!$name) { $name = '(процесс неизвестен)' }

    $key = "$($record.ProcessID)|$name|$path"
    if (!$table.ContainsKey($key)) {
        $table[$key] = [pscustomobject]@{
            process = $name
            pid = $record.ProcessID
            path = $path
            bytes = 0L
            operations = 0L
        }
    }
    $row = $table[$key]
    $row.bytes += $bytes
    $row.operations++
}

$source = [Microsoft.Diagnostics.Tracing.ETWTraceEventSource]::new((Resolve-Path -LiteralPath $TracePath).Path)
try {
    $source.Kernel.add_DiskIOWrite({
        param($record)
        if ($record.DiskNumber -eq $DiskNumber) { & $countWrite $diskWrites $record $record.TransferSize }
    }.GetNewClosure())

    $source.Kernel.add_FileIOWrite({
        param($record)
        if ($record.FileName -and $record.FileName.StartsWith($volumeRoot, [StringComparison]::OrdinalIgnoreCase)) {
            & $countWrite $fileWrites $record $record.IoSize
        }
    }.GetNewClosure())

    # В PowerShell 7.6 динамический вызов Process() не упаковывает возвращаемый bool.
    $processTrace = $source.GetType().GetMethod('Process', [type[]]@())
    [void]$processTrace.Invoke($source, @())
    $diskRows = @($diskWrites.Values)
    $fileRows = @($fileWrites.Values)
    [pscustomobject]@{
        trace = $TracePath
        durationSeconds = [math]::Round($source.SessionDuration.TotalSeconds, 1)
        eventsLost = $source.EventsLost
        diskNumber = $DiskNumber
        diskWriteBytes = ($diskRows | Measure-Object bytes -Sum).Sum
        diskWriteOperations = ($diskRows | Measure-Object operations -Sum).Sum
        diskWritesByFile = @($diskRows | Sort-Object bytes -Descending | Select-Object -First $Top)
        diskWritesByProcess = @($diskRows | Group-Object pid, process | ForEach-Object {
            [pscustomobject]@{
                pid = $_.Group[0].pid
                process = $_.Group[0].process
                bytes = ($_.Group | Measure-Object bytes -Sum).Sum
                operations = ($_.Group | Measure-Object operations -Sum).Sum
            }
        } | Sort-Object bytes -Descending | Select-Object -First $Top)
        fileWriteVolume = $Volume
        fileWritesByFile = @($fileRows | Sort-Object bytes -Descending | Select-Object -First $Top)
    } | ConvertTo-Json -Depth 4
} finally {
    $source.Dispose()
}
