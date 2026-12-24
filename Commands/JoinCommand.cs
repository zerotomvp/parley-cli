using System.CommandLine;
using Microsoft.Extensions.DependencyInjection;
using ParleyCli.Channels;
using ParleyCli.Integrations;
using Spectre.Console;
using static ParleyCli.Commands.CommandHelpers;

namespace ParleyCli.Commands;

/// <summary>
/// Claim a role on a channel. Binds the role to this session's id so no other session can send or
/// receive as it; a second session claiming the same role is rejected (use --force to take it over,
/// e.g. after a restart under a new session id). Required before send/recv.
/// </summary>
public static class JoinCommand
{
    public static Command Create()
    {
        var channelArg = new Argument<string>("channel")
        {
            Description = "Channel name. Add a random 5-letter suffix to avoid collisions, e.g. review-xyzab."
        };
        var forceOpt = new Option<bool>("--force")
        {
            Description = "Take over the role even if another session holds it (for reclaiming after a restart)"
        };
        var wakeOpt = new Option<string>("--wake")
        {
            Description = $"Wake type: detect resolves the current harness; explicit values: {HarnessCatalog.SupportedWakeValues}",
            DefaultValueFactory = _ => "detect"
        };

        var command = new Command("join", "Claim a role on a channel (required before send/recv). Role via --as.")
        {
            channelArg, forceOpt, wakeOpt
        };

        command.SetAction(Safe(async (pr, ct) =>
        {
            ApplyLogLevel(pr);
            HarnessCatalog.TraceDetection();
            var store = Cli.Services.GetRequiredService<ChannelStore>();
            var wakeClients = Cli.Services.GetRequiredService<WakeClientFactory>();
            var delivery = Cli.Services.GetRequiredService<AutomaticDelivery>();
            var claudeSessions = Cli.Services.GetRequiredService<ClaudeSessionResolver>();

            var channel = ChannelStore.Validate("channel", pr.GetValue(channelArg)!);
            var me = ResolveIdentity(pr);
            var force = pr.GetValue(forceOpt);
            var requestedWake = pr.GetValue(wakeOpt)!;
            var wake = ResolveWake(requestedWake);
            EnsureWakeMatchesActiveHarness(wake);

            ClaudeProcessCorrelation? claudeProcess = null;
            WakeResult? claudeEndpoint = null;
            if (wake == "claude")
            {
                await claudeSessions.TryRepairMembershipAsync(channel, me.Role, me.Sid, ct);
                claudeProcess = await claudeSessions.CaptureAsync(me.Sid, ct);
                claudeEndpoint = await claudeSessions.EnsureEndpointAsync(me.Sid, claudeProcess, ct);
            }

            var result = store.Join(channel, me.Role, me.Sid, wake, force, claudeProcess,
                owner => delivery.ReceivedThrough(channel, me.Role, owner));
            var msg = result switch
            {
                ChannelStore.JoinResult.AlreadyYours => $"already holds role [blue]{Markup.Escape(me.Role)}[/]",
                ChannelStore.JoinResult.Reclaimed    => $"reclaimed role [blue]{Markup.Escape(me.Role)}[/] (was another session)",
                _                                    => $"joined [blue]{Markup.Escape(channel)}[/] as [blue]{Markup.Escape(me.Role)}[/]",
            };
            Stderr.MarkupLine($"[green]✓[/] {msg} [grey](sid {Markup.Escape(ShortSid(me.Sid))})[/]");
            var resolution = requestedWake.Equals("detect", StringComparison.OrdinalIgnoreCase)
                ? "detected from the active harness"
                : "selected explicitly";
            Stderr.MarkupLine($"[green]✓[/] wake type [blue]{Markup.Escape(wake)}[/] persisted ({resolution})");
            var checkpoint = result == ChannelStore.JoinResult.Reclaimed
                ? store.GetCursor(channel, me.Sid)
                : 0;
            var wakeClient = wakeClients.Create(wake);
            if (wakeClient is not null)
            {
                var probe = claudeEndpoint ?? await wakeClient.ProbeAsync(me.Sid, ct);
                if (probe.Status == WakeStatus.Woken)
                {
                    var subject = HarnessCatalog.Get(wake).EndpointSubject;
                    Stderr.MarkupLine($"[green]✓[/] live {Markup.Escape(wakeClient.TransportName)} endpoint is available for this {subject}");
                    Stderr.MarkupLine(AutomaticDelivery.Supports(wake)
                        ? "[grey]Do not maintain a blocking recv listener. Incoming messages arrive through the live integration.[/]"
                        : "[grey]Do not maintain a blocking recv listener. Incoming notifications will tell you to receive.[/]");
                    Stderr.MarkupLine($"[grey]Recovery: parley recv {Markup.Escape(channel)} --as {Markup.Escape(me.Role)} --last-seen {checkpoint}[/]");
                }
                else
                {
                    var detail = probe.Status == WakeStatus.Failed && !string.IsNullOrWhiteSpace(probe.Error)
                        ? $" ({Markup.Escape(probe.Error)})"
                        : "";
                    Stderr.MarkupLine($"[yellow]Note:[/] wake type is configured, but its live endpoint is unavailable{detail}; keep this foreground listener running:");
                    Stderr.MarkupLine($"[grey]parley recv {Markup.Escape(channel)} --as {Markup.Escape(me.Role)} --last-seen {checkpoint} --wait[/]");
                    Stderr.MarkupLine("[yellow]Do not move the fallback listener into the background; its output must reach model context.[/]");
                }
            }
            else
            {
                Stderr.MarkupLine("[yellow]Note:[/] wake type never disables automatic wake-up; keep this foreground listener running:");
                Stderr.MarkupLine($"[grey]parley recv {Markup.Escape(channel)} --as {Markup.Escape(me.Role)} --last-seen {checkpoint} --wait[/]");
                Stderr.MarkupLine("[yellow]Do not move the fallback listener into the background; its output must reach model context.[/]");
            }
            if (AutomaticDelivery.Supports(wake))
                Stderr.MarkupLine($"[grey]{Markup.Escape(AutomaticDelivery.RecoverGap(channel, me.Role))}[/]");
            NoteEarlierMessages(channel, me.Role, delivery.FindEarlier(channel, me.Role, me.Sid));
            return 0;
        }));

        return command;
    }

