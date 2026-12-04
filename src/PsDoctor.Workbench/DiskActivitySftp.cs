using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace PsDoctor.Workbench;

internal sealed record DiskActivitySftp(string Target, string RemoteDirectory, string? KnownHostsFile = null)
{
    private const string Configuration = "source.ssh.json";
    private static readonly JsonSerializerOptions Json = new() { PropertyNameCaseInsensitive = true };

    public static DiskActivitySftp? Load(string folder)
    {
        var path = Path.Combine(folder, Configuration);
        if (!File.Exists(path)) return null;
        var source = JsonSerializer.Deserialize<DiskActivitySftp>(File.ReadAllText(path), Json);
        if (source is null || source.Target is null || source.RemoteDirectory is null ||
            !Regex.IsMatch(source.Target, @"\A[A-Za-z0-9_][A-Za-z0-9_.-]*(?:@[A-Za-z0-9_][A-Za-z0-9_.-]*)?\z") ||
            !source.RemoteDirectory.StartsWith('/') || source.RemoteDirectory.Any(char.IsControl) ||
            source.RemoteDirectory.IndexOfAny(['*', '?', '[', ']', '"', '\\']) >= 0)
            throw new JsonException($"Неверный адрес или папка в {Configuration}.");
        return source with { RemoteDirectory = source.RemoteDirectory.TrimEnd('/') };
    }

    public async Task RefreshAsync(string folder)
    {
        var scratch = Path.Combine(folder, $".sftp-{Guid.NewGuid():N}");
        var analysis = Path.Combine(scratch, "Analysis");
        Directory.CreateDirectory(analysis);
        try
        {
            var today = DateTime.UtcNow;
            await TransferAsync(folder, [
                $"lcd {Quote(scratch)}",
                $"-get -p {Glob($"{today:yyyyMMdd}-*.jsonl")}",
                $"-get -p {Glob($"{today.AddDays(-1):yyyyMMdd}-*.jsonl")}",
                $"lcd {Quote(analysis)}",
                $"-get -p {Glob("Analysis/*.json")}",
            ], TimeSpan.FromSeconds(25));
            CopyChanges(scratch, folder, "*.jsonl");
            CopyChanges(analysis, Path.Combine(folder, "Analysis"), "*.json");
        }
        finally
        {
            // Во временных папках только файлы, полученные этой передачей.
            foreach (var file in Directory.EnumerateFiles(analysis)) File.Delete(file);
            foreach (var file in Directory.EnumerateFiles(scratch)) File.Delete(file);
            Directory.Delete(analysis);
            Directory.Delete(scratch);
        }
    }

    public async Task<string> DownloadTraceAsync(string folder, string name)
    {
        if (!Regex.IsMatch(name, @"\A[A-Za-z0-9_-]+\.etl\z"))
            throw new ArgumentException("Неверное имя трассы.", nameof(name));
        var target = Path.Combine(folder, name);
        var partial = target + $".{Guid.NewGuid():N}.part";
        try
        {
            await TransferAsync(folder, [$"get {Quote($"{RemoteDirectory}/{name}")} {Quote(partial)}"],
                TimeSpan.FromMinutes(3));
            File.Move(partial, target, overwrite: true);
            return target;
        }
        finally
        {
            if (File.Exists(partial)) File.Delete(partial);
        }
    }

    private async Task TransferAsync(string folder, string[] commands, TimeSpan timeout)
    {
        var start = new ProcessStartInfo("sftp")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
        };
        foreach (var argument in new[] { "-b", "-", "-o", "BatchMode=yes", "-o", "StrictHostKeyChecking=yes",
                     "-o", "UpdateHostKeys=no", "-o", "ConnectTimeout=5", "-o", "ServerAliveInterval=5",
                     "-o", "ServerAliveCountMax=2" })
            start.ArgumentList.Add(argument);
        if (KnownHostsFile is { Length: > 0 } keys)
        {
            var path = Path.GetFullPath(keys, Path.GetFullPath(folder)).Replace('\\', '/');
            start.ArgumentList.Add("-o");
            start.ArgumentList.Add("UserKnownHostsFile=" + Quote(path));
            start.ArgumentList.Add("-o");
            start.ArgumentList.Add("GlobalKnownHostsFile=none");
        }
        start.ArgumentList.Add(Target);
        using var process = Process.Start(start) ?? throw new IOException("SFTP не запустился.");
        using var deadline = new CancellationTokenSource(timeout);
        var errors = process.StandardError.ReadToEndAsync();
        var output = process.StandardOutput.ReadToEndAsync();
        try
        {
            await process.StandardInput.WriteAsync(string.Join('\n', commands) + "\n");
            process.StandardInput.Close();
            await process.WaitForExitAsync(deadline.Token);
        }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            throw new IOException("Истекло время ожидания SFTP.");
        }

        if (process.ExitCode != 0)
        {
            var error = (await errors).Trim();
            if (error.Length == 0) error = (await output).Trim();
            throw new IOException(error.Length == 0 ? $"SFTP завершился с кодом {process.ExitCode}." : error);
        }
    }

    private static string Quote(string value) =>
        "\"" + value.Replace('\\', '/').Replace("\"", "\\\"").Replace("\r", "").Replace("\n", "") + "\"";

    // В кавычках sftp читает звёздочку буквально, поэтому здесь экранируем только части пути.
    private string Glob(string pattern) => RemoteDirectory.Replace(" ", "\\ ").Replace("'", "\\'") + "/" + pattern;

    private static void CopyChanges(string from, string to, string filter)
    {
        foreach (var file in Directory.EnumerateFiles(from, filter))
        {
            Directory.CreateDirectory(to);
            var previous = new FileInfo(Path.Combine(to, Path.GetFileName(file)));
            var current = new FileInfo(file);
            if (previous.Exists && previous.Length == current.Length && previous.LastWriteTimeUtc == current.LastWriteTimeUtc)
                continue;
            File.Move(file, previous.FullName, overwrite: true);
        }
    }
}
