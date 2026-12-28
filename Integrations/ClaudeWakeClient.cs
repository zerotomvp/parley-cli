namespace ParleyCli.Integrations;

/// <summary>Best-effort wake delivery to a live Parley Claude channel subprocess.</summary>
public sealed class ClaudeWakeClient : IWakeClient
{
    public string Name => "Claude Code";
    public string TransportName => "Claude Code channel";

    public Task<WakeResult> ProbeAsync(string sid, CancellationToken ct) =>
        WakePipe.SendAsync(DeliveryPipeHarness, sid, null, ct, TimeSpan.FromMilliseconds(500), shared: true);

    public async Task<WakeResult> WakeAsync(string sid, string notification, CancellationToken ct) =>
        await WakePipe.SendAsync("claude", sid, notification, ct, TimeSpan.FromSeconds(2));

    public Task<WakeResult> RebindAsync(string oldSid, string newSid, CancellationToken ct) =>
        WakePipe.SendAsync(DeliveryPipeHarness, oldSid, RebindPrefix + newSid, ct, TimeSpan.FromSeconds(2), shared: true);

    internal Task<WakeResult> DeliverAsync(string sid, string channel, string role, CancellationToken ct) =>
        WakePipe.SendAsync(DeliveryPipeHarness, sid, $"{channel} {role}", ct, TimeSpan.FromSeconds(2), shared: true);

    internal const string RebindPrefix = "@parley/rebind:";
    // Short: this name becomes a socket path in the temporary directory when the store's path is
    // too long, and macOS allows 104 characters, 49 of which its temporary directory takes.
    internal const string DeliveryPipeHarness = "claude-msg";

    internal static string PipeName(string sid) => WakePipe.Name("claude", sid);
}
