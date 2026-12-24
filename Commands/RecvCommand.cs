using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using ParleyCli.Channels;
using ParleyCli.Integrations;
using Spectre.Console;
using static ParleyCli.Commands.CommandHelpers;

namespace ParleyCli.Commands;

/// <summary>
/// Read peer messages after the model's explicit last-seen checkpoint and advance the CLI's
/// diagnostic delivery cursor.
/// With --wait, blocks until at least one unread peer message arrives (or timeout).
/// </summary>
public static class RecvCommand
{
    public static Command Create()
    {
        var channelArg = new Argument<string>("channel")
        {
            Description = "Channel name. Add a random 5-letter suffix to avoid collisions, e.g. review-xyzab."
        };
        var waitOpt = new Option<bool>("--wait", "-w")
        {
            Description = "Block until an unread message from another session arrives"
        };
        var lastSeenOpt = new Option<int>("--last-seen")
        {
            Description = "Highest transcript sequence actually present in this model's context (use 0 if none)",
            Required = true
        };
        var timeoutOpt = new Option<int>("--timeout", "-t")
        {
            Description = "Seconds to bound the wait (with --wait); 0 or omitted = wait indefinitely until a message arrives",
            DefaultValueFactory = _ => 0
        };
        var jsonOpt = new Option<bool>("--json") { Description = "Emit messages as JSONL" };

        var command = new Command("recv", "Read unread peer messages (optionally waiting for one to arrive).")
        {
            channelArg, lastSeenOpt, waitOpt, timeoutOpt, jsonOpt
        };

        command.SetAction(Safe(async (pr, ct) =>
        {
            ApplyLogLevel(pr);
            var store = Cli.Services.GetRequiredService<ChannelStore>();
            var delivery = Cli.Services.GetRequiredService<AutomaticDelivery>();
            var claudeSessions = Cli.Services.GetRequiredService<ClaudeSessionResolver>();

            var channel = ChannelStore.Validate("channel", pr.GetValue(channelArg)!);
            var me = ResolveIdentity(pr);
            var wait = pr.GetValue(waitOpt);
            var timeout = pr.GetValue(timeoutOpt);
            var json = pr.GetValue(jsonOpt);
            var lastSeen = pr.GetValue(lastSeenOpt);

            if (lastSeen < 0)
            {
                Stderr.MarkupLine("[red]Error:[/] --last-seen must be 0 or a positive transcript sequence.");
                return 1;
            }

            // Must have joined as this role from this session before receiving.
            await claudeSessions.TryRepairMembershipAsync(channel, me.Role, me.Sid, ct);
            store.VerifyMembership(channel, me.Role, me.Sid);

            var snapshot = store.ReadAll(channel);
            if (lastSeen > snapshot.Count)
            {
                Stderr.MarkupLine($"[red]Error:[/] --last-seen {lastSeen} is ahead of the transcript (latest is {snapshot.Count}).");
                return 1;
            }

            var emittedThrough = store.GetCursor(channel, me.Sid);
            var membership = store.MembershipOf(channel, me.Role);
            var replay = new HashSet<string>(StringComparer.Ordinal);
            var submittedThrough = 0;
            foreach (var message in snapshot.Where(message => AutomaticDelivery.IsFor(message, membership)))
            {
                var state = delivery.State(channel, me.Role, message);
                if (state is DeliveryState.Submitted or DeliveryState.Received)
                    submittedThrough = message.Seq;
                if (message.Seq > lastSeen && state is DeliveryState.Submitted or DeliveryState.Received or DeliveryState.Uncertain)
                    replay.Add(message.Id!);
            }
            if (lastSeen < emittedThrough)
                Stderr.MarkupLine($"[yellow]Note:[/] replaying from model checkpoint [blue]{lastSeen}[/]; this CLI previously emitted through [blue]{emittedThrough}[/].");
            else if (lastSeen > Math.Max(emittedThrough, submittedThrough))
                Stderr.MarkupLine($"[yellow]Note:[/] model checkpoint [blue]{lastSeen}[/] is ahead of this CLI's delivery checkpoint [blue]{emittedThrough}[/]; replaying from [blue]{emittedThrough}[/] to avoid skipping a message.");

            // Either checkpoint can lag reality: CLI output may have been backgrounded before it
            // reached model context, while a model may mistake a numbered wake notice for the
            // message itself. The lower checkpoint gives at-least-once delivery in both cases.
            var receiveAfter = Math.Min(lastSeen, emittedThrough);
            var read = delivery.ReadForContext(channel, me.Role, me.Sid, snapshot, receiveAfter, replay);

            if (read.Messages.Count == 0 && wait)
            {
                Stderr.MarkupLine(timeout > 0
                    ? $"[cyan]Waiting up to {timeout}s for a message…[/]"
                    : "[cyan]Waiting for a message (no timeout — Ctrl+C to stop)…[/]");
                var (satisfied, waited) = await store.WaitForMessages(channel, timeout, messages =>
                {
                    // An unconfirmed submission may never have reached the model, so the wait ends with it.
                    foreach (var message in messages.Where(message => message.Seq > lastSeen
                                 && AutomaticDelivery.IsFor(message, membership)
                                 && delivery.State(channel, me.Role, message) == DeliveryState.Uncertain))
                        replay.Add(message.Id!);
                    read = delivery.ReadForContext(channel, me.Role, me.Sid, messages, receiveAfter, replay);
                    return read.Messages.Count > 0 || messages.Any(message => message.Seq > lastSeen
                        && AutomaticDelivery.IsFor(message, membership)
                        && delivery.State(channel, me.Role, message) == DeliveryState.Submitted);
                }, ct);
                // Only reachable with a finite --timeout; an indefinite wait never returns unsatisfied.
                if (!satisfied)
                {
                    Stderr.MarkupLine($"[yellow]No new message within {timeout}s.[/] Run again to keep waiting.");
                    return 2; // timeout: nothing yet
                }
                snapshot = waited;
                if (read.Messages.Count == 0)
                {
                    NoteDeliveredByIntegration(channel, me.Role, lastSeen,
                        waited.Where(message => message.Seq > lastSeen && AutomaticDelivery.IsFor(message, membership)));
                    return 0;
                }
            }

            var unread = read.Messages;
            if (unread.Count == 0)
            {
                Stderr.MarkupLine("[grey]No new messages.[/]");
                return 0;
            }

            PrintMessages(unread, json);
            foreach (var message in read.Claimed) delivery.MarkReceived(channel, me.Role, message);
            store.SetCursor(channel, me.Sid, Math.Max(emittedThrough, snapshot[^1].Seq));
            var checkpoint = Math.Max(lastSeen, unread[^1].Seq);
            var wake = store.MembershipOf(channel, me.Role)?.Wake ?? "never";
            if (wake == "never")
                Stderr.MarkupLine($"[cyan]Checkpoint:[/] {checkpoint} [grey]· foreground only: parley recv {Markup.Escape(channel)} --as {Markup.Escape(me.Role)} --last-seen {checkpoint} --wait[/]");
            else
                Stderr.MarkupLine($"[cyan]Checkpoint:[/] {checkpoint}");
            NoteIfClosed(unread);
            return 0;
        }));

        return command;
    }
}