    private static void NoteEarlierMessages(string channel, string role, EarlierMessages earlier)
    {
        const int listed = 10;
        var count = earlier.Sequences.Count;
        if (count == 0) return;
        var sequences = string.Join(", ", earlier.Sequences.Take(listed).Select(seq => $"#{seq}"))
            + (count > listed ? $" and {count - listed} more" : "");
        Stderr.MarkupLine($"[yellow]Note:[/] {count} earlier {(count == 1 ? "message" : "messages")} for [blue]{Markup.Escape(role)}[/] "
            + $"{(count == 1 ? "is" : "are")} unread and will not be delivered automatically: {sequences}. To read {(count == 1 ? "it" : "them")}, run once, in the foreground:");
        // Written directly because the console wraps long lines, which would break the command.
        Console.Error.WriteLine($"parley recv {channel} --as {role} --last-seen {earlier.LastSeen}");
    }

    private static string ResolveWake(string requested)
    {
        requested = requested.ToLowerInvariant();
        if (requested == "never" || HarnessCatalog.Find(requested) is not null) return requested;
        if (requested != "detect")
            throw new ArgumentException($"--wake must be detect or one of: {HarnessCatalog.SupportedWakeValues}.");
        var detection = HarnessCatalog.InspectEnvironment();
        if (detection.IsPartial) throw PartialHarnessError(detection.Harness!);
        if (detection.Harness is { } harness) return harness.Wake;
        throw new ArgumentException(
            "No supported harness detected. Pass --wake never for a manual session.");
    }

    private static void EnsureWakeMatchesActiveHarness(string wake)
    {
        if (wake == "never") return;

        var detection = HarnessCatalog.InspectEnvironment();
        if (detection.IsPartial) throw PartialHarnessError(detection.Harness!);
        if (detection.Harness is not { } activeHarness || activeHarness.Wake == wake)
            return;

        throw new ArgumentException(
            $"The active harness is {activeHarness.Wake}, so it cannot join with --wake {wake}. " +
            "Wake type identifies the session's actual harness; matching an existing role's wake type " +
            "does not make a cross-harness takeover valid. Join as another role or use a new channel, " +
            "and inform the other participants of the change.");
    }

    private static ArgumentException PartialHarnessError(HarnessDefinition harness) => new(
        $"{harness.DisplayName} appears active, but {harness.SessionIdEnvironmentVariable} is unavailable. " +
        "Ask the model to rerun this join through its shell tool instead of using a direct shell command.");
}
