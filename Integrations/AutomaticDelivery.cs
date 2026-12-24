using ParleyCli.Channels;
using ParleyCli.Models;

namespace ParleyCli.Integrations;

internal enum DeliveryState { Pending, InProgress, Submitted, Received, Uncertain }

internal sealed record ContextRead(List<Message> Messages, List<Message> Claimed);

/// <summary>Messages a joining session must receive itself, and the checkpoint that prints them.</summary>
internal sealed record EarlierMessages(IReadOnlyList<int> Sequences, int LastSeen);

internal sealed class AutomaticDelivery(ChannelStore store)
{
    public static bool Supports(string? wake) => wake is "claude" or "codex";

    public static string RecoverGap(string channel, string role) =>
        "\"previous #N\" in a message header names the message sent to your role before it. If #N never reached "
        + $"your context, run parley recv {channel} --as {role} --last-seen <seq> once, in the foreground, where "
        + "<seq> is the highest sequence you saw before the gap, or N-1 if you saw none.";

    public static string Format(string channel, Message message, int? previous) =>
        $"[Parley #{message.Seq} · {channel} · from {message.From}"
        + (previous is null ? "]" : $" · previous #{previous}]")
        + (message.Closed == true ? " [closed]" : "") + "\n" + message.Text;

    public static bool IsFor(Message message, RosterEntryWire? membership) =>
        membership is not null && Guid.TryParseExact(message.Id, "N", out _)
        && message.DeliveryTargets?.Any(target => target.Role == membership.Role
            && target.Claim == membership.DeliveryClaim) == true;

    public async Task DrainAsync(string channel, string role, string sid,
        Func<Message, int?, CancellationToken, Task<WakeResult>> submit, CancellationToken ct)
    {
        foreach (var message in store.ReadAll(channel))
        {
            ct.ThrowIfCancellationRequested();
            var membership = store.MembershipOf(channel, role);
            if (membership?.Sid != sid || !IsFor(message, membership)) continue;
            if (!TryClaim(channel, role, message)) continue;

            var transcript = store.ReadAll(channel);
            var current = transcript.Find(entry => entry.Id == message.Id);
            var recipient = store.MembershipOf(channel, role);
            if (current is null || !IsFor(current, recipient))
            {
                File.Delete(PathFor(channel, role, message));
                continue;
            }

            var previous = transcript.FindLast(entry => entry.Seq < current.Seq && IsFor(entry, recipient))?.Seq;
            WakeResult result;
            try { result = await submit(current, previous, ct); }
            catch
            {
                SetState(channel, role, message, DeliveryState.Uncertain);
                throw;
            }
            if (result.Status == WakeStatus.Woken)
                SetState(channel, role, message, DeliveryState.Submitted);
            else if (result.Status is WakeStatus.Unavailable or WakeStatus.Rejected)
            {
                File.Delete(PathFor(channel, role, message));
                break;
            }
            else
            {
                SetState(channel, role, message, DeliveryState.Uncertain);
                break;
            }
        }
    }

    public ContextRead ReadForContext(string channel, string role, string sid, IReadOnlyList<Message> snapshot,
        int after, IReadOnlySet<string>? replay)
    {
        store.VerifyMembership(channel, role, sid);
        var membership = store.MembershipOf(channel, role);
        var messages = new List<Message>();
        var claimed = new List<Message>();
        foreach (var message in snapshot)
        {
            if (!message.IsFor(role) || store.IsSameSession(channel, message.Sid, sid)) continue;
            if (!IsFor(message, membership))
            {
                if (message.Seq > after) messages.Add(message);
                continue;
            }

            var state = State(channel, role, message);
            var replayRequested = replay?.Contains(message.Id!) == true;
            var recovery = state == DeliveryState.Uncertain && replayRequested;
            if ((state == DeliveryState.Pending || recovery) && TryClaim(channel, role, message, recovery))
            {
                messages.Add(message);
                claimed.Add(message);
            }
            else if (replayRequested && state is DeliveryState.Received or DeliveryState.Submitted)
                messages.Add(message);
        }
        return new(messages, claimed);
    }

