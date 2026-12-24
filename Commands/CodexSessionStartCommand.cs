using System.CommandLine;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Extensions.DependencyInjection;
using ParleyCli.Channels;
using ParleyCli.Integrations;
using ParleyCli.Serialization;
using static ParleyCli.Commands.CommandHelpers;

namespace ParleyCli.Commands;

internal static class CodexSessionStartCommand
{
    public static Command Create()
    {
        var command = new Command("codex", "Submit queued Parley messages from a Codex SessionStart hook");
        command.SetAction(Safe(async (pr, ct) =>
        {
            ApplyLogLevel(pr);
            var input = await JsonSerializer.DeserializeAsync(Console.OpenStandardInput(),
                ParleyJsonContext.Default.CodexSessionStart, ct);
            if (input?.Source is not ("startup" or "resume") || string.IsNullOrEmpty(input.SessionId))
                return 0;

            var sid = ChannelStore.Validate("session id", input.SessionId);
            var store = Cli.Services.GetRequiredService<ChannelStore>();
            var codex = Cli.Services.GetRequiredService<CodexWakeClient>();
            var delivery = Cli.Services.GetRequiredService<AutomaticDelivery>();
            foreach (var membership in store.ActiveMembershipsOf(sid).Where(member => member.Wake == "codex"))
                await codex.DeliverPendingAsync(delivery, membership.Channel, membership.Role, sid, ct);
            return 0;
        }));
        return command;
    }
}

internal sealed record CodexSessionStart([property: JsonPropertyName("session_id")] string? SessionId, string? Source);
