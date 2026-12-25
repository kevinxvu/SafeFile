using System.Text.Json;
using SafeFile.Cli.Commands;

namespace SafeFile.Cli.Tests;

/// <summary><c>encrypt --volume-size</c> writes vaults in parts that the other commands read from <c>.001</c>.</summary>
public sealed class EncryptVolumesTests : IDisposable
{
    private const string Password = "correct horse battery staple";
    private const string VolumeSize = "1088k"; // 1 MiB chunk + 64 KiB, the smallest allowed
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
    public async Task Volumes_RoundTripAndAreDescribed()
    {
        var source = WriteBytes("movie.bin", 3 * 1_048_576 + 7);
        var vaults = Path.Combine(root, "vaults");

        var encrypt = await RunAsync("encrypt", source, "-o", vaults, "--volume-size", VolumeSize);

        Assert.Equal(0, encrypt.ExitCode);
        var first = Path.Combine(vaults, "movie.bin.safe.001");
        var item = Assert.Single(encrypt.Items);
        Assert.Equal(first, item.GetProperty("output").GetString());
        var volumes = item.GetProperty("volumes").EnumerateArray().Select(v => v.GetString()).ToList();
        Assert.Equal(3, volumes.Count);
        Assert.Equal(volumes.Order(StringComparer.Ordinal), Directory.GetFiles(vaults).Order(StringComparer.Ordinal));

        var info = await RunAsync("info", vaults);
        var described = Assert.Single(info.Items);
        Assert.Equal(first, described.GetProperty("path").GetString());
        Assert.Equal(3, described.GetProperty("volumeCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, Kind(described, "missingVolume"));
        Assert.Equal(volumes.Sum(v => new FileInfo(v!).Length), described.GetProperty("sizeBytes").GetInt64());

        Assert.Equal(0, (await RunAsync("verify", first)).ExitCode);
        var restored = Path.Combine(root, "restored");
        Assert.Equal(0, (await RunAsync("decrypt", first, "-o", restored)).ExitCode);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(Path.Combine(restored, "movie.bin")));
    }

    [Fact]
    public async Task ZipVault_InParts_RoundTrips()
    {
        WriteBytes(Path.Combine("album", "a.bin"), 2 * 1_048_576);
        WriteBytes(Path.Combine("album", "b.bin"), 10);
        var vaults = Path.Combine(root, "vaults");

        var encrypt = await RunAsync("encrypt", Path.Combine(root, "album"), "-o", vaults, "--volume-size", VolumeSize);

        Assert.Equal(0, encrypt.ExitCode);
        var restored = Path.Combine(root, "restored");
        Assert.Equal(0, (await RunAsync("decrypt", Path.Combine(vaults, "album.safe.001"), "-o", restored)).ExitCode);
        Assert.Equal(File.ReadAllBytes(Path.Combine(root, "album", "a.bin")),
            File.ReadAllBytes(Path.Combine(restored, "album", "a.bin")));
    }

    [Fact]
    public async Task MissingPart_FailsVerifyAndDecrypt()
    {
        var source = WriteBytes("data.bin", 3 * 1_048_576);
        var vaults = Path.Combine(root, "vaults");
        await RunAsync("encrypt", source, "-o", vaults, "--volume-size", VolumeSize);
        var first = Path.Combine(vaults, "data.bin.safe.001");
        var missing = Path.Combine(vaults, "data.bin.safe.002");
        File.Delete(missing);

        var info = await RunAsync("info", first);
        Assert.Equal(missing, Assert.Single(info.Items).GetProperty("missingVolume").GetString());

        var verify = await RunAsync("verify", first);
        Assert.NotEqual(0, verify.ExitCode);
        var verified = Assert.Single(verify.Items);
        Assert.Equal("missing_volume", verified.GetProperty("errorCode").GetString());
        Assert.True(verified.GetProperty("passwordValid").GetBoolean());

        var restored = Path.Combine(root, "restored");
        var decrypt = await RunAsync("decrypt", first, "-o", restored);
        Assert.NotEqual(0, decrypt.ExitCode);
        Assert.Equal("missing_volume", Assert.Single(decrypt.Items).GetProperty("errorCode").GetString());
        Assert.False(File.Exists(Path.Combine(restored, "data.bin")));
    }

    [Fact]
    public async Task FolderWithoutTheFirstPart_ReportsTheVault()
    {
        var vaults = Path.Combine(root, "vaults");
        await RunAsync("encrypt", WriteBytes("data.bin", 3 * 1_048_576), "-o", vaults, "--volume-size", VolumeSize);
        await RunAsync("encrypt", WriteBytes("whole.bin", 10), "-o", vaults);
        var first = Path.Combine(vaults, "data.bin.safe.001");
        File.Delete(first);

        foreach (var command in new[] { "info", "verify", "decrypt" })
        {
            string[] output = command == "decrypt" ? ["-o", Path.Combine(root, "restored")] : [];
            var run = await RunAsync([command, vaults, .. output]);

            Assert.NotEqual(0, run.ExitCode);
            Assert.Equal(2, run.Items.Count());
            var failed = Assert.Single(run.Items, item => item.GetProperty("status").GetString() == "failed");
            Assert.Equal(first, failed.GetProperty("path").GetString());
            Assert.Equal("missing_volume", failed.GetProperty("errorCode").GetString());
        }
        Assert.True(File.Exists(Path.Combine(root, "restored", "whole.bin")));
    }

    [Fact]
    public async Task LaterPart_IsRefused()
    {
        var source = WriteBytes("data.bin", 2 * 1_048_576);
        var vaults = Path.Combine(root, "vaults");
        await RunAsync("encrypt", source, "-o", vaults, "--volume-size", VolumeSize);

        var run = await RunAsync("info", Path.Combine(vaults, "data.bin.safe.002"));

        Assert.Equal(2, run.ExitCode);
    }

    [Theory]
    [InlineData("--mode", "perfile", "1g")]
    [InlineData("--mode", "zip", "1m")]
    [InlineData("--mode", "zip", "12x")]
    public async Task InvalidVolumeOptions_AreRefused(string option, string mode, string size)
    {
        WriteBytes(Path.Combine("folder", "a.bin"), 10);
        var vaults = Path.Combine(root, "vaults");

        var run = await RunAsync("encrypt", Path.Combine(root, "folder"), "-o", vaults, option, mode, "--volume-size", size);

        Assert.Equal(2, run.ExitCode);
        Assert.False(Directory.Exists(vaults) && Directory.EnumerateFileSystemEntries(vaults).Any());
    }

    [Theory]
    [InlineData("1048576", 1_048_576L)]
    [InlineData("700k", 700L * 1024)]
    [InlineData("700M", 700L * 1024 * 1024)]
    [InlineData(" 4g ", 4L * 1024 * 1024 * 1024)]
    [InlineData("", null)]
    [InlineData("m", null)]
    [InlineData("1.5g", null)]
    [InlineData("-1", null)]
    [InlineData("99999999999999999999g", null)]
    public void ParseSize_ReadsBytesAndBinaryUnits(string text, long? expected) =>
        Assert.Equal(expected, EncryptCommand.ParseSize(text));

    private static JsonValueKind Kind(JsonElement element, string name) =>
        element.TryGetProperty(name, out var value) ? value.ValueKind : JsonValueKind.Null;

    private string WriteBytes(string relativePath, int length)
    {
        var path = Path.Combine(root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var bytes = new byte[length];
        Random.Shared.NextBytes(bytes);
        File.WriteAllBytes(path, bytes);
        return path;
    }

    private static Task<CliRun> RunAsync(params string[] args) =>
        CliRunner.RunAsync(args, stdin =>
        {
            stdin.WriteLine(Password);
            stdin.Flush();
        });
}
