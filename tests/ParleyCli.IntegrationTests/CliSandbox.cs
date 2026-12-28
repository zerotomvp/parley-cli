using System.Diagnostics;

namespace ParleyCli.IntegrationTests;

internal sealed class CliSandbox : IDisposable
{
    private readonly string _root;
    private readonly string _store;
    private readonly string _fakeBin;
    private readonly string _fileName;
    private readonly string[] _prefixArguments;

    /// <param name="shortStore">Keep the store path short enough to hold the delivery socket.
    /// macOS's own temporary directory is too long for that.</param>
    public CliSandbox(bool shortStore = false)
    {
        _root = FindRepositoryRoot();
        _store = shortStore && OperatingSystem.IsMacOS()
            ? $"/tmp/parley-{Guid.NewGuid().ToString("N")[..12]}"
            : Path.Combine(Path.GetTempPath(), $"parley-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_store);
        var configFile = Path.Combine(_store, "config", "parley-cli", "config.json");
        Directory.CreateDirectory(Path.GetDirectoryName(configFile)!);
        File.WriteAllText(configFile, """{"updates":{"check":false}}""");
        _fakeBin = Path.Combine(_store, "bin");
        Directory.CreateDirectory(_fakeBin);

        var supplied = Environment.GetEnvironmentVariable("PARLEY_TEST_EXECUTABLE");
        if (!string.IsNullOrWhiteSpace(supplied))
        {
            var executable = Path.GetFullPath(supplied);
            if (executable.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
            {
                _fileName = DotnetHost();
                _prefixArguments = [executable];
            }
            else
            {
                _fileName = executable;
                _prefixArguments = [];
            }
        }
        else
        {
            var configuration = Environment.GetEnvironmentVariable("CONFIGURATION")
                ?? new DirectoryInfo(AppContext.BaseDirectory).Parent?.Name
                ?? "Debug";
            var dll = Path.Combine(_root, "bin", configuration, "net10.0", "parley-cli.dll");
            _fileName = DotnetHost();
            _prefixArguments = [dll];
        }
    }

    public string Store => _store;

    /// <summary>The folder Parley runs from (default: the repository root).</summary>
    public string? WorkingDirectory { get; set; }

    public async Task<CliResult> RunAsync(params string[] arguments) =>
        await Start(arguments).Completion;

    public async Task<CliResult> RunWithEnvironmentAsync(
        IReadOnlyDictionary<string, string> environment, params string[] arguments) =>
        await Start(arguments, closeInput: true, environment: environment).Completion;

    public RunningCli Start(params string[] arguments) => Start(arguments, closeInput: true);

    public RunningCli StartInteractive(params string[] arguments) => Start(arguments, closeInput: false);

    public RunningCli StartInteractiveWithEnvironment(
        IReadOnlyDictionary<string, string> environment, params string[] arguments) =>
        Start(arguments, closeInput: false, environment: environment);

    private RunningCli Start(string[] arguments, bool closeInput,
        IReadOnlyDictionary<string, string>? environment = null)
    {
        var start = new ProcessStartInfo
        {
            FileName = _fileName,
            WorkingDirectory = WorkingDirectory ?? _root,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (var argument in _prefixArguments.Concat(arguments))
            start.ArgumentList.Add(argument);

        start.Environment["PARLEY_HOME"] = _store;
        start.Environment["PARLEY_CONFIG"] = ConfigFile;
        start.Environment.Remove("PARLEY_TRACE");
        start.Environment.Remove("PARLEY_ID");
        start.Environment.Remove("CODEX_THREAD_ID");
        start.Environment.Remove("CLAUDE_CODE_SESSION_ID");
        start.Environment.Remove("PI_SESSION_ID");
        start.Environment.Remove("PI_CODING_AGENT");
        if (environment is not null)
            foreach (var (name, value) in environment)
                start.Environment[name] = value;
        start.Environment["NO_COLOR"] = "1";
        start.Environment["PATH"] = _fakeBin;

        var process = Process.Start(start) ?? throw new InvalidOperationException("Failed to start Parley.");
        if (closeInput) process.StandardInput.Close();
        return new RunningCli(process, captureOutput: closeInput);
    }

    public string Transcript(string channel) =>
        Path.Combine(_store, "channels", $"{channel}.jsonl");

    public string Roster(string channel) =>
        Path.Combine(_store, "channels", $"{channel}.roster.jsonl");

    public string Cursor(string channel, string sid) =>
        Path.Combine(_store, "channels", $"{channel}.{sid}.cursor");

    public string ClaudeEndpointRegistration(int pid, long startedAt) =>
        Path.Combine(_store, "runtime", "claude", $"{pid}-{startedAt}.json");

    public string ConfigFile =>
        Path.Combine(_store, "config", "parley-cli", "config.json");

    public void Dispose()
    {
        if (Directory.Exists(_store)) Directory.Delete(_store, recursive: true);
    }

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null)
        {
            if (File.Exists(Path.Combine(directory.FullName, "parley-cli.csproj")))
                return directory.FullName;
            directory = directory.Parent;
        }
        throw new DirectoryNotFoundException("Could not locate parley-cli.csproj from the test output directory.");
    }

    public void ConfigureRunningCodex(string socketPath)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The fake Codex Unix-socket fixture is Unix-only.");

        var path = Path.Combine(_fakeBin, "codex");
        var json = System.Text.Json.JsonSerializer.Serialize(new { status = "running", socketPath });
        File.WriteAllText(path, $"#!/bin/sh\nprintf '%s\\n' '{json}'\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void ConfigureClaudeAgents(string json)
    {
        if (OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The fake Claude shell fixture is Unix-only.");

        UpdateClaudeAgents(json);
        var state = Path.Combine(_store, "claude-agents.json");
        var path = Path.Combine(_fakeBin, "claude");
        File.WriteAllText(path, $"#!/bin/sh\nexec '{FindOnPath("cat")}' '{state}'\n");
        File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
    }

    public void UpdateClaudeAgents(string json) =>
        File.WriteAllText(Path.Combine(_store, "claude-agents.json"), json);

    private static string DotnetHost() =>
        Environment.GetEnvironmentVariable("DOTNET_HOST_PATH")
        ?? Environment.ProcessPath
        ?? "dotnet";

    private static string FindOnPath(string executable)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "")
                     .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
        {
            var candidate = Path.Combine(directory, executable);
            if (File.Exists(candidate)) return candidate;
        }
        throw new FileNotFoundException($"Could not find '{executable}' on PATH.");
    }
}

internal sealed class RunningCli
{
    public RunningCli(Process process, bool captureOutput = true)
    {
        Process = process;
        // An interactive process lives for the whole test, so its exit limit starts when the test
        // awaits the exit. From the start of the process, the limit would kill it under a slow test.
        _completion = captureOutput ? CompleteAsync(process) : null;
    }

    private Task<CliResult>? _completion;

    public Process Process { get; }
    public Task<CliResult> Completion => _completion ??= WaitOnlyAsync(Process);

    private static async Task<CliResult> WaitOnlyAsync(Process process)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        return new CliResult(process.ExitCode, "", "");
    }

    private static async Task<CliResult> CompleteAsync(Process process)
    {
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            await process.WaitForExitAsync(timeout.Token);
        }
        catch
        {
            try { process.Kill(entireProcessTree: true); } catch { }
            throw;
        }
        return new CliResult(process.ExitCode, await stdout, await stderr);
    }
}

internal sealed record CliResult(int ExitCode, string Stdout, string Stderr)
{
    public void ShouldSucceed() => Assert.True(ExitCode == 0,
        $"Expected exit code 0, got {ExitCode}.\nstdout:\n{Stdout}\nstderr:\n{Stderr}");
}
