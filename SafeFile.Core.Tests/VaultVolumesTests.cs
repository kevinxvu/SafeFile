using System.Buffers.Binary;
using System.Security.Cryptography;
using SafeFile.Core.Crypto;
using SafeFile.Core.IO;

namespace SafeFile.Core.Tests;

public sealed class VaultVolumesTests
{
    private static readonly Argon2Parameters FastKdf = new(16_384, 1, 1);
    private const int Chunk = 1_048_576;
    private static readonly long Volume = VaultVolumes.MinimumVolumeSize(Chunk);
    private static readonly byte[] Password = "volume-test-password"u8.ToArray();

    private static FileEncryptor InParts(long? volumeSize = null) =>
        new(consumerThreads: 2) { VolumeSizeBytes = volumeSize ?? Volume };

    [Theory]
    [InlineData("x.safe.001", true, 1)]
    [InlineData("x.safe.002", true, 2)]
    [InlineData("x.safe.1000", true, 1000)]
    [InlineData("x.SAFE.010", true, 10)]
    [InlineData("x.safe.01", false, 0)]
    [InlineData("x.safe.0001", false, 0)]
    [InlineData("x.safe.000", false, 0)]
    [InlineData(".safe.001", false, 0)]
    [InlineData("x.zip.001", false, 0)]
    [InlineData("x.safe", false, 0)]
    public void TryParsePart_AcceptsOnlyPartNames(string name, bool ok, int number)
    {
        Assert.Equal(ok, VaultVolumes.TryParsePart(name, out var vault, out var parsed));
        Assert.Equal(number, parsed);
        if (ok)
            Assert.Equal(name[..name.LastIndexOf('.')], vault);
    }

    [Fact]
    public async Task FileVault_InParts_RoundTripsAndJoinsIntoAnOrdinaryVault()
    {
        using var temp = new TempDirectory();
        var source = Path.Combine(temp.Path, "movie.bin");
        var content = RandomNumberGenerator.GetBytes(3 * Chunk + 12_345);
        await File.WriteAllBytesAsync(source, content);
        var vault = Path.Combine(temp.Path, "movie.bin.safe");

        var output = await InParts().EncryptFileAsync(source, vault, Password, Chunk, FastKdf);

        Assert.Equal(vault + ".001", output);
        Assert.False(File.Exists(vault));
        // Each part holds one full chunk record; the short last chunk fits after the third.
        var parts = VaultVolumes.FindParts(output);
        Assert.Equal(3, parts.Count);
        Assert.All(parts, part => Assert.True(new FileInfo(part).Length <= Volume));
        // Every part after the first starts with a whole chunk record (its nonce size).
        foreach (var part in parts.Skip(1))
        {
            var start = new byte[4];
            await using (var stream = File.OpenRead(part))
                stream.ReadExactly(start);
            Assert.Equal(AesGcmEngine.NonceSize, BinaryPrimitives.ReadInt32LittleEndian(start));
        }

        var restored = Path.Combine(temp.Path, "restored", "movie.bin");
        Directory.CreateDirectory(Path.GetDirectoryName(restored)!);
        await new FileEncryptor().DecryptFileAsync(output, restored, Password);
        Assert.Equal(content, await File.ReadAllBytesAsync(restored));

        // Joining the parts gives a vault that opens without knowing about parts.
        var joined = Path.Combine(temp.Path, "joined.safe");
        await using (var target = File.Create(joined))
            foreach (var part in parts)
                await using (var stream = File.OpenRead(part))
                    await stream.CopyToAsync(target);
        var fromJoined = Path.Combine(temp.Path, "from-joined.bin");
        await new FileEncryptor().DecryptFileAsync(joined, fromJoined, Password);
        Assert.Equal(content, await File.ReadAllBytesAsync(fromJoined));

        var info = VaultVolumes.Inspect(output);
        Assert.Null(info.MissingPart);
        Assert.Equal(parts.Sum(part => new FileInfo(part).Length), info.TotalLength);
        var metadata = await new FileEncryptor().ReadVaultMetadataAsync(output, Password);
        Assert.Equal("movie.bin", metadata.OriginalFileName);
        Assert.Equal(info.TotalLength, metadata.VaultSizeBytes);
    }

    [Fact]
    public async Task SmallVault_InParts_IsOnePart()
    {
        using var temp = new TempDirectory();
        var source = Path.Combine(temp.Path, "note.txt");
        await File.WriteAllTextAsync(source, "hello");

        var output = await InParts().EncryptFileAsync(source, source + ".safe", Password, Chunk, FastKdf);

        Assert.Single(VaultVolumes.FindParts(output));
        Assert.Null(VaultVolumes.Inspect(output).MissingPart);
    }

    [Fact]
    public async Task ZipVault_InParts_RoundTrips()
    {
        using var temp = new TempDirectory();
        var folder = Path.Combine(temp.Path, "Photos");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        var first = RandomNumberGenerator.GetBytes(2 * Chunk);
        var second = RandomNumberGenerator.GetBytes(Chunk / 2);
        await File.WriteAllBytesAsync(Path.Combine(folder, "a.bin"), first);
        await File.WriteAllBytesAsync(Path.Combine(folder, "sub", "b.bin"), second);
        var outputFolder = Path.Combine(temp.Path, "out");
        Directory.CreateDirectory(outputFolder);

        var output = await InParts().EncryptFolderZipAsync(
            folder, Path.Combine(outputFolder, "Photos.safe"), Password, Chunk, FastKdf);

        Assert.True(VaultVolumes.FindParts(output).Count >= 2);
        var restored = Path.Combine(temp.Path, "restored");
        await new FileEncryptor().DecryptFolderZipAsync(output, restored, Password);
        Assert.Equal(first, await File.ReadAllBytesAsync(Path.Combine(restored, "a.bin")));
        Assert.Equal(second, await File.ReadAllBytesAsync(Path.Combine(restored, "sub", "b.bin")));
    }

