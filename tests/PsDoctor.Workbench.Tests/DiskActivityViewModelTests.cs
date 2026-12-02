using PsDoctor.Workbench.ViewModels;
using Xunit;

namespace PsDoctor.Workbench.Tests;

public sealed class DiskActivityViewModelTests
{
    [Fact]
    public async Task Текущий_журнал_с_оборванной_строкой_открывается_и_находит_отчёт_по_имени_трассы()
    {
        var папка = Directory.CreateTempSubdirectory("psdoctor-диски-");
        try
        {
            await File.WriteAllTextAsync(Path.Combine(папка.FullName, "наблюдение.jsonl"), """
                {"kind":"started","atUtc":"2026-12-02T02:00:00Z","disk":1}
                {"kind":"trace-started","atUtc":"2026-12-02T02:00:20Z","path":"D:\\PsDoctor-DiskWatch\\опыт.etl"}
                {"kind":"trace-stopped","atUtc":"2026-12-02T02:01:20Z","path":"D:\\PsDoctor-DiskWatch\\опыт.etl","success":true}
                {"kind":"minute","atUtc":"2026-12-02T02:01:00Z","seconds":60,"readBytes":120,"writeBytes":180,"readOps":4,"writeOps":7,"samples":12,"missing":0,"peakWriteBytesPerSecond":128}
                {"kind":"minute","atUtc":
                """);
            var анализ = папка.CreateSubdirectory("Analysis");
            await File.WriteAllTextAsync(Path.Combine(анализ.FullName, "опыт.json"), """
                {"trace":"D:\\PsDoctor-DiskWatch\\опыт.etl","diskNumber":1,"durationSeconds":60.3,"eventsLost":0,
                 "diskWriteBytes":180.0,"diskWriteOperations":7.0,"diskWritesByProcess":[
                   {"process":"firefox","pid":12,"bytes":180.0,"operations":7.0}
                 ],"fileWriteVolume":"C:"}
                """);
            var настройки = папка.CreateSubdirectory("settings");
            var пульт = new DiskActivityViewModel(Path.Combine(настройки.FullName, "папки.json"));
            пульт.AddSource(папка.FullName, "рабочий ПК");

            await пульт.RefreshAsync();

            Assert.Equal(1, пульт.SelectedDisk);
            Assert.Equal(180L, Assert.Single(пульт.Minutes).WriteBytes);
            var захват = Assert.Single(пульт.Captures);
            Assert.Equal(new DateTimeOffset(2026, 12, 2, 2, 0, 20, TimeSpan.Zero), захват.At);
            Assert.Equal("сохранена", захват.State);
            Assert.Equal(захват, пульт.SelectedCapture);
            Assert.Equal("firefox", Assert.Single(захват.Report!.DiskWritesByProcess!).Process);
            Assert.Contains("Непрочитанных записей и файлов: 1", пульт.Status);
            Assert.Contains("firefox", пульт.ExportMarkdown());
        }
        finally
        {
            папка.Delete(recursive: true);
        }
    }
}
