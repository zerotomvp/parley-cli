using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ParleyCli.IntegrationTests;

public sealed class ClaudeAutomaticDeliveryTests
{
    [Fact]
    public async Task Newer_mcp_client_negotiates_supported_legacy_revision_and_receives_pending_message()
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli);
        (await SendAsync(cli, "pending after negotiation\nsecond line")).ShouldSucceed();
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await channel.Process.StandardInput.WriteLineAsync(
                """{"jsonrpc":"2.0","method":"initialize","id":1,"params":{"protocolVersion":"2026-07-28"}}""");
            await channel.Process.StandardInput.FlushAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var line = await channel.Process.StandardOutput.ReadLineAsync(timeout.Token);
            Assert.NotNull(line);
            using var response = JsonDocument.Parse(line);
            var result = response.RootElement.GetProperty("result");
            Assert.Equal("2025-11-25", result.GetProperty("protocolVersion").GetString());
            Assert.True(result.GetProperty("capabilities").GetProperty("experimental")
                .TryGetProperty("claude/channel", out _));
            await channel.Process.StandardInput.WriteLineAsync(
                """{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}""");
            await channel.Process.StandardInput.FlushAsync();
            Assert.Contains("pending after negotiation\nsecond line", await ReadNotificationAsync(channel.Process));
        }
        finally { await StopAsync(channel); }
    }

    [Fact]
    public async Task Delivery_connects_when_sender_and_helper_use_different_temp_directories()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliSandbox(shortStore: true);
        var helperTemp = Path.Combine(cli.Store, "helper-temp");
        var senderTemp = Path.Combine(cli.Store, "sender-temp");
        Directory.CreateDirectory(helperTemp);
        Directory.CreateDirectory(senderTemp);
        var channel = cli.StartInteractiveWithEnvironment(new Dictionary<string, string> { ["TMPDIR"] = helperTemp },
            "integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await JoinAsync(cli);
            await InitializeAsync(channel.Process);
            var sent = await cli.RunWithEnvironmentAsync(new Dictionary<string, string> { ["TMPDIR"] = senderTemp },
                "send", "delivery", "--as", "sender", "--sid", "sender-sid", "--to", "recipient", "-m", "different temp directories");
            sent.ShouldSucceed();
            Assert.Contains("different temp directories", await ReadNotificationAsync(channel.Process));
        }
        finally { await StopAsync(channel); }
    }

    [Fact]
    public async Task Delivery_works_from_the_temporary_directory_when_the_store_path_is_too_long()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliSandbox();
        var store = Path.Combine(cli.Store, new string('s', 100));
        // As long as macOS's per-user temporary directory, with Linux's four extra characters.
        var length = OperatingSystem.IsMacOS() ? 48 : 52;
        var temp = Path.TrimEndingDirectorySeparator(Path.GetTempPath());
        var padding = length - temp.Length - 1;
        if (padding > 0) temp = Path.Combine(temp, Guid.NewGuid().ToString("N").PadRight(padding, 't')[..padding]);
        Directory.CreateDirectory(temp);
        var environment = new Dictionary<string, string> { ["PARLEY_HOME"] = store, ["TMPDIR"] = temp };
        var channel = cli.StartInteractiveWithEnvironment(environment, "integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await JoinAsync(cli, environment);
            await InitializeAsync(channel.Process);
            var sent = await SendAsync(cli, "through the temporary directory", environment);
            sent.ShouldSucceed();
            Assert.Contains("submitted to recipient through Claude Code channel", sent.Stderr.ReplaceLineEndings(" "));
            Assert.Contains("through the temporary directory", await ReadNotificationAsync(channel.Process));
        }
        finally
        {
            await StopAsync(channel);
            if (padding > 0) Directory.Delete(temp, recursive: true);
        }
    }

    [Fact]
    public async Task Join_and_send_work_when_no_socket_path_fits()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliSandbox();
        var temp = Path.Combine(cli.Store, new string('t', 100));
        Directory.CreateDirectory(temp);
        var environment = new Dictionary<string, string>
            { ["PARLEY_HOME"] = Path.Combine(cli.Store, new string('s', 100)), ["TMPDIR"] = temp };

        await JoinAsync(cli, environment);
        var sent = await SendAsync(cli, "kept in the transcript", environment);

        sent.ShouldSucceed();
        Assert.Contains("automatic delivery to recipient is pending", sent.Stderr.ReplaceLineEndings(" "));
    }

    [Fact]
    public async Task Waiting_receive_and_automatic_delivery_do_not_both_emit_the_same_message()
    {
        using var cli = new CliSandbox();
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await JoinAsync(cli);
            await InitializeAsync(channel.Process);
            var receiver = cli.Start("recv", "delivery", "--as", "recipient", "--sid", "recipient-sid",
                "--last-seen", "0", "--wait", "--timeout", "3");
            await Task.Delay(300);
            Assert.False(receiver.Process.HasExited, "The foreground receive must be waiting before the send.");
            (await SendAsync(cli, "race message")).ShouldSucceed();
            var received = await receiver.Completion;
            Assert.True(received.ExitCode is 0 or 2, $"Unexpected receive result: {received.ExitCode}; {received.Stderr}");
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            string? line = null;
            try { line = await channel.Process.StandardOutput.ReadLineAsync(timeout.Token); }
            catch (OperationCanceledException) { }
            var cliReceived = received.Stdout.Contains("race message");
            var mcpReceived = line is not null && line.Contains("race message");
            Assert.True(cliReceived ^ mcpReceived,
                $"Expected exactly one delivery path. recv stdout: {received.Stdout}; MCP frame: {line}");
        }
        finally { await StopAsync(channel); }
    }

    [Fact]
    public async Task Live_submission_contains_the_durable_complete_message_and_metadata()
    {
        using var cli = new CliSandbox();
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await JoinAsync(cli);
            await InitializeAsync(channel.Process);
            const string body = "first line\nsecond line";
            var sent = await cli.RunAsync("send", "delivery", "--as", "sender", "--sid", "sender-sid",
                "--to", "recipient", "--close", "--json", "-m", body);
            sent.ShouldSucceed();
            Assert.Equal(1, JsonDocument.Parse(sent.Stdout).RootElement.GetProperty("seq").GetInt32());
            Assert.Contains("submitted to recipient through Claude Code channel", sent.Stderr);
            Assert.Contains(body.Replace("\n", "\\n"), await File.ReadAllTextAsync(cli.Transcript("delivery")));

            var content = await ReadNotificationAsync(channel.Process);
            Assert.Contains(body, content);
            Assert.Contains("sender", content);
            Assert.Contains("delivery", content);
            Assert.Matches(@"(?i)(#1|\bseq(?:uence)?\D+1\b)", content);
            Assert.Contains("closed", content, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("parley recv", content, StringComparison.OrdinalIgnoreCase);
        }
        finally { await StopAsync(channel); }
    }

    [Fact]
    public async Task Pending_messages_are_submitted_in_order_when_same_session_initializes()
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli);
        foreach (var body in new[] { "pending one", "pending two" })
        {
            var sent = await SendAsync(cli, body);
            sent.ShouldSucceed();
            Assert.Contains("automatic delivery to recipient is pending", sent.Stderr.ReplaceLineEndings(" "));
        }
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await InitializeAsync(channel.Process);
            var first = await ReadNotificationAsync(channel.Process);
            var second = await ReadNotificationAsync(channel.Process);
            Assert.Contains("pending one", first);
            Assert.Contains("pending two", second);
        }
        finally { await StopAsync(channel); }
    }

    [Fact]
    public async Task Manual_receive_before_resume_prevents_automatic_resubmission()
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli);
        (await SendAsync(cli, "read manually")).ShouldSucceed();
        var received = await cli.RunAsync("recv", "delivery", "--as", "recipient", "--sid", "recipient-sid", "--last-seen", "0");
        received.ShouldSucceed();
        Assert.Contains("read manually", received.Stdout);
        (await SendAsync(cli, "still pending")).ShouldSucceed();
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await InitializeAsync(channel.Process);
            var content = await ReadNotificationAsync(channel.Process);
            Assert.Contains("still pending", content);
            Assert.DoesNotContain("read manually", content);
        }
        finally { await StopAsync(channel); }
    }

    [Fact]
    public async Task Accurate_checkpoint_suppresses_automatic_delivery_but_stale_checkpoint_replays_it()
    {
        using var cli = new CliSandbox();
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await JoinAsync(cli);
            await InitializeAsync(channel.Process);
            (await SendAsync(cli, "checkpoint body")).ShouldSucceed();
            var content = await ReadNotificationAsync(channel.Process);
            Assert.Contains("checkpoint body", content);

            // The caller supplies 1 only after the recipient has actually seen message 1.
            var current = await cli.RunAsync("recv", "delivery", "--as", "recipient", "--sid", "recipient-sid", "--last-seen", "1");
            current.ShouldSucceed();
            Assert.DoesNotContain("checkpoint body", current.Stdout);
            var stale = await cli.RunAsync("recv", "delivery", "--as", "recipient", "--sid", "recipient-sid", "--last-seen", "0");
            stale.ShouldSucceed();
            Assert.Contains("checkpoint body", stale.Stdout);
        }
        finally { await StopAsync(channel); }
    }

    [Fact]
    public async Task Dropped_pending_message_is_not_submitted_on_resume()
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli);
        (await SendAsync(cli, "retracted message")).ShouldSucceed();
        (await cli.RunAsync("drop", "delivery", "--as", "sender", "--sid", "sender-sid", "--yes")).ShouldSucceed();
        (await SendAsync(cli, "eligible message")).ShouldSucceed();
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await InitializeAsync(channel.Process);
            var content = await ReadNotificationAsync(channel.Process);
            Assert.Contains("eligible message", content);
            Assert.DoesNotContain("retracted message", content);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await channel.Process.StandardOutput.ReadLineAsync(timeout.Token));
        }
        finally { await StopAsync(channel); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Former_owner_does_not_receive_pending_messages(bool forceReplacement)
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli);
        (await SendAsync(cli, "old owner pending")).ShouldSucceed();
        if (forceReplacement)
            (await cli.RunAsync("join", "delivery", "--as", "recipient", "--sid", "replacement-sid", "--wake", "claude", "--force")).ShouldSucceed();
        else
            (await cli.RunAsync("leave", "delivery", "--as", "recipient", "--sid", "recipient-sid")).ShouldSucceed();

        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await InitializeAsync(channel.Process);
            (await cli.RunAsync("join", "control", "--as", "sender", "--sid", "sender-sid", "--wake", "never")).ShouldSucceed();
            (await cli.RunAsync("join", "control", "--as", "recipient", "--sid", "recipient-sid", "--wake", "claude")).ShouldSucceed();
            (await cli.RunAsync("send", "control", "--as", "sender", "--sid", "sender-sid", "--to", "recipient", "-m", "control message")).ShouldSucceed();
            var content = await ReadNotificationAsync(channel.Process);
            Assert.Contains("control message", content);
            Assert.DoesNotContain("old owner pending", content);
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            await Assert.ThrowsAnyAsync<OperationCanceledException>(async () =>
                await channel.Process.StandardOutput.ReadLineAsync(timeout.Token));
        }
        finally { await StopAsync(channel); }
    }

    [Fact]
    public async Task Concurrent_sends_to_a_live_session_all_arrive_with_their_own_sequence()
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli);
        (await cli.RunAsync("join", "delivery", "--as", "other", "--sid", "other-sid", "--wake", "never")).ShouldSucceed();
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await InitializeAsync(channel.Process);
            const int count = 8;
            var sends = await Task.WhenAll(Enumerable.Range(0, count).Select(i =>
            {
                var role = i % 2 == 0 ? "sender" : "other";
                return cli.RunAsync("send", "delivery", "--as", role, "--sid", $"{role}-sid",
                    "--to", "recipient", "--json", "-m", $"body-{i}\nsecond line {i}");
            }));
            foreach (var send in sends) send.ShouldSucceed();
            var received = new List<string>();
            while (received.Count < count) received.Add(await ReadNotificationAsync(channel.Process));
            for (var i = 0; i < count; i++)
            {
                var seq = JsonDocument.Parse(sends[i].Stdout).RootElement.GetProperty("seq").GetInt32();
                var role = i % 2 == 0 ? "sender" : "other";
                var previous = seq == 1 ? "" : $" · previous #{seq - 1}";
                Assert.Contains($"[Parley #{seq} · delivery · from {role}{previous}]\nbody-{i}\nsecond line {i}", received);
            }
        }
        finally { await StopAsync(channel); }
    }

    [Fact]
    public async Task Header_names_the_previous_message_for_the_same_claim_only()
    {
        using var cli = new CliSandbox();
        (await cli.RunAsync("join", "delivery", "--as", "sender", "--sid", "sender-sid", "--wake", "never")).ShouldSucceed();
        (await SendAsync(cli, "sent before the claim")).ShouldSucceed();
        (await cli.RunAsync("join", "delivery", "--as", "recipient", "--sid", "recipient-sid", "--wake", "claude")).ShouldSucceed();
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await InitializeAsync(channel.Process);
            (await SendAsync(cli, "first")).ShouldSucceed();
            Assert.Equal("[Parley #2 · delivery · from sender]\nfirst", await ReadNotificationAsync(channel.Process));
            (await cli.RunAsync("send", "delivery", "--as", "sender", "--sid", "sender-sid",
                "--to", "another-role", "-m", "not for the recipient")).ShouldSucceed();
            (await SendAsync(cli, "retracted")).ShouldSucceed();
            Assert.Equal("[Parley #4 · delivery · from sender · previous #2]\nretracted",
                await ReadNotificationAsync(channel.Process));
            // The next message reuses the retracted sequence and must not name the retracted message.
            (await cli.RunAsync("drop", "delivery", "--as", "sender", "--sid", "sender-sid", "--yes")).ShouldSucceed();
            (await SendAsync(cli, "replacement")).ShouldSucceed();
            Assert.Equal("[Parley #4 · delivery · from sender · previous #2]\nreplacement",
                await ReadNotificationAsync(channel.Process));
        }
        finally { await StopAsync(channel); }
    }

    [Fact]
    public async Task Receive_from_before_a_gap_replays_the_submitted_messages_after_it()
    {
        using var cli = new CliSandbox();
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await JoinAsync(cli);
            await InitializeAsync(channel.Process);
            foreach (var body in new[] { "seen body", "lost body", "body after the gap" })
            {
                (await SendAsync(cli, body)).ShouldSucceed();
                Assert.Contains(body, await ReadNotificationAsync(channel.Process));
            }
            var states = Directory.GetFiles(Path.Combine(cli.Store, "channels", "delivery.deliveries"));
            Assert.Equal(["Submitted", "Submitted", "Submitted"], states.Select(File.ReadAllText));

            var recovered = await cli.RunAsync("recv", "delivery", "--as", "recipient", "--sid", "recipient-sid", "--last-seen", "1");
            recovered.ShouldSucceed();
            Assert.DoesNotContain("seen body", recovered.Stdout);
            Assert.Contains("lost body", recovered.Stdout);
            Assert.Contains("body after the gap", recovered.Stdout);
        }
        finally { await StopAsync(channel); }
    }

    [Fact]
    public async Task Channel_instructions_and_join_say_how_to_recover_a_gap()
    {
        using var cli = new CliSandbox();
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await channel.Process.StandardInput.WriteLineAsync(
                """{"jsonrpc":"2.0","method":"initialize","id":1,"params":{"protocolVersion":"2025-06-18"}}""");
            await channel.Process.StandardInput.FlushAsync();
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            using var response = JsonDocument.Parse((await channel.Process.StandardOutput.ReadLineAsync(timeout.Token))!);
            var instructions = response.RootElement.GetProperty("result").GetProperty("instructions").GetString();
            Assert.Contains("previous #N", instructions);
            Assert.Contains("parley recv <channel> --as <role> --last-seen <seq> once, in the foreground", instructions);
        }
        finally { await StopAsync(channel); }

        foreach (var wake in new[] { "claude", "codex", "pi", "never" })
        {
            var join = await cli.RunAsync("join", "guidance", "--as", wake, "--sid", $"{wake}-sid", "--wake", wake);
            join.ShouldSucceed();
            var guidance = Regex.Replace(join.Stderr, @"\s+", " ");
            if (wake is "claude" or "codex")
            {
                Assert.Contains("previous #N", guidance);
                Assert.Contains($"parley recv guidance --as {wake} --last-seen <seq> once, in the foreground", guidance);
            }
            else Assert.DoesNotContain("previous #N", guidance);
        }
    }

    [Fact]
    public async Task One_channel_with_unusable_delivery_state_does_not_stop_the_helper()
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli);
        (await SendAsync(cli, "cannot be recorded")).ShouldSucceed();
        // A file where the delivery directory belongs fails every claim on this channel.
        await File.WriteAllTextAsync(Path.Combine(cli.Store, "channels", "delivery.deliveries"), "");
        (await cli.RunAsync("join", "healthy", "--as", "sender", "--sid", "sender-sid", "--wake", "never")).ShouldSucceed();
        (await cli.RunAsync("join", "healthy", "--as", "recipient", "--sid", "recipient-sid", "--wake", "claude")).ShouldSucceed();
        (await cli.RunAsync("send", "healthy", "--as", "sender", "--sid", "sender-sid", "--to", "recipient", "-m", "healthy body")).ShouldSucceed();
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await InitializeAsync(channel.Process);
            Assert.Contains("healthy body", await ReadNotificationAsync(channel.Process));
            Assert.False(channel.Process.HasExited);
        }
        finally { await StopAsync(channel); }
    }

    [Fact]
    public async Task A_restarted_helper_stays_reachable_after_its_predecessor_exits()
    {
        // Windows pipes are not files, so an exiting helper cannot remove another one's path.
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliSandbox(shortStore: true);
        await JoinAsync(cli);
        var old = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        await InitializeAsync(old.Process);
        await WaitForEndpointAsync(cli);
        var current = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await InitializeAsync(current.Process);
            await Task.Delay(1000);
            await StopAsync(old);
            await Task.Delay(1500);
            (await SendAsync(cli, "after the restart")).ShouldSucceed();
            Assert.Contains("after the restart", await ReadNotificationAsync(current.Process));
        }
        finally { await StopAsync(current); }
    }

    [Fact]
    public async Task Verified_session_rotation_keeps_pending_delivery()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliSandbox(shortStore: true);
        const string agents = """[{"pid":4242,"sessionId":"SID","startedAt":123456}]""";
        cli.ConfigureClaudeAgents(agents.Replace("SID", "recipient-sid"));
        await JoinAsync(cli);
        (await SendAsync(cli, "pending across rotation")).ShouldSucceed();
        // The endpoint exists but Claude has not finished initializing, so the message stays pending.
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await WaitForEndpointAsync(cli);
            cli.UpdateClaudeAgents(agents.Replace("SID", "rotated-sid"));
            var whoami = await cli.RunWithEnvironmentAsync(new Dictionary<string, string>
                { ["CLAUDE_CODE_SESSION_ID"] = "rotated-sid" }, "whoami");
            whoami.ShouldSucceed();
            Assert.Contains("rotated-sid", await File.ReadAllTextAsync(cli.Roster("delivery")));
            await InitializeAsync(channel.Process);
            Assert.Contains("pending across rotation", await ReadNotificationAsync(channel.Process));
        }
        finally { await StopAsync(channel); }
    }

    [Fact]
    public async Task Messages_stored_by_an_earlier_release_stay_readable_once_and_are_not_submitted()
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli);
        await File.WriteAllTextAsync(cli.Transcript("delivery"),
            """{"ts":"2026-08-01T00:00:00.0000000+00:00","from":"sender","sid":"sender-sid","text":"stored earlier","to":["recipient"]}""" + "\n");
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await InitializeAsync(channel.Process);
            (await SendAsync(cli, "sent now")).ShouldSucceed();
            var content = await ReadNotificationAsync(channel.Process);
            Assert.Contains("[Parley #2", content);
            Assert.DoesNotContain("stored earlier", content);
            // The model holds #2 only; the stored message must not hide behind that checkpoint.
            var first = await cli.RunAsync("recv", "delivery", "--as", "recipient", "--sid", "recipient-sid", "--last-seen", "2");
            first.ShouldSucceed();
            Assert.Contains("stored earlier", first.Stdout);
            Assert.DoesNotContain("sent now", first.Stdout);
            var second = await cli.RunAsync("recv", "delivery", "--as", "recipient", "--sid", "recipient-sid", "--last-seen", "2");
            second.ShouldSucceed();
            Assert.DoesNotContain("stored earlier", second.Stdout);
        }
        finally { await StopAsync(channel); }
    }

    [Fact]
    public async Task Recovery_works_again_after_a_receive_that_died_while_recovering()
    {
        using var cli = new CliSandbox();
        await JoinAsync(cli);
        (await SendAsync(cli, "recoverable body")).ShouldSucceed();
        using var record = JsonDocument.Parse((await File.ReadAllTextAsync(cli.Transcript("delivery"))).Trim());
        var deliveries = Directory.CreateDirectory(Path.Combine(cli.Store, "channels", "delivery.deliveries")).FullName;
        var state = Path.Combine(deliveries, $"{record.RootElement.GetProperty("id").GetString()}.recipient");
        await File.WriteAllTextAsync(state, "Uncertain");
        await File.WriteAllTextAsync(state + ".recovery", "");
        File.SetLastWriteTimeUtc(state + ".recovery", DateTime.UtcNow.AddMinutes(-1));
        var received = await cli.RunAsync("recv", "delivery", "--as", "recipient", "--sid", "recipient-sid", "--last-seen", "0");
        received.ShouldSucceed();
        Assert.Contains("recoverable body", received.Stdout);
    }

    [Fact]
    public async Task A_wait_that_ends_by_automatic_delivery_says_where_the_message_went()
    {
        using var cli = new CliSandbox();
        var channel = cli.StartInteractive("integrations", "claude", "--sid", "recipient-sid");
        try
        {
            await JoinAsync(cli);
            await InitializeAsync(channel.Process);
            var receiver = cli.Start("recv", "delivery", "--as", "recipient", "--sid", "recipient-sid",
                "--last-seen", "0", "--wait", "--timeout", "10");
            await Task.Delay(1000);
            (await SendAsync(cli, "taken by one path")).ShouldSucceed();
            var received = await receiver.Completion;
            received.ShouldSucceed();
            // Either path may win; the receiver must account for the message in both cases.
            if (!received.Stdout.Contains("taken by one path"))
            {
                Assert.Contains("#1 is delivered to this session by its live integration", received.Stderr.ReplaceLineEndings(" "));
                Assert.DoesNotContain("No new messages", received.Stderr);
            }
        }
        finally { await StopAsync(channel); }
    }

    private static async Task WaitForEndpointAsync(CliSandbox cli)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            if (Directory.EnumerateFiles(cli.Store, ".claude-*").Any()) return;
            await Task.Delay(100);
        }
        throw new Xunit.Sdk.XunitException("The delivery endpoint did not appear.");
    }

    private static async Task JoinAsync(CliSandbox cli, Dictionary<string, string>? environment = null)
    {
        environment ??= [];
        (await cli.RunWithEnvironmentAsync(environment, "join", "delivery", "--as", "sender", "--sid", "sender-sid", "--wake", "never")).ShouldSucceed();
        (await cli.RunWithEnvironmentAsync(environment, "join", "delivery", "--as", "recipient", "--sid", "recipient-sid", "--wake", "claude")).ShouldSucceed();
    }

    private static Task<CliResult> SendAsync(CliSandbox cli, string body, Dictionary<string, string>? environment = null) =>
        cli.RunWithEnvironmentAsync(environment ?? [], "send", "delivery", "--as", "sender", "--sid", "sender-sid", "--to", "recipient", "-m", body);

    private static async Task InitializeAsync(Process process)
    {
        await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"initialize","id":1,"params":{"protocolVersion":"2025-06-18"}}""");
        await process.StandardInput.FlushAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var response = await process.StandardOutput.ReadLineAsync(timeout.Token);
        Assert.NotNull(response);
        Assert.Equal(1, JsonDocument.Parse(response).RootElement.GetProperty("id").GetInt32());
        await process.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized","params":{}}""");
        await process.StandardInput.FlushAsync();
    }

    private static async Task<string> ReadNotificationAsync(Process process)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        string? line;
        try { line = await process.StandardOutput.ReadLineAsync(timeout.Token); }
        catch (OperationCanceledException) { throw new Xunit.Sdk.XunitException("No Claude MCP delivery arrived within 3 seconds."); }
        Assert.NotNull(line);
        using var json = JsonDocument.Parse(line);
        Assert.Equal("notifications/claude/channel", json.RootElement.GetProperty("method").GetString());
        return json.RootElement.GetProperty("params").GetProperty("content").GetString()!;
    }

    private static async Task StopAsync(RunningCli channel)
    {
        channel.Process.StandardInput.Close();
        await channel.Completion;
    }
}
