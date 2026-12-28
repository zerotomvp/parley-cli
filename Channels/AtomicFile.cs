using System.Diagnostics;

namespace ParleyCli.Channels;

internal static class AtomicFile
{
    private static readonly TimeSpan ReaderTimeout = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Replaces <paramref name="path"/> with <paramref name="temp"/>. Windows refuses the
    /// replacement while another process has the target open, even for shared reading. Parley's
    /// readers close it within milliseconds, so a refused replacement is tried again for a while.
    /// </summary>
    public static void Replace(string temp, string path)
    {
        var started = Stopwatch.GetTimestamp();
        while (true)
        {
            try
            {
                File.Move(temp, path, overwrite: true);
                return;
            }
            catch (Exception ex) when (OperatingSystem.IsWindows()
                && ex is UnauthorizedAccessException
                    or (IOException and not (FileNotFoundException or DirectoryNotFoundException))
                && Stopwatch.GetElapsedTime(started) < ReaderTimeout)
            {
                Thread.Sleep(10);
            }
        }
    }
}
