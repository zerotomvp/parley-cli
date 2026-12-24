using System.Text.Json;
using System.Text.RegularExpressions;

namespace ParleyCli.IntegrationTests;

public sealed class CodexAutomaticDeliveryTests
{
    [Fact]
    public async Task Later_confirmed_delivery_does_not_hide_an_earlier_pending_gap()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliSandbox();
        await JoinAsync(cli);
        await using var server = new FakeCodexServer(["recipient-sid"], holdAndRejectBody: "earlier pending body");
        cli.ConfigureRunningCodex(server.SocketPath);
        var earlier = cli.Start("send", "codex-delivery", "--as", "author", "--sid", "sender-sid",
            "--to", "reviewer", "--json", "-m", "earlier pending body");
        try
        {
            await server.WaitForHeldSubmissionAsync();
            var later = await cli.RunAsync("send", "codex-delivery", "--as", "author", "--sid", "sender-sid",
                "--to", "reviewer", "--json", "-m", "later confirmed body");
            later.ShouldSucceed();
            Assert.Equal(2, JsonDocument.Parse(later.Stdout).RootElement.GetProperty("seq").GetInt32());
            await server.WaitForSubmissionsAsync(2);
            Assert.Contains(server.SubmittedPayloads, payload => Text(payload).Contains("later confirmed body"));
        }
        finally { server.ReleaseHeldSubmission(); }

