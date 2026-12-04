namespace PsDoctor.Observer;

internal static class DiskJournalRetention
{
    public static bool IsStorageError(Exception error) =>
        error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException;

    public static void Trim(string directory, string pattern, Func<FileInfo, bool> owns, DateTime cutoff, long maxBytes)
    {
        if (!Directory.Exists(directory)) return;
        long kept = 0;
        foreach (var file in new DirectoryInfo(directory).EnumerateFiles(pattern).Where(owns)
                     .OrderByDescending(file => file.LastWriteTimeUtc).ThenBy(file => file.Name, StringComparer.Ordinal))
        {
            try
            {
                if (file.LastWriteTimeUtc < cutoff || file.Length > maxBytes - kept) file.Delete();
                else kept += file.Length;
            }
            catch (FileNotFoundException) { }
        }
    }
}
