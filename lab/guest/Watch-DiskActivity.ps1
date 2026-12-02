# Цикл опыта: полевое наблюдение за одним диском. Запускать с правами администратора.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateRange(0, 1024)] [int]$DiskNumber,
    [Parameter(Mandatory)] [string]$OutputDirectory,
    [ValidateRange(1, 1440)] [int]$DurationMinutes = 120,
    [ValidateRange(1, 1048576)] [int]$WriteThresholdKiBPerSecond = 1024
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$sampleSeconds = 5
$samplesPerMinute = 12
$samplesToTrigger = 3
$traceSeconds = 60
$traceCooldown = [TimeSpan]::FromMinutes(15)
$traceLimit = 3
$diskInstance = '^' + $DiskNumber + '(?:\s|$)'
$wpr = (Get-Command wpr.exe -ErrorAction Stop).Source
$run = '{0:yyyyMMdd-HHmmss}-{1}' -f [DateTime]::UtcNow, [guid]::NewGuid().ToString('N').Substring(0, 8)
$null = New-Item -ItemType Directory -Path $OutputDirectory -Force
$OutputDirectory = (Resolve-Path -LiteralPath $OutputDirectory).Path
$journal = Join-Path $OutputDirectory "$run.jsonl"
$traceTemp = Join-Path $OutputDirectory "$run-wpr"
$originalTemp = @{ TEMP = $env:TEMP; TMP = $env:TMP; SystemTemp = $env:SystemTemp }

function Write-Entry([string]$Kind, [hashtable]$Fields) {
    $Fields.atUtc = [DateTime]::UtcNow.ToString('o')
    $Fields.kind = $Kind
    $Fields | ConvertTo-Json -Compress | Add-Content -LiteralPath $journal -Encoding utf8
}

function Read-Disk {
    $disk = Get-CimInstance Win32_PerfRawData_PerfDisk_PhysicalDisk -Property Name, DiskReadBytesPersec, DiskWriteBytesPersec, DiskReadsPersec, DiskWritesPersec |
        Where-Object Name -Match $diskInstance
    if (!$disk) { throw "Счётчики диска $DiskNumber недоступны" }
    return $disk
}

Write-Entry 'started' @{
    disk = $DiskNumber
    durationMinutes = $DurationMinutes
    sampleSeconds = $sampleSeconds
    writeThresholdKiBPerSecond = $WriteThresholdKiBPerSecond
    samplesToTrigger = $samplesToTrigger
    traceSeconds = $traceSeconds
    traceLimit = $traceLimit
}

$clock = [Diagnostics.Stopwatch]::StartNew()
$duration = [TimeSpan]::FromMinutes($DurationMinutes)
$capturePath = $null
$lastTrace = $traceCooldown.Negate()
$traceCount = 0
$streak = 0
$bucket = $null

try {
    $null = New-Item -ItemType Directory -Path $traceTemp
    & icacls.exe $traceTemp /inheritance:r /grant:r '*S-1-5-32-544:(OI)(CI)F' '*S-1-5-18:(OI)(CI)F' | Out-Null
    if ($LASTEXITCODE -ne 0) { throw 'Не удалось ограничить доступ к временной папке WPR' }
    $env:TEMP = $traceTemp
    $env:TMP = $traceTemp
    $env:SystemTemp = $traceTemp

    $disk = Read-Disk
    $previousAt = $clock.Elapsed
    $i = 0
    while ($clock.Elapsed -lt $duration) {
        Start-Sleep -Seconds $sampleSeconds
        $i++
        if ($capturePath -and $clock.Elapsed -ge $captureUntil) {
            $output = & $wpr -stop $capturePath -skipPdbGen 2>&1
            $success = $LASTEXITCODE -eq 0
            Write-Entry 'trace-stopped' @{ path = $capturePath; success = $success; output = $output -join "`n" }
            if ($success) { $capturePath = $null }
            else { throw 'WPR не сохранил трассу' }
        }

        $current = Read-Disk
        $now = $clock.Elapsed
        $elapsed = ($now - $previousAt).TotalSeconds
        $read = [long]$current.DiskReadBytesPersec - [long]$disk.DiskReadBytesPersec
        $write = [long]$current.DiskWriteBytesPersec - [long]$disk.DiskWriteBytesPersec
        $reads = [long]$current.DiskReadsPersec - [long]$disk.DiskReadsPersec
        $writes = [long]$current.DiskWritesPersec - [long]$disk.DiskWritesPersec
        $disk = $current
        $previousAt = $now

        if (!$bucket) {
            $bucket = @{ seconds = 0.0; readBytes = 0L; writeBytes = 0L; readOps = 0L; writeOps = 0L; samples = 0; missing = 0; peakWriteBytesPerSecond = 0 }
        }
        if ($elapsed -le 0 -or $elapsed -gt 2 * $sampleSeconds -or
            $read -lt 0 -or $write -lt 0 -or $reads -lt 0 -or $writes -lt 0) {
            $bucket.missing++
            $streak = 0
        } else {
            $rate = [math]::Round($write / $elapsed)
            $bucket.seconds += $elapsed
            $bucket.samples++
            $bucket.readBytes += $read
            $bucket.writeBytes += $write
            $bucket.readOps += $reads
            $bucket.writeOps += $writes
            $bucket.peakWriteBytesPerSecond = [math]::Max($bucket.peakWriteBytesPerSecond, $rate)
            if ($rate -ge $WriteThresholdKiBPerSecond * 1KB) { $streak++ }
            else { $streak = 0 }
        }

        if ($i % $samplesPerMinute -eq 0) {
            Write-Entry 'minute' $bucket
            $bucket = $null
        }

        if (!$capturePath -and $streak -ge $samplesToTrigger -and
            $traceCount -lt $traceLimit -and $now - $lastTrace -ge $traceCooldown -and
            ($duration - $now).TotalSeconds -gt $traceSeconds + $sampleSeconds) {
            $lastTrace = $now
            $status = & $wpr -status 2>&1 | Out-String
            if ($LASTEXITCODE -ne 0 -or $status -notmatch 'WPR is not recording') {
                Write-Entry 'trace-skipped' @{ reason = 'WPR занят или статус не распознан'; output = $status.Trim() }
                continue
            }

            $path = Join-Path $OutputDirectory "$run-$($traceCount + 1).etl"
            $output = & $wpr -start DiskIO.light -start FileIO.light -recordtempto $traceTemp 2>&1
            if ($LASTEXITCODE -ne 0) {
                Write-Entry 'trace-skipped' @{ reason = 'WPR не запустился'; output = $output -join "`n" }
                continue
            }
            $capturePath = $path
            $captureUntil = $clock.Elapsed + [TimeSpan]::FromSeconds($traceSeconds)
            $traceCount++
            Write-Entry 'trace-started' @{ path = $capturePath; writeBytesPerSecond = $rate }
        }
    }

    if ($bucket) { Write-Entry 'minute' $bucket }
    Write-Entry 'finished' @{ traceCount = $traceCount }
} catch {
    Write-Entry 'error' @{ message = $_.Exception.Message }
    throw
} finally {
    try {
        if ($capturePath) {
            $output = & $wpr -stop $capturePath -skipPdbGen 2>&1
            Write-Entry 'trace-stopped' @{ path = $capturePath; success = $LASTEXITCODE -eq 0; output = $output -join "`n" }
        }
    } finally {
        $env:TEMP = $originalTemp.TEMP
        $env:TMP = $originalTemp.TMP
        $env:SystemTemp = $originalTemp.SystemTemp
    }
}
