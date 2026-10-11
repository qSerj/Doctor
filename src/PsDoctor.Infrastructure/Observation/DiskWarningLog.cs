using System.Text;
using System.Text.Json;
using PsDoctor.Core.Observation;

namespace PsDoctor.Infrastructure.Observation;

/// <summary>
/// Файл предупреждений App о месте (Э6.7) — <c>%LOCALAPPDATA%\PsDoctor\warnings.jsonl</c>: App дописывает показы и нажатые
/// кнопки, наблюдатель читает их в сводку дня. Строк — несколько в день, поэтому ротация простая: больше
/// <see cref="Limit"/> — файл уходит в <c>.old</c>.
/// </summary>
public sealed class DiskWarningLog
{
    public const string FileName = "warnings.jsonl";

    /// <summary>Предел файла; строка — около полутора сотен байтов.</summary>
    public const long Limit = 1024 * 1024;

    private static readonly JsonSerializerOptions JsonOptions = new(ObservationJson.Options) { WriteIndented = false };

    /// <param name="path">Файл; по умолчанию — в каталоге Doctor профиля пользователя, рядом с историей мастера.</param>
    public DiskWarningLog(string? path = null)
    {
        Path = path ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "PsDoctor", FileName);
    }

    public string Path { get; }

    /// <summary>Дописывает строку; <c>false</c> — записать не удалось, предупреждение от этого не пропадает.</summary>
    public bool TryAppend(DiskWarning warning)
    {
        ArgumentNullException.ThrowIfNull(warning);
        try
        {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path)!);
            var file = new FileInfo(Path);
            if (file.Exists && file.Length >= Limit)
            {
                File.Move(Path, Path + ".old", overwrite: true);
            }
            using var stream = new FileStream(Path, FileMode.Append, FileAccess.Write, FileShare.Read);
            var line = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(warning, JsonOptions) + "\n");
            stream.Write(line);
            stream.Flush(flushToDisk: true);
            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>Строки ротированного хвоста и файла по порядку. Битая строка пропускается; файла нет — пусто.</summary>
    public IReadOnlyList<DiskWarning> Read()
    {
        var warnings = new List<DiskWarning>();
        foreach (var path in new[] { Path + ".old", Path })
        {
            if (!File.Exists(path))
            {
                continue;
            }
            try
            {
                // App может дописывать в это время: читаем, не мешая записи.
                using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                using var reader = new StreamReader(stream, Encoding.UTF8);
                while (reader.ReadLine() is { } line)
                {
                    if (line.Length == 0)
                    {
                        continue;
                    }
                    try
                    {
                        if (JsonSerializer.Deserialize<DiskWarning>(line, JsonOptions) is { } warning
                            && !string.IsNullOrEmpty(warning.Root) && !string.IsNullOrEmpty(warning.Kind) && warning.At != default)
                        {
                            warnings.Add(warning);
                        }
                    }
                    catch (JsonException)
                    {
                        // Недописанный хвост после обрыва не скрывает остальные строки.
                    }
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
        return warnings;
    }
}

/// <summary>Свободное и полное место несъёмных дисков для правила <see cref="LowDisk"/>.</summary>
public static class FixedDisks
{
    /// <summary>Готовые несъёмные диски. Диск, который не готов или не читается, пропускается молча.</summary>
    public static IReadOnlyList<DiskSpace> Read()
    {
        var disks = new List<DiskSpace>();
        DriveInfo[] drives;
        try
        {
            drives = DriveInfo.GetDrives();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return disks;
        }
        foreach (var drive in drives)
        {
            try
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                {
                    disks.Add(new DiskSpace(drive.Name, drive.AvailableFreeSpace, drive.TotalSize));
                }
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
        return disks;
    }
}
