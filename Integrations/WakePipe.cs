using System.Diagnostics;
using System.IO.Pipes;
using System.Security.Cryptography;
using System.Text;
using Serilog;

namespace ParleyCli.Integrations;

/// <summary>Shared same-user named-pipe transport for harness wake adapters.</summary>
internal static class WakePipe
{
    internal static string Name(string harness, string sid, bool shared = false)
    {
        var home = Environment.GetEnvironmentVariable("PARLEY_HOME");
        // DoNotVerify: a missing home must not resolve to "" and a store in the working directory.
        if (string.IsNullOrWhiteSpace(home))
            home = Path.Combine(
                Environment.GetFolderPath(
                    Environment.SpecialFolder.UserProfile, Environment.SpecialFolderOption.DoNotVerify),
                ".parley");
        var root = Path.GetFullPath(home);
        var identity = $"{root}\n{sid}";
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(identity))).ToLowerInvariant();
        if (shared && !OperatingSystem.IsWindows())
        {
            // Unix named pipes are sockets. Putting this one in the shared store avoids
            // depending on both processes having the same temporary directory.
            var socket = Path.Combine(root, $".claude-{hash[..24]}");
            if (Encoding.UTF8.GetByteCount(socket) <= 103) return socket;
        }
        return $"parley-{harness}-{hash[..24]}";
    }

    /// <summary>The socket file behind a pipe name (.NET keeps unrooted names in the temporary
    /// directory), or null on Windows, where pipes are not files.</summary>
    internal static string? SocketPath(string pipeName) =>
        OperatingSystem.IsWindows() ? null
        : Path.IsPathRooted(pipeName) ? pipeName
        : Path.Combine(Path.GetTempPath(), $"CoreFxPipe_{pipeName}");

    internal static async Task<WakeResult> SendAsync(
        string harness,
        string sid,
        string? notification,
        CancellationToken ct,
        TimeSpan timeout,
        bool shared = false)
    {
        var operation = Guid.NewGuid().ToString("N")[..8];
        var pipeName = Name(harness, sid, shared);
        var kind = notification is null ? "probe" : "wake";
        var elapsed = Stopwatch.StartNew();
        var connected = false;
        Log.Verbose("[trace] {Harness} pipe client {Operation} begin; kind={Kind} sid={Sid} pipe={Pipe} notificationLength={NotificationLength}",
            harness, operation, kind, sid, pipeName, notification?.Length ?? 0);
        try
        {
            await using var pipe = new NamedPipeClientStream(
                ".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(timeout);
            Log.Verbose("[trace] {Harness} pipe client {Operation} connecting; timeoutMs={TimeoutMs}",
                harness, operation, timeout.TotalMilliseconds);
            await pipe.ConnectAsync(deadline.Token);
            connected = true;

            await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true)
                { AutoFlush = true };
            using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
            await writer.WriteLineAsync(notification ?? string.Empty);
            var response = await reader.ReadLineAsync(deadline.Token);
            Log.Verbose("[trace] {Harness} pipe client {Operation} completed after {ElapsedMs}ms; acknowledged={Acknowledged}",
                harness, operation, elapsed.ElapsedMilliseconds, response == "ok");
            return response == "ok"
                ? new(WakeStatus.Woken)
                : new(WakeStatus.Failed, response ?? $"{harness} channel closed without acknowledging the notice.");
        }
        catch (ArgumentOutOfRangeException ex)
        {
            Log.Verbose(ex, "[trace] {Harness} pipe client {Operation} has no usable path; pipe={Pipe}",
                harness, operation, pipeName);
            return new(WakeStatus.Unavailable);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or TimeoutException or OperationCanceledException)
        {
            if (ct.IsCancellationRequested) throw new OperationCanceledException(ct);
            Log.Verbose(ex,
                "[trace] {Harness} pipe client {Operation} failed after {ElapsedMs}ms; kind={Kind} connected={Connected} classification={Classification}",
                harness, operation, elapsed.ElapsedMilliseconds, kind, connected,
                connected ? "failed" : "unavailable");
            return connected ? new(WakeStatus.Failed, ex.Message) : new(WakeStatus.Unavailable);
        }
    }
}
