namespace PsDoctor.Core.Observation;

/// <summary>
/// Итог одного прохода правила «мало места» (Э6.7).
/// </summary>
/// <param name="Warned">Диски, по которым предупреждение уже было и с тех пор места не стало больше <see cref="LowDisk.RearmAboveBytes"/>; вход следующего прохода.</param>
/// <param name="Warn">Диски, по которым сейчас показать предупреждение.</param>
/// <param name="Low">Диски, на которых сейчас меньше <see cref="LowDisk.WarnBelowBytes"/>: для полосы и статуса трея.</param>
public sealed record LowDiskCheck(IReadOnlySet<string> Warned, IReadOnlyList<DiskSpace> Warn, IReadOnlyList<DiskSpace> Low);

/// <summary>
/// Правило «мало места» (Э6.7): кончившееся место у ProShow — несохранённый проект и недорендеренный фильм, а освободить
/// его может только тот, кто за машиной. Чистая функция: дисков она не читает, состояния не хранит — его держит App
/// и отдаёт на следующий проход.
/// </summary>
/// <remarks>
/// Меньше <see cref="WarnBelowBytes"/> — предупреждение по этому диску; снова по нему — только после того, как места
/// становилось больше <see cref="RearmAboveBytes"/>: хронически полный диск не напоминает каждую минуту. Диск, которого в
/// проходе нет (не готов, не читается), свой признак сохраняет. Состояние не переживает перезапуск App: при запуске диск,
/// где уже мало места, предупреждает один раз.
/// </remarks>
public static class LowDisk
{
    /// <summary>Порог предупреждения — тот же, что «мало места» в сводке дня (<see cref="DailySummaries.LowDiskBytes"/>). Назначен, не измерен.</summary>
    public const long WarnBelowBytes = DailySummaries.LowDiskBytes;

    /// <summary>Выше этого предупреждение по диску снова взводится. Назначено, не измерено: пересматривается по первому месяцу.</summary>
    public const long RearmAboveBytes = 12L * 1024 * 1024 * 1024;

    /// <param name="disks">Готовые несъёмные диски этого прохода.</param>
    /// <param name="warned">Признаки прошлого прохода; пусто — первый проход.</param>
    public static LowDiskCheck Check(IReadOnlyList<DiskSpace> disks, IReadOnlySet<string> warned)
    {
        ArgumentNullException.ThrowIfNull(disks);
        ArgumentNullException.ThrowIfNull(warned);
        var next = new HashSet<string>(warned, StringComparer.OrdinalIgnoreCase);
        var warn = new List<DiskSpace>();
        var low = new List<DiskSpace>();
        foreach (var disk in disks)
        {
            if (disk.FreeBytes < WarnBelowBytes)
            {
                low.Add(disk);
                if (next.Add(disk.Root))
                {
                    warn.Add(disk);
                }
            }
            else if (disk.FreeBytes > RearmAboveBytes)
            {
                next.Remove(disk.Root);
            }
        }
        return new LowDiskCheck(next, warn, low);
    }
}

/// <summary>
/// Строка файла предупреждений App (<c>warnings.jsonl</c>): показ или нажатая кнопка. Оле файл не нужен — его читает
/// сводка дня, чтобы владелец знал, что Олю предупредили и что она нажала.
/// </summary>
/// <param name="Kind"><see cref="DiskWarningKinds"/>.</param>
public sealed record DiskWarning(DateTimeOffset At, string Kind, string Root, long FreeBytes, long TotalBytes);

public static class DiskWarningKinds
{
    /// <summary>Уведомление показано.</summary>
    public const string Shown = "shown";

    /// <summary>Нажата «Открыть очистку диска».</summary>
    public const string Cleanup = "cleanup";

    /// <summary>Нажата «Понятно».</summary>
    public const string Dismissed = "dismissed";
}
