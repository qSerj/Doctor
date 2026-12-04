using System.Globalization;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PsDoctor.Core.Observation;
using PsDoctor.Infrastructure.Observation;

namespace PsDoctor.Observer;

public static class ObserverHost
{
    /// <summary>Пауза, после которой поток без фактов шлёт комментарий: так клиент и прокси видят живое соединение.</summary>
    public static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(15);

    /// <summary>
    /// Собирает хост с маршрутами. Запуск — у вызывающего: Program и тесты. Запускатель программы —
    /// подмена в тестах; без него — ProShow под заданием на Windows и отказ в запуске на других системах.
    /// </summary>
    public static WebApplication Build(ObserverOptions options, IProgramLauncher? launcher = null, TimeSpan? actionTimeout = null)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(kestrel => kestrel.Listen(options.Address, options.Port));

        var app = builder.Build();
        var expected = Encoding.UTF8.GetBytes(options.Key);

        var networks = options.AllowNetworks ?? [];

        // Сначала адрес, потом ключ: из чужой сети ключ не проверяется вовсе. Открытых маршрутов у наблюдателя нет.
        app.Use(async (context, next) =>
        {
            if (!RemoteAccess.IsAllowed(context.Connection.RemoteIpAddress, networks))
            {
                context.Response.StatusCode = StatusCodes.Status403Forbidden;
                return;
            }
            if (!HasKey(context.Request.Headers.Authorization.ToString(), expected))
            {
                context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                context.Response.Headers.WWWAuthenticate = "Bearer";
                return;
            }
            await next(context);
        });

        var build = BuildInfo.Of(typeof(ObserverHost).Assembly);
        var health = new ObserverHealth(build.Version, build.Commit);
        var program = launcher ?? DefaultLauncher(options);
        var service = new ObservationService(
            options.DataDirectory ?? ObserverOptions.DefaultDataDirectory,
            program,
            health,
            actionTimeout,
            retention: options.Retention);
        // Проход хранения при старте — в фоне: сотни журналов не должны задерживать первый ответ /health сторожу.
        app.Lifetime.ApplicationStarted.Register(() => _ = Task.Run(service.Sweep));
        var watch = options.Watch ? new WatchDuty(service) : null;
        if (watch is not null)
        {
            app.Lifetime.ApplicationStarted.Register(watch.Start);
            // Дежурство встаёт раньше, чем закрывается сеанс: иначе оно подключилось бы снова к той же программе.
            app.Lifetime.ApplicationStopping.Register(watch.Dispose);
        }
        // Журнал Windows читает запускатель, который это умеет, — на Windows всегда, не только при дежурстве (Э6.2, часть Г).
        var events = program is IWindowsEventSource source ? new WindowsEventWatch(service, source) : null;
        if (events is not null)
        {
            app.Lifetime.ApplicationStarted.Register(events.Start);
            app.Lifetime.ApplicationStopping.Register(events.Dispose);
        }
        // Дневные сводки (Э6.6) — всегда, как опрос журнала: копятся на машине, даже если инженер не заходит месяц.
        var warnings = new DiskWarningLog(WarningsBeside(service.DataDirectory));
        var summaries = new DailySummaryKeeper(service, events is { } poll ? () => poll.Events() : null, WatchdogLogBeside(service.DataDirectory),
            warnings: warnings.Read);
        app.Lifetime.ApplicationStarted.Register(summaries.Start);
        app.Lifetime.ApplicationStopping.Register(summaries.Dispose);
        var disks = new DiskActivityKeeper(service.DataDirectory, options.DiskTelemetry ?? new(Enabled: false));
        app.Lifetime.ApplicationStarted.Register(disks.Start);
        app.Lifetime.ApplicationStopping.Register(disks.Dispose);
        app.MapGet(ObserverRoutes.Disks, (int? hours) =>
            Results.Json(disks.Snapshot(Math.Clamp(hours ?? 24, 1, DiskActivityKeeper.HistoryHours)), ObservationJson.Options));
        app.MapPost(ObserverRoutes.DiskCaptures, async (HttpContext context) =>
        {
            DiskCaptureRequest? request;
            try
            {
                request = await context.Request.ReadFromJsonAsync<DiskCaptureRequest>(ObservationJson.Options, context.RequestAborted);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                request = null;
            }
            if (request is null || request.Disk < 0 || request.Seconds is < 15 or > 120)
                return Results.Json(new ObserverError(ObserverErrors.BadRequest), ObservationJson.Options, statusCode: StatusCodes.Status400BadRequest);
            var (capture, error) = disks.Capture(request);
            return capture is not null
                ? Results.Json(capture, ObservationJson.Options, statusCode: StatusCodes.Status202Accepted)
                : Results.Json(new ObserverError(error ?? ObserverErrors.BadRequest), ObservationJson.Options, statusCode: StatusCodes.Status409Conflict);
        });
        app.MapGet(ObserverRoutes.DiskCaptures + "/{id}", (string id) =>
            disks.FindCapture(id) is { } capture
                ? Results.Json(capture, ObservationJson.Options)
                : Results.NotFound());
        var stopping = app.Lifetime.ApplicationStopping;
        // Остановка наблюдателя закрывает сеанс, но не программу.
        app.Lifetime.ApplicationStopped.Register(() => service.DisposeAsync().AsTask().GetAwaiter().GetResult());

