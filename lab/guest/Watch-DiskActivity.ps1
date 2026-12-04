# Цикл опыта: полевое наблюдение за одним диском. Запускать с правами администратора.
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [ValidateRange(0, 1024)] [int]$DiskNumber,
    [Parameter(Mandatory)] [string]$OutputDirectory,
    [ValidateRange(1, 1440)] [int]$DurationMinutes = 120,
    [ValidateRange(1, 1048576)] [int]$WriteThresholdKiBPerSecond = 1024,
    [ValidateRange(1, 65536)] [int]$TraceBudgetMiB = 2048,
    [string]$TraceProfileXml
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
if (!$TraceProfileXml) {
    $TraceProfileXml = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'DiskActivity.wprp') -Raw
}
$sampleSeconds = 5
$samplesPerMinute = 12
$samplesToTrigger = 3
$traceSeconds = 60
$traceCooldown = [TimeSpan]::FromMinutes(15)
$traceLimit = 3
$traceBudget = [long]$TraceBudgetMiB * 1MB
$maxTraceBytes = 128MB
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
    $line = ($Fields | ConvertTo-Json -Compress) + [Environment]::NewLine
    for ($attempt = 0; ; $attempt++) {
        try {
            [IO.File]::AppendAllText($journal, $line)
            return
        } catch {
            $failure = $_.Exception.GetBaseException()
            $code = $failure.HResult -band 0xffff
            # SFTP может ненадолго открыть тот же журнал без совместной записи.
            if ($failure -isnot [IO.IOException] -or $code -notin 32, 33 -or $attempt -ge 5) { throw }
            Start-Sleep -Milliseconds (50 * [math]::Pow(2, $attempt))
        }
    }
}

function Read-Disk {
    $disk = Get-CimInstance Win32_PerfRawData_PerfDisk_PhysicalDisk -Property Name, DiskReadBytesPersec, DiskWriteBytesPersec, DiskReadsPersec, DiskWritesPersec |
        Where-Object Name -Match $diskInstance
    if (!$disk) { throw "Счётчики диска $DiskNumber недоступны" }
    return $disk
}

function Get-TraceBytes {
    return [long](Get-ChildItem -LiteralPath $OutputDirectory -Filter '*.etl' -File | Measure-Object Length -Sum).Sum
}

function Read-RecentCaptures([DateTimeOffset]$Since) {
    foreach ($file in Get-ChildItem -LiteralPath $OutputDirectory -Filter '*.jsonl' -File) {
        if ($file.LastWriteTimeUtc -lt $Since.UtcDateTime) { continue }
        foreach ($match in Select-String -LiteralPath $file.FullName -SimpleMatch '"kind":"trace-started"') {
            try { $event = $match.Line | ConvertFrom-Json -ErrorAction Stop }
            catch { continue }
            $at = [DateTimeOffset]::MinValue
            if ($event.kind -eq 'trace-started' -and [DateTimeOffset]::TryParse([string]$event.atUtc, [ref]$at) -and $at -ge $Since) {
                $at
            }
        }
    }
}

function Save-Trace([string]$Path) {
    $output = & $wpr -stop $Path -skipPdbGen 2>&1
    if ($LASTEXITCODE -ne 0) {
        Write-Entry 'trace-stopped' @{ path = $Path; success = $false; output = $output -join "`n" }
        return $false
    }

    $size = (Get-Item -LiteralPath $Path).Length
    if ($size -gt $maxTraceBytes -or (Get-TraceBytes) -gt $traceBudget) {
        # Удаляем только файл этого захвата, если он вывел сохранённые трассы за пределы лимита.
        Remove-Item -LiteralPath $Path
        Write-Entry 'trace-stopped' @{ path = $Path; success = $false; bytes = $size; reason = 'Трасса превысила лимит размера или остаток лимита хранения' }
    } else {
        Write-Entry 'trace-stopped' @{ path = $Path; success = $true; bytes = $size }
    }
    return $true
}

Write-Entry 'started' @{
    computer = $env:COMPUTERNAME
    disk = $DiskNumber
    durationMinutes = $DurationMinutes
    sampleSeconds = $sampleSeconds
    writeThresholdKiBPerSecond = $WriteThresholdKiBPerSecond
    samplesToTrigger = $samplesToTrigger
    traceSeconds = $traceSeconds
    traceLimit = $traceLimit
    traceBudgetMiB = $TraceBudgetMiB
    maxTraceMiB = $maxTraceBytes / 1MB
}

$clock = [Diagnostics.Stopwatch]::StartNew()
$duration = [TimeSpan]::FromMinutes($DurationMinutes)
$capturePath = $null
$traceTimes = [Collections.Generic.Queue[DateTimeOffset]]::new()
foreach ($at in Read-RecentCaptures ([DateTimeOffset]::UtcNow.AddDays(-1)) | Sort-Object) { $traceTimes.Enqueue($at) }
$lastTrace = [DateTimeOffset]::MinValue
if ($traceTimes.Count -gt 0) { $lastTrace = @($traceTimes)[-1] }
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
    $profilePath = Join-Path $traceTemp 'DiskActivity.wprp'
    [IO.File]::WriteAllText($profilePath, $TraceProfileXml, [Text.UTF8Encoding]::new($false))

    $disk = Read-Disk
    $previousAt = $clock.Elapsed
    $i = 0
    while ($clock.Elapsed -lt $duration) {
        Start-Sleep -Seconds $sampleSeconds
        $i++
        if ($capturePath -and $clock.Elapsed -ge $captureUntil) {
            if (Save-Trace $capturePath) { $capturePath = $null }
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

        $wallTime = [DateTimeOffset]::UtcNow
        while ($traceTimes.Count -gt 0 -and $traceTimes.Peek() -le $wallTime.AddDays(-1)) {
            $null = $traceTimes.Dequeue()
        }
        if (!$capturePath -and $streak -ge $samplesToTrigger -and
            $traceTimes.Count -lt $traceLimit -and $wallTime - $lastTrace -ge $traceCooldown -and
            ($duration - $now).TotalSeconds -gt $traceSeconds + $sampleSeconds) {
            $lastTrace = $wallTime
            if ((Get-TraceBytes) -ge $traceBudget) {
                Write-Entry 'trace-skipped' @{ reason = 'Исчерпан лимит хранения трасс' }
                continue
            }
            $status = & $wpr -status 2>&1 | Out-String
            if ($LASTEXITCODE -ne 0 -or $status -notmatch 'WPR is not recording') {
                Write-Entry 'trace-skipped' @{ reason = 'WPR занят или статус не распознан'; output = $status.Trim() }
                continue
            }

            $path = Join-Path $OutputDirectory "$run-$($traceCount + 1).etl"
            $output = & $wpr -start "$profilePath!PsDoctorDisk.Light" -recordtempto $traceTemp 2>&1
            if ($LASTEXITCODE -ne 0) {
                Write-Entry 'trace-skipped' @{ reason = 'WPR не запустился'; output = $output -join "`n" }
                continue
            }
            $capturePath = $path
            $captureUntil = $clock.Elapsed + [TimeSpan]::FromSeconds($traceSeconds)
            $traceCount++
            $traceTimes.Enqueue($wallTime)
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
            $null = Save-Trace $capturePath
        }
    } finally {
        $env:TEMP = $originalTemp.TEMP
        $env:TMP = $originalTemp.TMP
        $env:SystemTemp = $originalTemp.SystemTemp
    }
}
