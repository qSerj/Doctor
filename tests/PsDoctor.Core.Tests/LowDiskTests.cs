using PsDoctor.Core.Observation;
using Xunit;

namespace PsDoctor.Core.Tests;

public sealed class LowDiskTests
{
    private const long Гб = 1024L * 1024 * 1024;

    private static DiskSpace Диск(string корень, double свободноГб) => new(корень, (long)(свободноГб * Гб), 500 * Гб);

    /// <summary>Проходы по порядку; на выходе — сколько предупреждений дал каждый.</summary>
    private static List<int> Проходы(params DiskSpace[][] проходы)
    {
        IReadOnlySet<string> предупреждены = new HashSet<string>();
        var итог = new List<int>();
        foreach (var диски in проходы)
        {
            var проверка = LowDisk.Check(диски, предупреждены);
            предупреждены = проверка.Warned;
            итог.Add(проверка.Warn.Count);
        }
        return итог;
    }

    [Fact]
    public void Меньше_10_ГБ_одно_предупреждение()
    {
        var проверка = LowDisk.Check([Диск(@"C:\", 9.5), Диск(@"D:\", 300)], new HashSet<string>());

        Assert.Equal(@"C:\", Assert.Single(проверка.Warn).Root);
        Assert.Equal(@"C:\", Assert.Single(проверка.Low).Root);
    }

    [Fact]
    public void Диск_ниже_порога_при_первом_проходе_предупреждает_один_раз()
    {
        Assert.Equal(new[] { 1, 0, 0 }, Проходы([Диск(@"C:\", 5)], [Диск(@"C:\", 5)], [Диск(@"C:\", 5)]));
    }

    [Fact]
    public void С_9_до_8_ГБ_без_повтора()
    {
        Assert.Equal(new[] { 1, 0 }, Проходы([Диск(@"C:\", 9)], [Диск(@"C:\", 8)]));
    }

    [Fact]
    public void Подъём_до_11_ГБ_не_взводит_снова()
    {
        Assert.Equal(new[] { 1, 0, 0 }, Проходы([Диск(@"C:\", 9)], [Диск(@"C:\", 11)], [Диск(@"C:\", 9)]));
    }

    [Fact]
    public void Больше_12_и_снова_меньше_10_повтор()
    {
        Assert.Equal(new[] { 1, 0, 1 }, Проходы([Диск(@"C:\", 9)], [Диск(@"C:\", 12.5)], [Диск(@"C:\", 9)]));
    }

    [Fact]
    public void Два_диска_независимо()
    {
        Assert.Equal(new[] { 1, 1, 0 }, Проходы(
            [Диск(@"C:\", 9), Диск(@"D:\", 50)],
            [Диск(@"C:\", 9), Диск(@"D:\", 5)],
            [Диск(@"C:\", 9), Диск(@"D:\", 5)]));
    }

    [Fact]
    public void Неготовый_диск_пропущен_и_признак_свой_сохраняет()
    {
        // D: пропал из прохода — не готов или не читается; вернулся по-прежнему полным — повтора нет.
        Assert.Equal(new[] { 1, 0, 0 }, Проходы([Диск(@"D:\", 3)], [], [Диск(@"D:\", 3)]));
    }

    [Fact]
    public void Корни_дисков_сравниваются_без_учёта_регистра()
    {
        Assert.Equal(new[] { 1, 0 }, Проходы([Диск(@"C:\", 3)], [Диск(@"c:\", 3)]));
    }

    [Fact]
    public void Полоса_держится_пока_мало_места_а_освобождённый_диск_уходит()
    {
        var первый = LowDisk.Check([Диск(@"C:\", 9)], new HashSet<string>());
        var второй = LowDisk.Check([Диск(@"C:\", 9)], первый.Warned);
        var третий = LowDisk.Check([Диск(@"C:\", 40)], второй.Warned);

        Assert.Single(второй.Low);
        Assert.Empty(второй.Warn);
        Assert.Empty(третий.Low);
        Assert.Empty(третий.Warned);
    }
}
