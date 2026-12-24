using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ParleyCli.IntegrationTests;

public sealed class EarlierMessagesTests
{
    private const string Channel = "earlier";

    [Theory]
    [InlineData("claude")]
    [InlineData("codex")]
    [InlineData("pi")]
    [InlineData("never")]
    public async Task Fresh_join_lists_what_was_sent_to_the_role_before_it(string wake)
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli, "sender", "sender-sid", "never");
        await SendAsync(cli, "sender", "--to", "reviewer");
        await SendAsync(cli, "sender", "--to", "another-role");
        await SendAsync(cli, "sender", "--broadcast");
        // The joining session's own broadcast under another role is not a message for it.
        await JoinAsync(cli, "scout", "reviewer-sid", "never");
        await SendAsync(cli, "scout", "--broadcast", sid: "reviewer-sid");

        AssertNotice(await JoinAsync(cli, "reviewer", "reviewer-sid", wake), 1, 3);
        // Nothing has been received yet, so joining again still says so.
        var again = await JoinAsync(cli, "reviewer", "reviewer-sid", wake);
        AssertNotice(again, 1, 3);
        await AssertCommandPrintsAsync(cli, again, "reviewer-sid", 1, 3);
        AssertNoNotice(await JoinAsync(cli, "reviewer", "reviewer-sid", wake));
    }

    [Fact]
    public async Task Join_without_earlier_messages_prints_no_notice()
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli, "sender", "sender-sid", "never");
        await SendAsync(cli, "sender", "--to", "another-role");
        AssertNoNotice(await JoinAsync(cli, "reviewer", "reviewer-sid", "claude"));
        // Pending for this claim: automatic delivery still owns it.
        await SendAsync(cli, "sender", "--to", "reviewer");
        AssertNoNotice(await JoinAsync(cli, "reviewer", "reviewer-sid", "claude"));
    }

    [Fact]
    public async Task Notice_leaves_out_messages_that_automatic_delivery_submitted()
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli, "sender", "sender-sid", "never");
        await SendAsync(cli, "sender", "--to", "reviewer");
        await JoinAsync(cli, "reviewer", "reviewer-sid", "claude");
        await SendAsync(cli, "sender", "--to", "reviewer");
        await SubmitPendingAsync(cli, "reviewer-sid", 1);

        var again = await JoinAsync(cli, "reviewer", "reviewer-sid", "claude");
        AssertNotice(again, 1);
        await AssertCommandPrintsAsync(cli, again, "reviewer-sid", 1);
        AssertNoNotice(await JoinAsync(cli, "reviewer", "reviewer-sid", "claude"));
    }

    [Fact]
    public async Task Notice_includes_an_unconfirmed_submission()
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli, "sender", "sender-sid", "never");
        await JoinAsync(cli, "reviewer", "reviewer-sid", "claude");
        await SendAsync(cli, "sender", "--to", "reviewer");
        using var record = JsonDocument.Parse(await File.ReadAllTextAsync(cli.Transcript(Channel)));
        var deliveries = Directory.CreateDirectory(Path.Combine(cli.Store, "channels", $"{Channel}.deliveries"));
        await File.WriteAllTextAsync(Path.Combine(deliveries.FullName,
            $"{record.RootElement.GetProperty("id").GetString()}.reviewer"), "Uncertain");

        var again = await JoinAsync(cli, "reviewer", "reviewer-sid", "claude");
        AssertNotice(again, 1);
        await AssertCommandPrintsAsync(cli, again, "reviewer-sid", 1);
        AssertNoNotice(await JoinAsync(cli, "reviewer", "reviewer-sid", "claude"));
    }

    [Theory]
    [InlineData("claude")]
    [InlineData("never")]
    public async Task Forced_reclaim_lists_what_the_previous_session_never_received(string wake)
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli, "sender", "sender-sid", "never");
        await JoinAsync(cli, "reviewer", "old-sid", wake);
        await SendAsync(cli, "sender", "--to", "reviewer");
        if (wake == "claude") await SubmitPendingAsync(cli, "old-sid", 1);
        else (await cli.RunAsync("recv", Channel, "--as", "reviewer", "--sid", "old-sid", "--last-seen", "0")).ShouldSucceed();
        await SendAsync(cli, "reviewer", "--broadcast", sid: "old-sid");
        AssertNoNotice(await JoinAsync(cli, "reviewer", "second-sid", wake, "--force"));

        await SendAsync(cli, "sender", "--to", "reviewer");
        await SendAsync(cli, "sender", "--broadcast");
        AssertNotice(await JoinAsync(cli, "reviewer", "third-sid", wake, "--force"), 3, 4);
        // The third session never read them, so its successor must hear of them too.
        var reclaimed = await JoinAsync(cli, "reviewer", "fourth-sid", wake, "--force");
        AssertNotice(reclaimed, 3, 4);
        await AssertCommandPrintsAsync(cli, reclaimed, "fourth-sid", 3, 4);
        AssertNoNotice(await JoinAsync(cli, "reviewer", "fourth-sid", wake));
    }

    [Fact]
    public async Task Notice_bounds_the_listed_sequences()
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli, "sender", "sender-sid", "never");
        for (var i = 0; i < 12; i++) await SendAsync(cli, "sender", "--to", "reviewer");
        var join = await JoinAsync(cli, "reviewer", "reviewer-sid", "claude");
        var notice = Regex.Replace(join.Stderr, @"\s+", " ");
        Assert.Contains("12 earlier messages for reviewer", notice);
        Assert.Contains("#9, #10 and 2 more. To read", notice);
        await AssertCommandPrintsAsync(cli, join, "reviewer-sid", Enumerable.Range(1, 12).ToArray());
    }

    private static void AssertNotice(CliResult join, params int[] sequences)
    {
        var count = sequences.Length == 1 ? "1 earlier message" : $"{sequences.Length} earlier messages";
        Assert.Contains($"{count} for reviewer {(sequences.Length == 1 ? "is" : "are")} unread and will not be delivered "
            + $"automatically: {string.Join(", ", sequences.Select(seq => $"#{seq}"))}. To read",
            Regex.Replace(join.Stderr, @"\s+", " "));
        Assert.DoesNotContain("body", join.Stderr);
    }

    private static void AssertNoNotice(CliResult join) => Assert.DoesNotContain("earlier message", join.Stderr);

    /// <summary>Runs the command exactly as the notice printed it.</summary>
    private static async Task AssertCommandPrintsAsync(CliSandbox cli, CliResult join, string sid, params int[] sequences)
    {
        var command = join.Stderr.Split('\n', StringSplitOptions.RemoveEmptyEntries)[^1].Trim();
        Assert.StartsWith($"parley recv {Channel} --as reviewer --last-seen ", command);
        Assert.DoesNotContain("--wait", command);
        var received = await cli.RunAsync([.. command.Split(' ')[1..], "--sid", sid, "--json"]);
        received.ShouldSucceed();
        Assert.Equal(sequences, received.Stdout.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(line => JsonDocument.Parse(line).RootElement.GetProperty("seq").GetInt32()));
    }

    private static async Task<CliResult> JoinAsync(CliSandbox cli, string role, string sid, string wake, params string[] more)
    {
        var join = await cli.RunAsync(["join", Channel, "--as", role, "--sid", sid, "--wake", wake, .. more]);
        join.ShouldSucceed();
        return join;
    }

    private static async Task SendAsync(CliSandbox cli, string role, string mode, string? to = null, string? sid = null)
    {
        string[] delivery = to is null ? [mode] : [mode, to];
        (await cli.RunAsync(["send", Channel, "--as", role, "--sid", sid ?? $"{role}-sid", .. delivery, "-m", "body"]))
            .ShouldSucceed();
    }

    /// <summary>Runs a Claude channel for <paramref name="sid"/> until it has submitted its pending messages.</summary>
    private static async Task SubmitPendingAsync(CliSandbox cli, string sid, int count)
    {
        var channel = cli.StartInteractive("integrations", "claude", "--sid", sid);
        try
        {
            await WriteAsync(channel.Process, """{"jsonrpc":"2.0","method":"initialize","id":1,"params":{"protocolVersion":"2025-06-18"}}""");
            await WriteAsync(channel.Process, """{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}""");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            for (var line = 0; line < count + 1; line++)
                Assert.NotNull(await channel.Process.StandardOutput.ReadLineAsync(timeout.Token));
        }
        finally
        {
            channel.Process.StandardInput.Close();
            await channel.Completion;
        }
    }

    private static async Task WriteAsync(Process process, string frame)
    {
        await process.StandardInput.WriteLineAsync(frame);
        await process.StandardInput.FlushAsync();
    }
}
