using Microsoft.Extensions.DependencyInjection;

namespace ParleyCli;

public static class Cli
{
    /// <summary>How every command line is parsed. Response files are off: System.CommandLine expands
    /// `@file` by default and echoes the tokens it does not recognise, so `parley @<settings.json>`
    /// would print the file, secrets included.</summary>
    public static System.CommandLine.ParserConfiguration Parser { get; } = new() { ResponseFileTokenReplacer = null };

    private static IServiceProvider? _serviceProvider;

    public static IServiceProvider Services =>
        _serviceProvider ?? throw new InvalidOperationException(
            "Services not configured. Call Cli.ConfigureServices first.");

    public static void ConfigureServices(Action<IServiceCollection> configure)
    {
        var services = new ServiceCollection();
        configure(services);
        _serviceProvider = services.BuildServiceProvider();
    }
}
