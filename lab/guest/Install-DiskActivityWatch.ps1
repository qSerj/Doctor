# Оснастка стенда: зарегистрировать фоновое дисковое наблюдение с запуском при загрузке Windows.
[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory)] [ValidateRange(0, 1024)] [int]$DiskNumber,
    [Parameter(Mandatory)] [string]$OutputDirectory,
    [ValidateRange(1, 65536)] [int]$TraceBudgetMiB = 2048,
    [string]$WatchScriptPath = (Join-Path $PSScriptRoot 'Watch-DiskActivity.ps1'),
    [string]$TraceProfilePath = (Join-Path $PSScriptRoot 'DiskActivity.wprp'),
    [switch]$ReplaceRunning
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
$taskName = 'PsDoctor-DiskWatch'
$description = 'PsDoctor disk activity field observation: runs at boot.'
$existing = Get-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue
if ($existing -and $existing.Description -notin @($description, 'PsDoctor disk activity field observation: one 24-hour run.')) {
    throw "С именем $taskName уже зарегистрирована другая задача."
}
if ($existing.State -eq 'Running' -and !$ReplaceRunning) {
    throw "Для замены действующего прогона $taskName укажите -ReplaceRunning."
}

$watch = [IO.File]::ReadAllText((Resolve-Path -LiteralPath $WatchScriptPath).Path, [Text.Encoding]::UTF8)
$profile = [Convert]::ToBase64String([IO.File]::ReadAllBytes((Resolve-Path -LiteralPath $TraceProfilePath).Path))
$folder = [IO.Path]::GetFullPath($OutputDirectory).Replace("'", "''")
$code = @'
$ErrorActionPreference = 'Stop'
$profile = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String('TRACE_PROFILE'))
$failurePath = Join-Path 'OUTPUT_FOLDER' 'collector.last-error.json'
while ($true) {
    try {
        & {
WATCH_CODE
        } -DiskNumber DISK_NUMBER -OutputDirectory 'OUTPUT_FOLDER' -DurationMinutes 1440 -TraceBudgetMiB TRACE_BUDGET -TraceProfileXml $profile
    } catch {
        $failure = $_
        try {
            $report = [pscustomobject]@{
                atUtc = [DateTime]::UtcNow.ToString('o')
                message = $failure.Exception.Message
                position = $failure.InvocationInfo.PositionMessage
            } | ConvertTo-Json -Compress
            [IO.File]::WriteAllText($failurePath, $report)
        } catch {
            [Console]::Error.WriteLine($_.Exception.Message)
        }
        throw $failure
    }
}
'@
$code = $code.Replace('DISK_NUMBER', "$DiskNumber").Replace('TRACE_BUDGET', "$TraceBudgetMiB").Replace('TRACE_PROFILE', $profile)
$code = $code.Replace('OUTPUT_FOLDER', $folder).Replace('WATCH_CODE', $watch)
$null = [ScriptBlock]::Create($code)
$encoded = [Convert]::ToBase64String([Text.Encoding]::Unicode.GetBytes($code))
$exe = "$env:WINDIR\System32\WindowsPowerShell\v1.0\powershell.exe"
$action = New-ScheduledTaskAction -Execute $exe -Argument "-NoLogo -NoProfile -NonInteractive -EncodedCommand $encoded"
$boot = New-ScheduledTaskTrigger -AtStartup
$boot.Delay = 'PT20S'
$triggers = @(
    $boot
    (New-ScheduledTaskTrigger -Once -At (Get-Date).AddMinutes(1) -RepetitionInterval (New-TimeSpan -Minutes 1))
)
$settings = New-ScheduledTaskSettingsSet -ExecutionTimeLimit ([TimeSpan]::Zero) -MultipleInstances IgnoreNew `
    -StartWhenAvailable -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries `
    -RestartCount 3 -RestartInterval (New-TimeSpan -Minutes 2)
$principal = New-ScheduledTaskPrincipal -UserId 'SYSTEM' -LogonType ServiceAccount -RunLevel Highest

if ($PSCmdlet.ShouldProcess($taskName, 'Установить автозапуск и начать сбор')) {
    $stopped = $false
    try {
        if ($existing.State -eq 'Running') {
            $wprStatus = wpr.exe -status | Out-String
            if ($LASTEXITCODE -ne 0 -or $wprStatus -notmatch 'WPR is not recording') {
                throw 'Дождитесь завершения текущего захвата WPR.'
            }
            Stop-ScheduledTask -TaskName $taskName -TaskPath '\'
            $stopped = $true
        }
        Register-ScheduledTask -TaskName $taskName -TaskPath '\' -Action $action -Trigger $triggers `
            -Settings $settings -Principal $principal -Description $description -Force | Out-Null
        Start-ScheduledTask -TaskName $taskName -TaskPath '\'
    } catch {
        if ($stopped) { Start-ScheduledTask -TaskName $taskName -TaskPath '\' -ErrorAction SilentlyContinue }
        throw
    }
}