        app.MapGet(ObserverRoutes.Health, () => Results.Json(
            health with
            {
                Activity = service.Activity(),
                Watch = watch?.Status ?? new WatchStatus(false),
                WindowsEvents = events?.Status,
                // Есть ли файл — в момент запроса: инженер видит, что ProShow переустановили или удалили.
                ProgramFile = OperatingSystem.IsWindows() && program is ProShowLauncher proshow
                    ? new ProgramFile(proshow.ProgramPath, File.Exists(proshow.ProgramPath))
                    : null,
            }, ObservationJson.Options));

        app.MapPost(ObserverRoutes.Scenarios, async (HttpContext context) =>
        {
            RunScenarioRequest? request;
            try
            {
                request = await context.Request.ReadFromJsonAsync<RunScenarioRequest>(ObservationJson.Options, context.RequestAborted);
            }
            catch (JsonException)
            {
                request = null;
            }
            if (request?.Text is null)
            {
                return Results.Json(new ObserverError(ObserverErrors.BadRequest), ObservationJson.Options, statusCode: StatusCodes.Status400BadRequest);
            }
            var result = service.Run(request.Text, request.Origin);
            return result.Accepted is not null
                ? Results.Json(result.Accepted, ObservationJson.Options, statusCode: result.Status)
                : Results.Json(result.Error, ObservationJson.Options, statusCode: result.Status);
        });

        app.MapPost(ObserverRoutes.Attach, async (HttpContext context) =>
        {
            // Тело необязательно: прежние клиенты подключаются пустым POST.
            AttachRequest? request = null;
            if (context.Request.ContentLength is > 0 || context.Request.Headers.TransferEncoding.Count > 0)
            {
                try
                {
                    request = await context.Request.ReadFromJsonAsync<AttachRequest>(ObservationJson.Options, context.RequestAborted);
                }
                catch (Exception e) when (e is JsonException or InvalidOperationException)
                {
                    return Results.Json(new ObserverError(ObserverErrors.BadRequest), ObservationJson.Options, statusCode: StatusCodes.Status400BadRequest);
                }
            }
            var result = service.Attach(request?.Origin);
            return result.Accepted is not null
                ? Results.Json(result.Accepted, ObservationJson.Options, statusCode: result.Status)
                : Results.Json(result.Error, ObservationJson.Options, statusCode: result.Status);
        });
        app.MapPost(ObserverRoutes.CancelScenario, () =>
            service.Cancel() is { } session
                ? Results.Json(new CancelAccepted(session), ObservationJson.Options)
                : Results.Json(new ObserverError(ObserverErrors.NothingRunning), ObservationJson.Options, statusCode: StatusCodes.Status409Conflict));