    /// <summary>
    /// The messages a nonblocking receive from <see cref="EarlierMessages.LastSeen"/> prints and
    /// automatic delivery never submits to the current claim. Pending messages of that claim are
    /// left out because automatic delivery still owns them.
    /// </summary>
    public EarlierMessages FindEarlier(string channel, string role, string sid)
    {
        var membership = store.MembershipOf(channel, role);
        var cursor = store.GetCursor(channel, sid);
        var addressed = store.ReadAll(channel).Where(message => message.IsFor(role)
            && !store.IsSameSession(channel, message.Sid, sid)).ToLookup(message => IsFor(message, membership));
        var claimed = addressed[true].Select(message => (message.Seq, State: State(channel, role, message))).ToList();
        // Starting above every delivered message keeps the receive from replaying them.
        var lastSeen = claimed.Where(message => IsDelivered(message.State))
            .Select(message => message.Seq).Append(cursor).Max();
        var sequences = addressed[false].Where(message => message.Seq > cursor).Select(message => message.Seq)
            .Concat(claimed.Where(message => message.Seq > lastSeen && message.State == DeliveryState.Uncertain)
                .Select(message => message.Seq));
        return new(sequences.Order().ToList(), lastSeen);
    }

    /// <summary>The last sequence before the first message for the role that its owner never received.</summary>
    public int ReceivedThrough(string channel, string role, RosterEntryWire owner)
    {
        var transcript = store.ReadAll(channel);
        var cursor = store.GetCursor(channel, owner.Sid);
        var missed = transcript.Find(message => message.IsFor(role)
            && !store.IsSameSession(channel, message.Sid, owner.Sid)
            && !(IsFor(message, owner) ? IsDelivered(State(channel, role, message)) : message.Seq <= cursor));
        return missed is null ? transcript.Count : missed.Seq - 1;
    }

    private static bool IsDelivered(DeliveryState state) =>
        state is DeliveryState.Submitted or DeliveryState.Received;

    public DeliveryState State(string channel, string role, Message message)
    {
        var path = PathFor(channel, role, message);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var value = reader.ReadToEnd();
            return Enum.TryParse<DeliveryState>(value, out var state) ? state
                : DateTime.UtcNow - File.GetLastWriteTimeUtc(path) < ClaimLifetime
                    ? DeliveryState.InProgress : DeliveryState.Uncertain;
        }
        catch (FileNotFoundException) { return DeliveryState.Pending; }
        catch (DirectoryNotFoundException) { return DeliveryState.Pending; }
    }

    private static readonly TimeSpan ClaimLifetime = TimeSpan.FromSeconds(30);

    private bool TryClaim(string channel, string role, Message message, bool recovery = false)
    {
        var path = PathFor(channel, role, message) + (recovery ? ".recovery" : "");
        Directory.CreateDirectory(store.DeliveryDirectory(channel));
        // A receive that died after claiming a recovery must not hide the message from the next one.
        if (recovery && DateTime.UtcNow - File.GetLastWriteTimeUtc(path) >= ClaimLifetime) File.Delete(path);
        try
        {
            using var claim = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
            return true;
        }
        catch (IOException) when (File.Exists(path)) { return false; }
    }

    public void MarkReceived(string channel, string role, Message message) =>
        SetState(channel, role, message, DeliveryState.Received);

    private string PathFor(string channel, string role, Message message) =>
        Path.Combine(store.DeliveryDirectory(channel), $"{message.Id}.{role}");

    private void SetState(string channel, string role, Message message, DeliveryState state)
    {
        var path = PathFor(channel, role, message);
        var temp = path + $".{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(temp, state.ToString());
            File.Move(temp, path, overwrite: true);
        }
        finally { File.Delete(temp); }
    }
}
