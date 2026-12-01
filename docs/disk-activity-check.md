# Проверка источников дисковой активности

Зонд — [Measure-DiskActivity.ps1](../lab/guest/Measure-DiskActivity.ps1). Проводить в обычном интерактивном сеансе на Windows 10 и 11. ВМ подходит для проверки доступа и подписей счётчиков. Для проверки физической записи и SMART нужны реальные накопители. Команды рассчитаны на PowerShell 7.6+ из корня репозитория.

## Доступность и стоимость опроса

На каждой машине закрыть окно App и сохранить обычное состояние фоновых программ. В `$exchange` подставить путь владельца к обмену, в `$runPrefix` — новый префикс для машины и серии. Десять секунд — интервал первого опыта. При заметных пропусках или высокой нагрузке повторить серию с другим интервалом.

```powershell
foreach ($mode in 'Control', 'Pdh', 'Cim', 'Process', 'Combined', 'Control') {
    $id = "$runPrefix-$mode-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
    python lab/run-check.py --exchange $exchange --id $id --request docs/disk-activity-check.md -- pwsh -NoProfile -File lab/guest/Measure-DiskActivity.ps1 -Mode $mode -IntervalSeconds 10 -Samples 61
    if ($LASTEXITCODE -ne 0) { Write-Warning "Проверить отказ в пакете $id" }
}
```

Ожидается один объект JSON на успешный запуск. Вернуть `run.json`, `source.json`, `exit.txt`, `output.log` для каждого прогона и указать, какие программы работали, был ли сеанс заблокирован и были ли переходы в сон. Пути процессов могут содержать имена пользователей и программ. Пакеты хранятся в обмене владельца.

Сравнить дельты одинаковых экземпляров и длительность замера (медиана, p95 и максимум `collectionMilliseconds`). Посчитать недоступные процессы и отсутствующие показания дисков. Проверить, что время без ввода растёт в покое и сбрасывается после ввода в тот же сеанс. Сопоставить диапазон двух контрольных прогонов с расходом каждого режима. Средняя доля CPU в процентах — `100 × cpuSeconds / (elapsedSeconds × logicalProcessors)`. Пики памяти взяты из снимков, CPU и ввод-вывод относятся к циклу опроса. Компиляция, первичная настройка и финальная сериализация находятся за границами этого цикла. Общий ввод-вывод зонда не определяет его физическую запись. Расходы фоновых провайдеров и постоянного хранения предстоит измерить отдельно.

## Сверка на нагрузке с известным источником

Начать отдельный `Combined` с тем же интервалом и новым id. Во втором окне после двух снимков записать 64 МиБ в новый файл в `%TEMP%`. Записать время, PID и том из вывода. При наличии второго накопителя повторить туда, подставив доступный каталог вне проектов вместо `$env:TEMP`.

```powershell
$path = Join-Path $env:TEMP "psdoctor-disk-probe-$([Guid]::NewGuid()).bin"
$buffer = [byte[]]::new(1MB)
$stream = [IO.FileStream]::new($path, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write, [IO.FileShare]::None)
try {
    "PID=$PID, начало UTC=$([DateTime]::UtcNow.ToString('O')), файл=$path"
    for ($i = 0; $i -lt 64; $i++) {
        [Security.Cryptography.RandomNumberGenerator]::Fill($buffer)
        $stream.Write($buffer, 0, $buffer.Length)
    }
    $stream.Flush($true)
    "Сброс завершён UTC=$([DateTime]::UtcNow.ToString('O'))"
    Start-Sleep -Seconds 25
}
finally {
    $stream.Dispose()
    Remove-Item -LiteralPath $path
}
```

Сравнить дельты до, во время и после записи. Ожидается рост счётчиков процесса и соответствующего дискового экземпляра. Указать фоновую активность, дополнительные записи файловой системы и задержку сброса. Повторить файловую нагрузку в отдельном прогоне `Cim` для сверки с PDH.

Для проверки границ учёта повторить передачу 64 МиБ через loopback в новом прогоне `Combined`. Во втором окне после двух снимков выполнить следующий блок и сохранить время с PID.

```powershell
$loopback = [Net.IPAddress]::Loopback
$listener = [Net.Sockets.TcpListener]::new($loopback, 0)
$sender = [Net.Sockets.TcpClient]::new()
$receiver = $null
try {
    $listener.Start()
    $sender.Connect($loopback, $listener.LocalEndpoint.Port)
    $receiver = $listener.AcceptTcpClient()
    $output = $sender.GetStream()
    $inputStream = $receiver.GetStream()
    $send = [byte[]]::new(4KB)
    $receive = [byte[]]::new($send.Length)
    "PID=$PID, начало UTC=$([DateTime]::UtcNow.ToString('O'))"
    for ($i = 0; $i -lt 64MB / $send.Length; $i++) {
        $output.Write($send, 0, $send.Length)
        $inputStream.ReadExactly($receive, 0, $receive.Length)
    }
    "Передача завершена UTC=$([DateTime]::UtcNow.ToString('O'))"
}
finally {
    if ($null -ne $receiver) { $receiver.Dispose() }
    $sender.Dispose()
    $listener.Stop()
}
```

Отдельно повторить файловую нагрузку в короткоживущем процессе между снимками, убрав паузу после сброса. Указать, попал ли процесс в отчёт и виден ли рост на диске. Повторить `Combined` с переходом в сон и выходом из сна, если машина это поддерживает. Зафиксировать разрыв по часам UTC и интервалу наблюдения.

## SMART и трассировка

Один раз снять доступные счётчики через `Get-Disk | Get-StorageReliabilityCounter | Select-Object DeviceId, PowerOnHours, Wear, Temperature | ConvertTo-Json`. Сохранить соответствие `DeviceId` инвентарю и ошибки доступа. Пустые показания отметить явно. Суммарную запись NVMe сверить с показанием утилиты производителя или NVMe Health Log, если такой источник уже есть на машине.

Углублённую сверку сделать на тех же файлах с коротким захватом профилей Disk I/O и File I/O в Windows Performance Recorder в повышенном сеансе. Снять время начала и конца, режим записи, показатели потерь, известный путь, размеры и идентификаторы источника. Сопоставить файловый запрос, сброс и последующую дисковую операцию. Отметить потери и неоднозначные соответствия. В рабочий пакет включить извлечённые числа и собственный тестовый путь. ETL может содержать пути к другим файлам системы.

## Результат

Для каждой ОС записать накопители и права, доступные источники, фактические интервалы, расхождения с известной нагрузкой, пропуски процессов, потери трассы, доступность SMART, CPU, рабочую и частную память, объём и число операций ввода-вывода. По двум ОС зафиксировать выбранный механизм и интервал, условия доступа, ограничения атрибуции и план суточной проверки ресурсоёмкости встроенного сбора.