        var earlierResult = await earlier.Completion;
        earlierResult.ShouldSucceed();
        Assert.Equal(1, JsonDocument.Parse(earlierResult.Stdout).RootElement.GetProperty("seq").GetInt32());
        var received = await ReceiveAsync(cli, "2");
        received.ShouldSucceed();
        Assert.Single(Regex.Matches(received.Stdout, "earlier pending body"));
        Assert.DoesNotContain("later confirmed body", received.Stdout);
        Assert.Matches(@"(?i)checkpoint\D+2\b", received.Stderr);
        var next = await ReceiveAsync(cli, "2");
        next.ShouldSucceed();
        Assert.DoesNotContain("earlier pending body", next.Stdout);
        Assert.DoesNotContain("later confirmed body", next.Stdout);
    }

    [Theory]
    [InlineData("startup")]
    [InlineData("resume")]
    public async Task Lifecycle_hook_submits_pending_messages_for_the_same_loaded_session_in_order(string source)
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliSandbox();
        await JoinAsync(cli);
        (await SendAsync(cli, "first pending")).ShouldSucceed();
        (await SendAsync(cli, "second pending")).ShouldSucceed();
        await using var server = new FakeCodexServer(["recipient-sid"]);
        cli.ConfigureRunningCodex(server.SocketPath);

        var hook = cli.StartInteractive("integrations", "codex");
        await hook.Process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(new { session_id = "recipient-sid", source }));
        hook.Process.StandardInput.Close();
        (await hook.Completion).ShouldSucceed();
        await server.WaitForSubmissionsAsync(2);
        Assert.Contains("first pending", Text(server.SubmittedPayloads[0]));
        Assert.Contains("second pending", Text(server.SubmittedPayloads[1]));
        Assert.Contains("[Parley #1 · codex-delivery · from author]", Text(server.SubmittedPayloads[0]));
        Assert.Contains("[Parley #2 · codex-delivery · from author · previous #1]", Text(server.SubmittedPayloads[1]));
    }

    [Fact]
    public async Task Accurate_checkpoint_suppresses_previously_submitted_message_and_stale_checkpoint_replays_it()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliSandbox();
        await JoinAsync(cli);
        await using var server = new FakeCodexServer(["recipient-sid"]);
        cli.ConfigureRunningCodex(server.SocketPath);
        (await SendAsync(cli, "checkpoint body")).ShouldSucceed();
        await server.WaitForSubmissionsAsync(1);
        Assert.Contains("checkpoint body", Text(server.SubmittedPayloads.Single()));

        // The accurate checkpoint represents what the model saw, not a transport acknowledgement.
        var current = await ReceiveAsync(cli, "1");
        current.ShouldSucceed();
        Assert.DoesNotContain("checkpoint body", current.Stdout);
        var stale = await ReceiveAsync(cli, "0");
        stale.ShouldSucceed();
        Assert.Contains("checkpoint body", stale.Stdout);
    }

    [Fact]
    public async Task Concurrent_sends_submit_each_body_with_its_authoritative_sequence()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliSandbox();
        await JoinAsync(cli);
        (await cli.RunAsync("join", "codex-delivery", "--as", "other", "--sid", "other-sid", "--wake", "never")).ShouldSucceed();
        await using var server = new FakeCodexServer(["recipient-sid"]);
        cli.ConfigureRunningCodex(server.SocketPath);
        var sends = await Task.WhenAll(
            cli.RunAsync("send", "codex-delivery", "--as", "author", "--sid", "sender-sid", "--to", "reviewer", "--json", "-m", "alpha body"),
            cli.RunAsync("send", "codex-delivery", "--as", "other", "--sid", "other-sid", "--to", "reviewer", "--json", "-m", "beta body"));
        foreach (var send in sends) send.ShouldSucceed();
        var sequences = sends.Select(send => JsonDocument.Parse(send.Stdout).RootElement.GetProperty("seq").GetInt32()).ToArray();
        Assert.Equal(2, sequences.Distinct().Count());
        await server.WaitForSubmissionsAsync(2);
        var payloads = server.SubmittedPayloads.Select(Text).ToArray();
        foreach (var (body, sender, seq) in new[] { ("alpha body", "author", sequences[0]), ("beta body", "other", sequences[1]) })
        {
            var payload = Assert.Single(payloads, p => p.Contains(body));
            Assert.Contains(sender, payload);
            Assert.Contains("codex-delivery", payload);
            Assert.Matches(new Regex($@"(?i)(#{seq}\b|\bseq(?:uence)?\D+{seq}\b)"), payload);
        }
    }

    [Fact]
    public async Task Waiting_receive_ends_with_a_message_whose_submission_was_not_confirmed()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliSandbox();
        await JoinAsync(cli);
        await using var server = new FakeCodexServer(["recipient-sid"], timeoutSubmissions: 1);
        cli.ConfigureRunningCodex(server.SocketPath);
        var receiver = cli.Start("recv", "codex-delivery", "--as", "reviewer", "--sid", "recipient-sid",
            "--last-seen", "0", "--wait", "--timeout", "12");
        await Task.Delay(1000);
        (await SendAsync(cli, "unconfirmed body")).ShouldSucceed();
        var received = await receiver.Completion;
        received.ShouldSucceed();
        Assert.Contains("unconfirmed body", received.Stdout);
    }

    private static async Task JoinAsync(CliSandbox cli)
    {
        (await cli.RunAsync("join", "codex-delivery", "--as", "author", "--sid", "sender-sid", "--wake", "never")).ShouldSucceed();
        (await cli.RunAsync("join", "codex-delivery", "--as", "reviewer", "--sid", "recipient-sid", "--wake", "codex")).ShouldSucceed();
    }

    private static Task<CliResult> SendAsync(CliSandbox cli, string body) =>
        cli.RunAsync("send", "codex-delivery", "--as", "author", "--sid", "sender-sid", "--to", "reviewer", "-m", body);

    private static Task<CliResult> ReceiveAsync(CliSandbox cli, string checkpoint) =>
        cli.RunAsync("recv", "codex-delivery", "--as", "reviewer", "--sid", "recipient-sid", "--last-seen", checkpoint);

    private static string Text(string payload)
    {
        using var json = JsonDocument.Parse(payload);
        return string.Join("\n", Strings(json.RootElement));
    }

    private static IEnumerable<string> Strings(JsonElement element)
    {
        if (element.ValueKind == JsonValueKind.String) yield return element.GetString()!;
        if (element.ValueKind == JsonValueKind.Array)
            foreach (var child in element.EnumerateArray())
                foreach (var value in Strings(child)) yield return value;
        if (element.ValueKind == JsonValueKind.Object)
            foreach (var property in element.EnumerateObject())
                foreach (var value in Strings(property.Value)) yield return value;
    }
}