        app.MapPost(ObserverRoutes.ConfirmScenario, () =>
            service.Confirm() is { } session
                ? Results.Json(new ConfirmAccepted(session), ObservationJson.Options)
                : Results.Json(new ObserverError(ObserverErrors.NothingRunning), ObservationJson.Options, statusCode: StatusCodes.Status409Conflict));

        app.MapPost(ObserverRoutes.Incidents, async (HttpContext context) =>
        {
            IncidentRequest? request;
            try
            {
                request = await context.Request.ReadFromJsonAsync<IncidentRequest>(ObservationJson.Options, context.RequestAborted);
            }
            catch (Exception e) when (e is JsonException or InvalidOperationException)
            {
                request = null;
            }
            if (request is null || string.IsNullOrWhiteSpace(request.Source) || request.Source.Length > IncidentRequest.MaxSource
                || request.Note is { Length: > IncidentRequest.MaxNote })
            {
                return Results.Json(new ObserverError(ObserverErrors.BadRequest), ObservationJson.Options, statusCode: StatusCodes.Status400BadRequest);
            }
            return service.Incident(request.Source, request.Note) is { } record
                ? Results.Json(record, ObservationJson.Options, statusCode: StatusCodes.Status201Created)
                : Results.Json(new ObserverError(ObserverErrors.IncidentNotStored), ObservationJson.Options,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
        });

        app.MapGet(ObserverRoutes.Incidents, () => Results.Json(service.Incidents(), ObservationJson.Options));

        app.MapGet(ObserverRoutes.WindowsEvents, () => Results.Json(events?.Events() ?? [], ObservationJson.Options));

        app.MapGet(ObserverRoutes.Environment, () => EnvironmentResult(service.TakeEnvironment()));

        app.MapGet("/environment/{id}", (string id) => EnvironmentResult(service.StoredEnvironment(id)));

        app.MapGet(ObserverRoutes.Summaries, (HttpContext context) =>
        {
            var text = context.Request.Query["from"].ToString();
            var from = DateOnly.MinValue;
            if (text.Length > 0 && !TryParseDay(text, out from))
            {
                return Results.Json(new ObserverError(ObserverErrors.BadRequest), ObservationJson.Options, statusCode: StatusCodes.Status400BadRequest);
            }
            return Results.Json(summaries.StoredFrom(from), ObservationJson.Options);
        });

        app.MapGet("/summaries/{day}", (string day) =>
        {
            var today = summaries.Today();
            DateOnly parsed;
            if (day == ObserverRoutes.Today)
            {
                parsed = today;
            }
            else if (!TryParseDay(day, out parsed))
            {
                return Results.Json(new ObserverError(ObserverErrors.BadRequest), ObservationJson.Options, statusCode: StatusCodes.Status400BadRequest);
            }
            var summary = parsed == today ? summaries.Build(today) : summaries.Stored(parsed);
            return summary is not null
                ? Results.Json(summary, ObservationJson.Options)
                : Results.Json(new ObserverError(ObserverErrors.NoSummary), ObservationJson.Options, statusCode: StatusCodes.Status404NotFound);
        });

        app.MapGet(ObserverRoutes.Sessions, () => Results.Json(service.Sessions(), ObservationJson.Options));

        app.MapPost("/sessions/{id}/stop", async (string id) =>
        {
            var (status, error) = await service.StopAsync(id);
            return error is null
                ? Results.Json(new CancelAccepted(id), ObservationJson.Options)
                : Results.Json(error, ObservationJson.Options, statusCode: status);
        });

        app.MapGet("/sessions/{id}/dialogs", (string id) =>
        {
            var (dialogs, status, error) = service.Dialogs(id);
            return dialogs is not null
                ? Results.Json(dialogs, ObservationJson.Options)
                : Results.Json(error, ObservationJson.Options, statusCode: status);
        });

        app.MapGet("/sessions/{id}/facts", (HttpContext context, string id) => WriteFactsAsync(context, service, id));

        app.MapGet("/sessions/{id}/stream", (HttpContext context, string id) => StreamAsync(context, service, id, stopping));

        app.MapGet("/sessions/{id}/raw", (HttpContext context, string id) => WriteRawEventsAsync(context, service, id));

        app.MapGet("/sessions/{id}/raw/all", (HttpContext context, string id) => WriteAllRawEventsAsync(context, service, id));

        app.MapGet("/sessions/{id}/artifacts", (string id) =>
        {
            var artifacts = service.Artifacts(id);
            return artifacts is not null
                ? Results.Json(artifacts, ObservationJson.Options)
                : Results.Json(new ObserverError(ObserverErrors.UnknownSession), ObservationJson.Options, statusCode: StatusCodes.Status404NotFound);
        });

        app.MapGet("/sessions/{id}/artifacts/{artifactId}", async (HttpContext context, string id, string artifactId) =>
        {
            var found = service.ArtifactFile(id, artifactId);
            if (found is null)
            {
                await WriteErrorAsync(context, StatusCodes.Status404NotFound, ObserverErrors.NoArtifacts);
                return;
            }
            var (artifact, path) = found.Value;
            context.Response.ContentType = "application/octet-stream";
            context.Response.ContentLength = artifact.Bytes;
            context.Response.Headers.Append("Content-Disposition", $"attachment; filename=\"{artifact.Name.Replace("\"", "", StringComparison.Ordinal)}\"");
            await using var source = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            await source.CopyToAsync(context.Response.Body, context.RequestAborted);
        });

        return app;
    }

    private static bool TryParseDay(string text, out DateOnly day) =>
        DateOnly.TryParseExact(text, ObserverRoutes.DayFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out day);

    /// <summary>Слепок окружения или отказ <see cref="ObserverErrors.NoEnvironment"/>, 404.</summary>
    private static IResult EnvironmentResult(EnvironmentSnapshot? snapshot) =>
        snapshot is not null
            ? Results.Json(snapshot, ObservationJson.Options)
            : Results.Json(new ObserverError(ObserverErrors.NoEnvironment), ObservationJson.Options, statusCode: StatusCodes.Status404NotFound);

    /// <summary>
    /// Журнал сторожа лежит рядом с каталогом сеансов: <c>observer\watchdog.jsonl</c> и <c>observer\sessions</c>
    /// (<c>InstalledLayout</c>). На стенде без установщика файла нет, и перезапусков сводка не видит — их там и не было.
    /// </summary>
    private static string? WatchdogLogBeside(string sessions) =>
        Path.GetDirectoryName(Path.GetFullPath(sessions)) is { } observer ? Path.Combine(observer, "watchdog.jsonl") : null;

    /// <summary>
    /// Файл предупреждений App (Э6.7) — в каталоге Doctor профиля, на уровень выше каталога наблюдателя: <c>…\PsDoctor\observer\sessions</c>
    /// → <c>…\PsDoctor\warnings.jsonl</c>. App и наблюдатель работают под одним пользователем.
    /// </summary>
    private static string? WarningsBeside(string sessions) =>
        Path.GetDirectoryName(Path.GetDirectoryName(Path.GetFullPath(sessions))) is { Length: > 0 } doctor
            ? Path.Combine(doctor, DiskWarningLog.FileName)
            : null;

    /// <summary>Сторож всегда передаёт <c>--program</c>; без него — тот же поиск, что у сторожа, но без настроек машины.</summary>
    private static IProgramLauncher DefaultLauncher(ObserverOptions options) =>
        OperatingSystem.IsWindows()
            ? new ProShowLauncher(options.ProgramPath ?? ProShowLocator.Resolve(null).Path)
            : new UnsupportedLauncher();

    /// <summary>Сырые события за UTC-отрезок из ограниченного кольца ETW.</summary>
    private static async Task WriteRawEventsAsync(HttpContext context, ObservationService service, string id)
    {
        if (service.Live(id) is null && service.JournalPath(id) is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, ObserverErrors.UnknownSession);
            return;
        }
        if (!DateTime.TryParse(context.Request.Query["from"], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var from)
            || !DateTime.TryParse(context.Request.Query["to"], CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var to)
            || from > to)
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ObserverErrors.BadRequest);
            return;
        }
        var directory = service.DataDirectory;
        if (!Enumerable.Range(0, EtwFiles.SegmentCount).Any(i => File.Exists(EtwFiles.Raw(directory, id, i))))
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, ObserverErrors.NoRaw);
            return;
        }
        context.Response.ContentType = "application/x-ndjson; charset=utf-8";
        await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false));
        foreach (var value in EtwBridge.RawBetween(directory, id, from, to))
            await writer.WriteLineAsync(JsonSerializer.Serialize(value, ObservationJson.Options));
        await writer.FlushAsync(context.RequestAborted);
    }

    private static async Task WriteAllRawEventsAsync(HttpContext context, ObservationService service, string id)
    {
        if (service.Live(id) is null && service.JournalPath(id) is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, ObserverErrors.UnknownSession);
            return;
        }
        var directory = service.DataDirectory;
        if (!Enumerable.Range(0, EtwFiles.SegmentCount).Any(i => File.Exists(EtwFiles.Raw(directory, id, i))))
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, ObserverErrors.NoRaw);
            return;
        }
        context.Response.ContentType = "application/x-ndjson; charset=utf-8";
        await using var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false));
        foreach (var value in EtwBridge.RawBetween(directory, id, DateTime.UnixEpoch, DateTime.MaxValue))
            await writer.WriteLineAsync(JsonSerializer.Serialize(value, ObservationJson.Options));
        await writer.FlushAsync(context.RequestAborted);
    }
    /// <summary>Журнал сеанса JSON Lines — сколько есть на момент запроса, с номера.</summary>
    private static async Task WriteFactsAsync(HttpContext context, ObservationService service, string id)
    {
        if (!TryReadQuery(context, out var after, out var kinds))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ObserverErrors.BadRequest);
            return;
        }
        var live = service.Live(id);
        var path = live is null ? service.JournalPath(id) : null;
        if (live is null && path is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, ObserverErrors.UnknownSession);
            return;
        }

        context.Response.ContentType = "application/x-ndjson; charset=utf-8";
        var writer = new StreamWriter(context.Response.Body, new UTF8Encoding(false));
        await using (writer.ConfigureAwait(false))
        {
            foreach (var fact in live?.After(after) ?? ReadJournal(path!, after))
            {
                if (kinds is null || kinds.Contains(fact.Kind))
                {
                    await writer.WriteLineAsync(JsonSerializer.Serialize(fact, ObservationJson.Options));
                }
            }
        }
    }

    /// <summary>
    /// Поток Server-Sent Events: всё с номера, затем новые факты по мере записи. Закрытый сеанс отдаётся
    /// целиком и завершается событием <c>end</c>; живой — так же, когда закроется.
    /// </summary>
    private static async Task StreamAsync(HttpContext context, ObservationService service, string id, CancellationToken stopping)
    {
        if (!TryReadQuery(context, out var after, out var kinds))
        {
            await WriteErrorAsync(context, StatusCodes.Status400BadRequest, ObserverErrors.BadRequest);
            return;
        }
        // Переподключение по правилам SSE: номер последнего полученного события.
        if (long.TryParse(context.Request.Headers["Last-Event-ID"].ToString(), NumberStyles.None, CultureInfo.InvariantCulture, out var lastEvent))
        {
            after = Math.Max(after, lastEvent);
        }

        var live = service.Live(id);
        var path = live is null ? service.JournalPath(id) : null;
        if (live is null && path is null)
        {
            await WriteErrorAsync(context, StatusCodes.Status404NotFound, ObserverErrors.UnknownSession);
            return;
        }

        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
        var token = cancellation.Token;
        context.Response.ContentType = "text/event-stream; charset=utf-8";
        context.Response.Headers.CacheControl = "no-cache";
        var body = context.Response.Body;
        try
        {
            await context.Response.StartAsync(token);
            if (live is null)
            {
                foreach (var fact in ReadJournal(path!, after))
                {
                    await WriteEventAsync(body, fact, kinds, token);
                }
                await WriteRawAsync(body, "event: end\ndata: {}\n\n", token);
                return;
            }

            while (true)
            {
                // Признак закрытия читается до хвоста: закрытый журнал уже не прирастёт, и хвост полон.
                var completed = live.IsCompleted;
                foreach (var fact in live.After(after))
                {
                    await WriteEventAsync(body, fact, kinds, token);
                    after = fact.Number;
                }
                if (completed)
                {
                    await WriteRawAsync(body, "event: end\ndata: {}\n\n", token);
                    return;
                }
                await body.FlushAsync(token);

                var wake = live.WhenAfter(after);
                if (await Task.WhenAny(wake, Task.Delay(Heartbeat, token)) != wake)
                {
                    token.ThrowIfCancellationRequested();
                    await WriteRawAsync(body, ": ping\n\n", token);
                }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            // Клиент ушёл или наблюдатель останавливается: он переподключится с номера.
        }
        catch (IOException)
        {
        }
    }

    private static IEnumerable<Fact> ReadJournal(string path, long after)
    {
        using var reader = new StreamReader(new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete), Encoding.UTF8);
        foreach (var fact in FactJournalReader.ReadAfter(reader, after))
        {
            yield return fact;
        }
    }

    private static async Task WriteEventAsync(Stream body, Fact fact, HashSet<string>? kinds, CancellationToken token)
    {
        if (kinds is not null && !kinds.Contains(fact.Kind))
        {
            return;
        }
        var json = JsonSerializer.Serialize(fact, ObservationJson.Options);
        await WriteRawAsync(body, $"id: {fact.Number.ToString(CultureInfo.InvariantCulture)}\nevent: fact\ndata: {json}\n\n", token);
    }

    private static async Task WriteRawAsync(Stream body, string text, CancellationToken token)
    {
        await body.WriteAsync(Encoding.UTF8.GetBytes(text), token);
        await body.FlushAsync(token);
    }

    private static Task WriteErrorAsync(HttpContext context, int status, string error)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new ObserverError(error), ObservationJson.Options);
    }

    /// <summary><c>after</c> — неотрицательное число, <c>kind</c> — виды через запятую.</summary>
    private static bool TryReadQuery(HttpContext context, out long after, out HashSet<string>? kinds)
    {
        after = 0;
        kinds = null;
        var text = context.Request.Query["after"].ToString();
        if (text.Length > 0 && !long.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out after))
        {
            return false;
        }
        var kind = context.Request.Query["kind"].ToString();
        if (kind.Length > 0)
        {
            kinds = kind.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet(StringComparer.Ordinal);
        }
        return true;
    }

    private static bool HasKey(string header, byte[] expected)
    {
        const string scheme = "Bearer ";
        if (!header.StartsWith(scheme, StringComparison.Ordinal))
            return false;
        var presented = Encoding.UTF8.GetBytes(header[scheme.Length..].Trim());
        return CryptographicOperations.FixedTimeEquals(presented, expected);
    }
}

/// <summary>Запускатель там, где запускать нечем: наблюдатель вне Windows отвечает на всё, кроме запуска.</summary>
public sealed class UnsupportedLauncher : IProgramLauncher
{
    public bool IsProgramRunning() => false;

    public IProgramRun Launch(string? showPath, IFactRecorder facts, IProgramEvents events)
    {
        ArgumentNullException.ThrowIfNull(facts);
        facts.Record(ProgramFactKinds.LaunchFailed, new LaunchFailed(showPath ?? "", "platform", 0));
        throw new ProgramLaunchException("запуск программы есть только на Windows");
    }
}

/// <summary>
/// Версия и коммит сборки. Коммит берётся из суффикса InformationalVersion, который SDK
/// дописывает из SourceRevisionId; скрипт лаборатории передаёт его явно, с пометкой -dirty.
/// </summary>
public sealed record BuildInfo(string Version, string? Commit)
{
    public static BuildInfo Of(Assembly assembly)
    {
        var informational = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "";
        var plus = informational.IndexOf('+');
        return plus < 0
            ? new BuildInfo(informational, null)
            : new BuildInfo(informational[..plus], informational[(plus + 1)..]);
    }
}