    [Theory]
    [InlineData(2)]
    [InlineData(3)]
    public async Task MissingPart_IsNamed_WhenInspectingAndDecrypting(int missing)
    {
        using var temp = new TempDirectory();
        var source = Path.Combine(temp.Path, "data.bin");
        await File.WriteAllBytesAsync(source, RandomNumberGenerator.GetBytes(3 * Chunk + 1));
        var output = await InParts().EncryptFileAsync(source, source + ".safe", Password, Chunk, FastKdf);
        var gone = VaultVolumes.PartPath(source + ".safe", missing);
        File.Delete(gone);

        Assert.Equal(gone, VaultVolumes.Inspect(output).MissingPart);
        var restored = Path.Combine(temp.Path, "restored.bin");
        var ex = await Assert.ThrowsAsync<MissingVolumeException>(
            () => new FileEncryptor().DecryptFileAsync(output, restored, Password));
        Assert.Equal(gone, ex.MissingPartPath);
    }

    [Fact]
    public async Task LaterPart_CannotBeOpenedAlone()
    {
        using var temp = new TempDirectory();
        var source = Path.Combine(temp.Path, "data.bin");
        await File.WriteAllBytesAsync(source, RandomNumberGenerator.GetBytes(2 * Chunk));
        await InParts().EncryptFileAsync(source, source + ".safe", Password, Chunk, FastKdf);

        await Assert.ThrowsAsync<ArgumentException>(() => new FileEncryptor().DecryptFileAsync(
            source + ".safe.002", Path.Combine(temp.Path, "restored.bin"), Password));
    }

    [Fact]
    public async Task ExistingVaultOrPart_IsNotOverwritten_UnlessAsked()
    {
        using var temp = new TempDirectory();
        var source = Path.Combine(temp.Path, "data.bin");
        await File.WriteAllBytesAsync(source, RandomNumberGenerator.GetBytes(3 * Chunk));
        var vault = source + ".safe";
        await InParts().EncryptFileAsync(source, vault, Password, Chunk, FastKdf);
        Assert.Equal(3, VaultVolumes.ExistingParts(vault).Count);

        await Assert.ThrowsAsync<IOException>(
            () => InParts().EncryptFileAsync(source, vault, Password, Chunk, FastKdf));
        Assert.Equal(3, VaultVolumes.ExistingParts(vault).Count);

        // Overwriting with larger parts removes the parts left over from the old vault.
        var output = await InParts(4L * Chunk).EncryptFileAsync(
            source, vault, Password, Chunk, FastKdf, overwriteExisting: true);
        Assert.Single(VaultVolumes.ExistingParts(vault));
        var restored = Path.Combine(temp.Path, "restored.bin");
        await new FileEncryptor().DecryptFileAsync(output, restored, Password);
        Assert.Equal(await File.ReadAllBytesAsync(source), await File.ReadAllBytesAsync(restored));

        // An ordinary vault of the same name also counts as existing.
        File.Delete(output);
        await File.WriteAllTextAsync(vault, "old");
        await Assert.ThrowsAsync<IOException>(
            () => InParts().EncryptFileAsync(source, vault, Password, Chunk, FastKdf));
        Assert.Empty(VaultVolumes.ExistingParts(vault));
    }

    [Fact]
    public async Task VolumeSize_MustHoldAChunkAndTheHeader()
    {
        using var temp = new TempDirectory();
        var source = Path.Combine(temp.Path, "data.bin");
        await File.WriteAllTextAsync(source, "x");

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => InParts(Volume - 1)
            .EncryptFileAsync(source, source + ".safe", Password, Chunk, FastKdf));
        Assert.Empty(VaultVolumes.ExistingParts(source + ".safe"));
    }

    [Fact]
    public async Task PerFileVaults_CannotBeWrittenInParts()
    {
        using var temp = new TempDirectory();
        var folder = Path.Combine(temp.Path, "docs");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Combine(folder, "a.txt"), "a");

        await Assert.ThrowsAsync<ArgumentException>(() => InParts().EncryptFolderPerFileAsync(
            folder, Path.Combine(temp.Path, "docs_encrypted"), Password, Chunk, FastKdf));
    }

    [Fact]
    public void ReadStream_SeeksAcrossParts()
    {
        using var temp = new TempDirectory();
        var vault = Path.Combine(temp.Path, "x.safe");
        File.WriteAllBytes(vault + ".001", [1, 2, 3]);
        File.WriteAllBytes(vault + ".002", [4, 5]);
        File.WriteAllBytes(vault + ".003", [6, 7, 8, 9]);

        using var stream = VaultVolumes.OpenRead(vault + ".001");
        Assert.Equal(9, stream.Length);
        stream.Seek(2, SeekOrigin.Begin);
        var buffer = new byte[5];
        stream.ReadExactly(buffer);
        Assert.Equal(new byte[] { 3, 4, 5, 6, 7 }, buffer);
        stream.Seek(-1, SeekOrigin.End);
        Assert.Equal(9, stream.ReadByte());
        Assert.Equal(-1, stream.ReadByte());
    }
}
