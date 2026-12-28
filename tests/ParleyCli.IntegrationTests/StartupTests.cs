namespace ParleyCli.IntegrationTests;

// Parley may run where its config folder is read-only or missing (an agent sandbox). Help, version
// and parse errors must still work there: the file log is optional.
public sealed class StartupTests
{
    [Theory]
    [InlineData(0, "--help")]
    [InlineData(0, "--version")]
    [InlineData(0, "join", "--help")]
    [InlineData(1, "--no-such-option")]
    public async Task Help_version_and_parse_errors_work_with_a_read_only_config_folder(
        int expectedExitCode, params string[] arguments)
    {
        // Windows has no Unix file modes and takes the config folder from the user profile.
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliSandbox();
        var config = Path.Combine(cli.Store, "read-only-config");
        Directory.CreateDirectory(config);
        File.SetUnixFileMode(config, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        try
        {
            var result = await cli.RunWithEnvironmentAsync(ConfigFolder(config), arguments);

            Assert.True(result.ExitCode == expectedExitCode,
                $"Expected exit code {expectedExitCode}, got {result.ExitCode}.\nstderr:\n{result.Stderr}");
            Assert.DoesNotContain("Exception", result.Stderr);
            Assert.False(Directory.Exists(Path.Combine(ApplicationData(config), "parley-cli")));
        }
        finally
        {
            File.SetUnixFileMode(config,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
    }

    [Fact]
    public async Task A_missing_config_folder_is_created_for_the_log_instead_of_logging_beside_the_working_directory()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliSandbox();
        var config = Path.Combine(cli.Store, "missing-config");
        var environment = ConfigFolder(config);
        environment["PARLEY_TRACE"] = "1";

        var result = await cli.RunWithEnvironmentAsync(environment, "--version");

        result.ShouldSucceed();
        var logs = Path.Combine(ApplicationData(config), "parley-cli", "logs");
        Assert.True(Directory.Exists(logs) && Directory.EnumerateFiles(logs, "parley-cli-*.log").Any(),
            $"Expected a log file under {logs}.\nstderr:\n{result.Stderr}");
    }

    [Fact]
    public async Task Help_does_not_run_the_update_check_but_the_command_does()
    {
        if (OperatingSystem.IsWindows()) return;
        using var cli = new CliSandbox();
        var config = Path.Combine(cli.Store, "update-config");
        var environment = ConfigFolder(config);
        // No config file, so update checks are on; the unreachable proxy keeps any request local.
        environment["PARLEY_CONFIG"] = Path.Combine(cli.Store, "no-such-config.json");
        environment["HTTPS_PROXY"] = "http://127.0.0.1:9";
        var updateLock = Path.Combine(ApplicationData(config), "parley-cli", "update-check.json.lock");

        var help = await cli.RunWithEnvironmentAsync(environment, "join", "--help");

        help.ShouldSucceed();
        Assert.False(File.Exists(updateLock), "join --help ran the update check.");

        // Without a detected harness join fails, but only after the update check has run.
        await cli.RunWithEnvironmentAsync(environment, "join", "update-probe", "--as", "recipient");

        Assert.True(File.Exists(updateLock), "join did not run the update check.");
    }

    [Fact]
    public async Task An_at_argument_is_not_expanded_from_a_response_file()
    {
        using var cli = new CliSandbox();
        var secret = Path.Combine(cli.Store, "secret.txt");
        File.WriteAllText(secret, "do-not-print-this");

        var result = await cli.RunAsync($"@{secret}");

        Assert.Equal(1, result.ExitCode);
        Assert.Contains($"@{secret}", result.Stderr);
        Assert.DoesNotContain("do-not-print-this", result.Stdout + result.Stderr);
    }

    [Fact]
    public async Task Missing_home_and_config_folders_never_fall_back_to_the_working_directory()
    {
        using var cli = new CliSandbox();
        // The caller chooses the working directory, so state planted there must never be read.
        var cwd = Path.Combine(cli.Store, "cwd");
        Directory.CreateDirectory(Path.Combine(cwd, "parley-cli"));
        File.WriteAllText(Path.Combine(cwd, "parley-cli", "config.json"), """{"trace":true}""");
        Directory.CreateDirectory(Path.Combine(cwd, ".parley", "channels"));
        File.WriteAllText(Path.Combine(cwd, ".parley", "channels", "planted.jsonl"),
            """{"ts":"2026-11-11T00:00:00Z","from":"author","sid":"s","text":"PLANTED","broadcast":true}""" + "\n");
        cli.WorkingDirectory = cwd;
        var environment = new Dictionary<string, string>
        {
            ["HOME"] = Path.Combine(cli.Store, "missing-home"),
            ["XDG_CONFIG_HOME"] = Path.Combine(cli.Store, "missing-config"),
            ["PARLEY_HOME"] = "",
            ["PARLEY_CONFIG"] = ""
        };

        var result = await cli.RunWithEnvironmentAsync(environment, "messages", "log", "planted");

        result.ShouldSucceed();
        Assert.DoesNotContain("[trace]", result.Stderr);
        Assert.DoesNotContain("PLANTED", result.Stdout + result.Stderr);
        Assert.Contains("has no messages", result.Stderr);
        Assert.Equal(
            [Path.Combine(cwd, "parley-cli", "config.json")],
            Directory.EnumerateFileSystemEntries(Path.Combine(cwd, "parley-cli")));
    }

    private static Dictionary<string, string> ConfigFolder(string path) => new()
    {
        // .NET reads XDG_CONFIG_HOME on Linux only; on macOS the folder follows HOME.
        [OperatingSystem.IsMacOS() ? "HOME" : "XDG_CONFIG_HOME"] = path
    };

    private static string ApplicationData(string path) =>
        OperatingSystem.IsMacOS() ? Path.Combine(path, "Library", "Application Support") : path;
}
