using ParleyCli.Channels;

namespace ParleyCli.IntegrationTests;

public sealed class AtomicFileTests
{
    [Fact]
    public async Task A_file_another_process_is_reading_is_replaced_once_the_reader_closes_it()
    {
        using var cli = new CliSandbox();
        Directory.CreateDirectory(cli.Store);
        var path = Path.Combine(cli.Store, "state");
        var temp = path + ".tmp";
        await File.WriteAllTextAsync(path, "old");
        await File.WriteAllTextAsync(temp, "new");

        var reader = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var replacement = Task.Run(() => AtomicFile.Replace(temp, path));
        await Task.Delay(200);
        // Only Windows makes the replacement wait for the reader.
        if (OperatingSystem.IsWindows()) Assert.False(replacement.IsCompleted);
        await reader.DisposeAsync();
        await replacement;

        Assert.Equal("new", await File.ReadAllTextAsync(path));
        Assert.False(File.Exists(temp));
    }

    [Fact]
    public void A_missing_replacement_fails()
    {
        using var cli = new CliSandbox();
        Directory.CreateDirectory(cli.Store);
        var path = Path.Combine(cli.Store, "state");

        Assert.Throws<FileNotFoundException>(() => AtomicFile.Replace(path + ".tmp", path));
    }
}
