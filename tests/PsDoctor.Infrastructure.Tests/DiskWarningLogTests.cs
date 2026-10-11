using PsDoctor.Core.Observation;
using PsDoctor.Infrastructure.Observation;
using Xunit;

namespace PsDoctor.Infrastructure.Tests;

public sealed class DiskWarningLogTests : IDisposable
{
    private readonly string root = Directory.CreateTempSubdirectory("psdoctor-warnings-").FullName;

    public void Dispose() => Directory.Delete(root, recursive: true);

    [Fact]
    public void Строка_проходит_файл_туда_и_обратно()
    {
        var log = new DiskWarningLog(Path.Combine(root, DiskWarningLog.FileName));
        var показ = new DiskWarning(new DateTimeOffset(2026, 10, 11, 14, 5, 0, TimeSpan.FromHours(3)), DiskWarningKinds.Shown, @"C:\", 8_000_000_000, 500_000_000_000);
        var кнопка = показ with { At = показ.At.AddMinutes(1), Kind = DiskWarningKinds.Cleanup };

        Assert.True(log.TryAppend(показ));
        Assert.True(log.TryAppend(кнопка));

        Assert.Equal(new[] { показ, кнопка }, log.Read());
    }

    [Fact]
    public void Битая_строка_и_недописанный_хвост_не_скрывают_остальные()
    {
        var path = Path.Combine(root, DiskWarningLog.FileName);
        var log = new DiskWarningLog(path);
        var показ = new DiskWarning(new DateTimeOffset(2026, 10, 11, 14, 5, 0, TimeSpan.Zero), DiskWarningKinds.Shown, @"D:\", 1, 2);
        log.TryAppend(показ);
        File.AppendAllText(path, "не json\n{\"at\":\"2026-10-11T14:06:00+00:00\",\"kind\":\"sho");

        Assert.Equal(показ, Assert.Single(log.Read()));
    }

    [Fact]
    public void Файла_нет_пусто()
    {
        Assert.Empty(new DiskWarningLog(Path.Combine(root, "нет", DiskWarningLog.FileName)).Read());
    }
}
