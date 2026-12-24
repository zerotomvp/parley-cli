using System.IO.Pipes;
using System.Diagnostics;
using System.Text;
using System.Text.Json;
using ParleyCli.Serialization;
using Serilog;
using System.Collections.Concurrent;
using ParleyCli.Channels;

namespace ParleyCli.Integrations;

/// <summary>A minimal one-way Claude Code MCP channel server over stdio.</summary>
public sealed class ClaudeChannelServer
{
    private const string LatestSupportedProtocol = "2025-11-25";
    private static readonly TimeSpan SocketCheckInterval = TimeSpan.FromMilliseconds(500);
    private static readonly string Instructions =
        "Parley channel events carry messages from other sessions. Each message starts with its " +
        "channel, sender role, and sequence. A [closed] marker means no reply is expected. " +
        AutomaticDelivery.RecoverGap("<channel>", "<role>");

    private readonly ClaudeEndpointRegistry endpointRegistry;
    private readonly ChannelStore store;
    private readonly AutomaticDelivery delivery;

    private readonly SemaphoreSlim _stdout = new(1, 1);
    private readonly SemaphoreSlim _submission = new(1, 1);
    private readonly TaskCompletionSource _initialized = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ConcurrentDictionary<string, Task> _pipeAliases = new(StringComparer.Ordinal);

    internal ClaudeChannelServer(ClaudeEndpointRegistry endpointRegistry, ChannelStore store,
        AutomaticDelivery delivery)
    {
        this.endpointRegistry = endpointRegistry;
        this.store = store;
        this.delivery = delivery;
    }

    public async Task RunAsync(string sid, CancellationToken ct)
    {
        var pipeName = ClaudeWakeClient.PipeName(sid);
        Log.Verbose("[trace] Claude channel server starting; sid={Sid} pipe={Pipe}", sid, pipeName);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pipe = RunPipesAsync(sid, stop.Token);
        var registration = endpointRegistry.RegisterAsync(sid, stop.Token);
        var mcp = RunMcpAsync(sid, stop.Token);
        var completed = await Task.WhenAny(mcp, pipe);
        Log.Verbose("[trace] Claude channel server component completed; component={Component} status={Status}",
            ReferenceEquals(completed, mcp) ? "mcp" : "pipe", completed.Status);
        try
        {
            await completed;
        }
        catch (Exception ex)
        {
            Log.Verbose(ex, "[trace] Claude channel server component faulted; component={Component}",
                ReferenceEquals(completed, mcp) ? "mcp" : "pipe");
            throw;
        }
        finally
        {
            stop.Cancel();
            ClaudeEndpointRegistrationHandle? registrationHandle = null;
            try { registrationHandle = await registration; }
            catch (OperationCanceledException) { }
            try { await Task.WhenAll(_pipeAliases.Values.Append(mcp).Append(pipe)); }
            catch (OperationCanceledException) { }
            registrationHandle?.Dispose();
            Log.Verbose("[trace] Claude channel server stopped; sid={Sid}", sid);
        }
    }

    private async Task RunMcpAsync(string sid, CancellationToken ct)
    {
        while (await Console.In.ReadLineAsync(ct) is { } line)
        {
            Log.Verbose("[trace] Claude MCP frame received; length={FrameLength}", line.Length);
            ClaudeMcpRequest? request;
            try { request = JsonSerializer.Deserialize(line, ParleyJsonContext.Default.ClaudeMcpRequest); }
            catch (JsonException ex)
            {
                Log.Verbose(ex, "[trace] Claude MCP frame rejected as invalid JSON; length={FrameLength}", line.Length);
                continue;
            }
            if (request?.Method is null)
            {
                Log.Verbose("[trace] Claude MCP frame ignored because method is absent");
                continue;
            }
            Log.Verbose("[trace] Claude MCP request; method={Method} hasId={HasId}", request.Method, request.Id is not null);

            switch (request.Method)
            {
                case "initialize":
                    // Claude Code enables channel notifications on the legacy MCP handshake.
                    var requested = request.Params?.ProtocolVersion;
                    var version = requested is "2024-11-05" or "2025-03-26" or "2025-06-18"
                        ? requested : LatestSupportedProtocol;
                    await WriteAsync(new ClaudeMcpResponse<ClaudeInitializeResult>(
                        "2.0", request.Id,
                        new ClaudeInitializeResult(
                            version,
                            new ClaudeCapabilities(
                                new Dictionary<string, ClaudeEmptyCapability> { ["claude/channel"] = new() }),
                            new ClaudeServerInfo("parley", ServerVersion()),
                            Instructions)), ct);
                    break;
                case "notifications/initialized":
                    if (_initialized.TrySetResult())
                    {
                        // A session id rotation verified before this handshake moved its memberships.
                        foreach (var current in _pipeAliases.Keys.Prepend(sid))
                            await SubmitPendingAsync(current, null, null, ct);
                    }
                    break;
                case "ping":
                    await WriteAsync(new ClaudeMcpResponse<ClaudeEmptyResult>("2.0", request.Id, new()), ct);
                    break;
                case "tools/list":
                    await WriteAsync(new ClaudeMcpResponse<ClaudeToolsListResult>(
                        "2.0", request.Id, new ClaudeToolsListResult([])), ct);
                    break;
                default:
                    if (!request.Method.StartsWith("notifications/", StringComparison.Ordinal) && request.Id is not null)
                        await WriteAsync(new ClaudeMcpErrorResponse(
                            "2.0", request.Id, new ClaudeMcpError(-32601, $"method not found: {request.Method}")), ct);
                    break;
            }
        }
    }

