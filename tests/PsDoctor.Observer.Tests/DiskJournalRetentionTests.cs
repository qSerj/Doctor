using Xunit;

namespace PsDoctor.Observer.Tests;

public sealed class DiskJournalRetentionTests
{
    [Fact]
    public void Очистка_учитывает_возраст_и_объём_и_трогает_только_свои_файлы()
    {
        var папка = Directory.CreateTempSubdirectory("psdoctor-диски-");
        var сейчас = DateTime.UtcNow;
        var отчёты = new HashSet<string> { "свежий.json", "вчерашний.json", "просроченный.json" };
        try
        {
            Записать("свежий.json", сейчас, 10);
            Записать("вчерашний.json", сейчас.AddDays(-1), 10);
            Записать("просроченный.json", сейчас.AddDays(-8), 1);
            Записать("архив.json", сейчас.AddDays(-9), 1);

            DiskJournalRetention.Trim(папка.FullName, "*.json", файл => отчёты.Contains(файл.Name),
                сейчас.AddDays(-7), 12);

            Assert.Equal(new[] { "архив.json", "свежий.json" },
                папка.GetFiles().Select(файл => файл.Name).Order(StringComparer.Ordinal));
        }
        finally
        {
            папка.Delete(recursive: true);
        }

        void Записать(string имя, DateTime время, int размер)
        {
            var путь = Path.Combine(папка.FullName, имя);
            File.WriteAllBytes(путь, new byte[размер]);
            File.SetLastWriteTimeUtc(путь, время);
        }
    }
}
