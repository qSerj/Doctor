using PsDoctor.Core.Observation;
using Xunit;

namespace PsDoctor.Observer.Tests;

public sealed class DiskWriteEpisodesTests
{
    private static readonly DateTimeOffset Начало = new(2026, 12, 4, 8, 0, 0, TimeSpan.Zero);
    private const int МиБ = 1024 * 1024;

    [Fact]
    public void Короткий_процесс_остаётся_в_эпизоде_после_завершения_и_смены_PID()
    {
        var история = new DiskWriteEpisodes(Начало);
        var первый = new DiskWriter(127, "копировщик", @"C:\Tools\copy.exe", "copy.exe input output", Начало, 51);
        var второй = new DiskWriter(127, "редактор", startedAt: Начало.AddSeconds(6));
        история.Add(Начало.AddSeconds(1), 1, первый, 32 * МиБ);
        история.Add(Начало.AddSeconds(2), 1, первый, 32 * МиБ);
        история.Add(Начало.AddSeconds(7), 1, второй, МиБ);

        var эпизод = Assert.IsType<DiskCaptureResult>(история.Take(Начало.AddSeconds(8)));
        var процессы = Assert.IsType<DiskCaptureWrite[]>(эпизод.Processes);

        Assert.Equal(65L * МиБ, эпизод.WriteBytes);
        Assert.Equal(64L * МиБ, процессы[0].Bytes);
        Assert.Equal(первый.CommandLine, процессы[0].CommandLine);
        Assert.Equal(первый.ImagePath, процессы[0].ImagePath);
        Assert.Equal(первый.StartedAt, процессы[0].StartedAt);
        Assert.Equal("редактор", процессы[1].Process);
        Assert.Equal(2, эпизод.Timeline!.Length);
        Assert.Null(история.Take(Начало.AddMinutes(1)));
    }

    [Fact]
    public void Небольшие_порции_записи_за_много_активных_секунд_попадают_в_эпизод()
    {
        var история = new DiskWriteEpisodes(Начало);
        var процесс = new DiskWriter(127, "копировщик");
        for (var секунда = 0; секунда < 32; секунда++)
            история.Add(Начало.AddSeconds(секунда), 1, процесс, МиБ / 2);
        история.Add(Начало.AddSeconds(32), 1, процесс, 0);

        var эпизод = Assert.IsType<DiskCaptureResult>(история.Take(Начало.AddSeconds(33)));

        Assert.Equal(32, эпизод.Timeline!.Length);
        Assert.Contains("Продолжительная", эпизод.Reason!);
        Assert.Null(история.Take(Начало.AddMinutes(3)));
    }
}