    private Task RunPipesAsync(string sid, CancellationToken ct)
    {
        var deliveryPipe = WakePipe.Name(ClaudeWakeClient.DeliveryPipeHarness, sid, shared: true);
        if (Path.IsPathRooted(deliveryPipe)) Directory.CreateDirectory(Path.GetDirectoryName(deliveryPipe)!);
        return Task.WhenAll(
            RunPipeAsync(sid, ClaudeWakeClient.PipeName(sid), false, ct),
            RunPipeAsync(sid, deliveryPipe, true, ct));
    }

    private async Task RunPipeAsync(string sid, string pipeName, bool automatic, CancellationToken ct)
    {
        var instance = 0L;
        while (!ct.IsCancellationRequested)
        {
            var current = Interlocked.Increment(ref instance);
            try
            {
                Log.Verbose("[trace] Claude pipe server creating instance {Instance}; sid={Sid} pipe={Pipe}", current, sid, pipeName);
                await using var pipe = new NamedPipeServerStream(
                    pipeName, PipeDirection.InOut, 1,
                    PipeTransmissionMode.Byte, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
                Log.Verbose("[trace] Claude pipe server instance {Instance} waiting for connection", current);
                if (!await WaitForClientAsync(pipe, WakePipe.SocketPath(pipeName), ct))
                {
                    Log.Verbose("[trace] Claude pipe server instance {Instance} lost its socket path; listening again", current);
                    continue;
                }
                Log.Verbose("[trace] Claude pipe server instance {Instance} connected", current);
                using var reader = new StreamReader(pipe, Encoding.UTF8, leaveOpen: true);
                await using var writer = new StreamWriter(pipe, new UTF8Encoding(false), leaveOpen: true)
                    { AutoFlush = true };
                var notification = await reader.ReadLineAsync(ct);
                if (notification?.StartsWith(ClaudeWakeClient.RebindPrefix, StringComparison.Ordinal) == true)
                {
                    var newSid = ChannelStore.Validate("session id",
                        notification[ClaudeWakeClient.RebindPrefix.Length..]);
                    await EnsurePipeAliasAsync(newSid, ct);
                    await writer.WriteLineAsync("ok");
                    Log.Verbose("[trace] Claude pipe endpoint rebound; oldSid={OldSid} newSid={NewSid}", sid, newSid);
                    continue;
                }
                var kind = string.IsNullOrEmpty(notification) ? "probe" : "wake";
                Log.Verbose("[trace] Claude pipe server instance {Instance} received {Kind}; notificationLength={NotificationLength} initialized={Initialized}",
                    current, kind, notification?.Length ?? 0, _initialized.Task.IsCompleted);
                if (!string.IsNullOrEmpty(notification))
                {
                    var initializedWait = Stopwatch.StartNew();
                    await _initialized.Task.WaitAsync(ct);
                    Log.Verbose("[trace] Claude pipe server instance {Instance} initialization gate passed after {ElapsedMs}ms", current, initializedWait.ElapsedMilliseconds);
                    Log.Verbose("[trace] Claude pipe server instance {Instance} emitting channel notification", current);
                    if (automatic)
                    {
                        var address = notification.Split(' ');
                        if (address.Length != 2)
                        {
                            await writer.WriteLineAsync("invalid delivery address");
                            continue;
                        }
                        await SubmitPendingAsync(sid, address[0], address[1], ct);
                    }
                    else await NotifyAsync(notification, ct);
                    Log.Verbose("[trace] Claude pipe server instance {Instance} emitted channel notification", current);
                }
                await writer.WriteLineAsync("ok");
                Log.Verbose("[trace] Claude pipe server instance {Instance} acknowledged {Kind}", current, kind);
            }
            catch (IOException ex) when (!ct.IsCancellationRequested)
            {
                Log.Verbose(ex, "[trace] Claude pipe server instance {Instance} ended with I/O failure", current);
            }
            catch (ArgumentOutOfRangeException ex)
            {
                Log.Verbose(ex, "[trace] Claude pipe path is unavailable; pipe={Pipe}", pipeName);
                return;
            }
            catch (Exception ex) when (ex is not OperationCanceledException && !ct.IsCancellationRequested)
            {
                Log.Error(ex,
                    "Claude pipe server instance {Instance} failed unexpectedly; another accept will be attempted",
                    current);
                await Task.Delay(100, ct);
            }
        }
        Log.Verbose("[trace] Claude pipe server loop cancelled; sid={Sid}", sid);
    }

    /// <summary>
    /// Waits for a client, or returns false when the socket path is gone. Two helpers can overlap
    /// under one session id while Claude restarts, and the one that exits removes the path the other
    /// one bound, which would leave a listener nobody can reach.
    /// </summary>
    private static async Task<bool> WaitForClientAsync(
        NamedPipeServerStream pipe, string? socketPath, CancellationToken ct)
    {
        if (socketPath is null)
        {
            await pipe.WaitForConnectionAsync(ct);
            return true;
        }

        using var listening = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var connected = pipe.WaitForConnectionAsync(listening.Token);
        while (await Task.WhenAny(connected, Task.Delay(SocketCheckInterval, ct)) != connected
               && !ct.IsCancellationRequested)
            if (!File.Exists(socketPath)) listening.Cancel();
        try
        {
            await connected;
            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return false; }
    }

    private async Task EnsurePipeAliasAsync(string sid, CancellationToken ct)
    {
        if (_pipeAliases.ContainsKey(sid)) return;
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var task = RunPipeAliasAsync(sid, ready, ct);
        if (!_pipeAliases.TryAdd(sid, task)) return;
        await ready.Task.WaitAsync(ct);
    }

    private async Task RunPipeAliasAsync(string sid, TaskCompletionSource ready, CancellationToken ct)
    {
        // Signal only once the loop has begun. A connecting client can safely race creation: the
        // named-pipe client waits until the first server instance is listening.
        ready.TrySetResult();
        await RunPipesAsync(sid, ct);
    }

    private async Task SubmitPendingAsync(string sid, string? channel, string? role, CancellationToken ct)
    {
        await _submission.WaitAsync(ct);
        try
        {
            foreach (var membership in store.ActiveMembershipsOf(sid))
            {
                if (membership.Wake != "claude" || (channel is not null && membership.Channel != channel)
                    || (role is not null && membership.Role != role)) continue;
                var writing = false;
                try
                {
                    await delivery.DrainAsync(membership.Channel, membership.Role, sid, async (message, previous, token) =>
                    {
                        writing = true;
                        await NotifyAsync(AutomaticDelivery.Format(membership.Channel, message, previous), token);
                        writing = false;
                        return new(WakeStatus.Woken);
                    }, ct);
                }
                catch (Exception ex) when (!writing && ex is (IOException or UnauthorizedAccessException))
                {
                    // One channel's unusable files must not end delivery for the session's others.
                    Log.Error(ex, "Could not deliver pending messages on {Channel} to {Role}",
                        membership.Channel, membership.Role);
                }
            }
        }
        finally { _submission.Release(); }
    }

    private Task NotifyAsync(string content, CancellationToken ct) => WriteAsync(new ClaudeChannelNotification(
        "2.0", "notifications/claude/channel", new ClaudeChannelParams(content)), ct);

    private async Task WriteAsync<T>(T value, CancellationToken ct)
    {
        var json = JsonSerializer.Serialize(value, typeof(T), ParleyJsonContext.Default);
        Log.Verbose("[trace] Claude MCP write queued; frameType={FrameType} length={FrameLength}", typeof(T).Name, json.Length);
        await _stdout.WaitAsync(ct);
        try
        {
            await Console.Out.WriteLineAsync(json.AsMemory(), ct);
            await Console.Out.FlushAsync(ct);
            Log.Verbose("[trace] Claude MCP write completed; frameType={FrameType}", typeof(T).Name);
        }
        finally { _stdout.Release(); }
    }

    private static string ServerVersion() =>
        ParleyVersion.Display;
}
