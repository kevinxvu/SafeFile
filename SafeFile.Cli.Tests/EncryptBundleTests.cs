namespace SafeFile.Cli.Tests;

/// <summary><c>encrypt --bundle</c> puts several files and folders into one zip vault.</summary>
public sealed class EncryptBundleTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private readonly string root = Directory.CreateTempSubdirectory("safefile-cli-tests-").FullName;

    public void Dispose()
    {
        try
        {
            Directory.Delete(root, recursive: true);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public async Task Bundle_DecryptsToFolderWithEverySource()
    {
        var note = Write("notes.txt", "note");
        var photo = Write(Path.Combine("photos", "a", "beach.txt"), "beach");
        Write(Path.Combine("photos", "skip", "no.txt"), "no");
        var vaults = Path.Combine(root, "vaults");

        var encrypt = await RunAsync(
            "encrypt", note, Path.Combine(root, "photos"), "--bundle", "trip.safe", "-o", vaults,
            "--exclude", Path.Combine(root, "photos", "skip"));

        Assert.Equal(0, encrypt.ExitCode);
        var vault = Path.Combine(vaults, "trip.safe");
        Assert.Equal([vault], Directory.GetFiles(vaults));
        var restored = Path.Combine(root, "restored");
        Assert.Equal(0, (await RunAsync("decrypt", vault, "-o", restored)).ExitCode);
        Assert.Equal("note", File.ReadAllText(Path.Combine(restored, "trip", "notes.txt")));
        Assert.Equal("beach", File.ReadAllText(Path.Combine(restored, "trip", "photos", "a", "beach.txt")));
        Assert.False(Directory.Exists(Path.Combine(restored, "trip", "photos", "skip")));
        Assert.True(File.Exists(photo));
    }

    [Fact]
    public async Task Bundle_ReadsSourcesFromFile()
    {
        var list = Path.Combine(root, "sources.txt");
        File.WriteAllLines(list, [Write("một.txt", "1"), Write("hai.txt", "2")]);
        var vaults = Path.Combine(root, "vaults");

        var encrypt = await RunAsync("encrypt", "--sources-from", list, "--bundle", "both", "-o", vaults);

        Assert.Equal(0, encrypt.ExitCode);
        var restored = Path.Combine(root, "restored");
        await RunAsync("decrypt", Path.Combine(vaults, "both.safe"), "-o", restored);
        Assert.Equal("1", File.ReadAllText(Path.Combine(restored, "both", "một.txt")));
        Assert.Equal("2", File.ReadAllText(Path.Combine(restored, "both", "hai.txt")));
    }

    [Fact]
    public async Task Bundle_RefusesSourcesWithTheSameName()
    {
        var first = Write(Path.Combine("x", "same.txt"), "1");
        var second = Write(Path.Combine("y", "SAME.txt"), "2");
        var vaults = Path.Combine(root, "vaults");

        var run = await RunAsync("encrypt", first, second, "--bundle", "both", "-o", vaults);

        Assert.NotEqual(0, run.ExitCode);
        Assert.False(File.Exists(Path.Combine(vaults, "both.safe")));
    }

    [Theory]
    [InlineData("..")]
    [InlineData("a/b")]
    public async Task Bundle_RefusesNamesThatAreNotPlain(string name)
    {
        var run = await RunAsync("encrypt", Write("f.txt", "f"), "--bundle", name, "-o", Path.Combine(root, "vaults"));

        Assert.Equal(2, run.ExitCode);
    }

    [Fact]
    public async Task Bundle_NeverOverwritesOneOfItsSources()
    {
        var source = Write("keep.safe", "keep");

        var run = await RunAsync("encrypt", source, "--bundle", "keep", "-o", root, "--overwrite");

        Assert.NotEqual(0, run.ExitCode);
        Assert.Equal("keep", File.ReadAllText(source));
    }

    private string Write(string relative, string content)
    {
        var path = Path.Combine(root, relative);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
        return path;
    }

    private static Task<CliRun> RunAsync(params string[] args) =>
        CliRunner.RunAsync(args, stdin =>
        {
            stdin.WriteLine(Password);
            stdin.Flush();
        });
}
