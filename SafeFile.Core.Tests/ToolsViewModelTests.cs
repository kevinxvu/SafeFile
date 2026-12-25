using System.Security.Cryptography;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using SafeFile.Core.IO;
using SafeFile.Core.Services;
using SafeFile.Services;
using SafeFile.ViewModels;

namespace SafeFile.Core.Tests;

public sealed class ToolsViewModelTests
{
    // Published digests of "abc" (RFC 1321, FIPS 180).
    [Theory]
    [InlineData("MD5", "900150983cd24fb0d6963f7d28e17f72")]
    [InlineData("SHA-1", "a9993e364706816aba3e25717850c26c9cd0d89d")]
    [InlineData("SHA-256", "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad")]
    [InlineData("SHA-384", "cb00753f45a35e8bb5a03d699ac65007272c32ab0eded1631a8b605a43ff5bed8086072ba1e7cc2358baeca134c825a7")]
    [InlineData("SHA-512", "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f")]
    public void Hash_EachAlgorithm_MatchesThePublishedDigest(string name, string expected)
    {
        var viewModel = CreateViewModel();
        viewModel.HashInput = "abc";
        viewModel.SelectedHashAlgorithm = viewModel.HashAlgorithms.Single(item => item.Name == name);
        viewModel.CalculateHashCommand.Execute(null);

        Assert.Equal(expected, viewModel.HashResult);
        Assert.Contains(name, viewModel.HashStatus);
        Assert.Equal(name is "MD5" or "SHA-1", viewModel.IsLegacyHash);

        viewModel.HashUseBase64 = true;
        Assert.Equal(Convert.ToBase64String(Convert.FromHexString(expected)), viewModel.HashResult);
    }

    [Fact]
    public void Hash_ResultFollowsTheAlgorithmAndTheText()
    {
        var viewModel = CreateViewModel();
        Assert.Equal("SHA-256", viewModel.SelectedHashAlgorithm.Name);
        Assert.Contains(viewModel.SelectedHashAlgorithm, viewModel.HashAlgorithms);
        Assert.False(viewModel.CanCalculateHash);
        viewModel.CalculateHashCommand.Execute(null);
        Assert.False(viewModel.HasHashResult);

        viewModel.HashInput = "abc";
        viewModel.CalculateHashCommand.Execute(null);
        viewModel.SelectedHashAlgorithm = viewModel.HashAlgorithms[0];
        Assert.Equal(TextCryptoService.ComputeHashHex("abc", TextHashAlgorithm.Md5), viewModel.HashResult);

        viewModel.HashInput = "abcd";
        Assert.False(viewModel.HasHashResult);
        Assert.Equal("", viewModel.HashStatus);
    }

    [Fact]
    public async Task HashFile_MatchesTheContent_AndComparesWithAKnownHash()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "download.bin");
        var content = RandomNumberGenerator.GetBytes(3 * 1_048_576 + 5);
        await File.WriteAllBytesAsync(path, content);
        var expected = Convert.ToHexStringLower(SHA256.HashData(content));
        var viewModel = CreateViewModel();
        viewModel.HashFromFile = true;
        Assert.False(viewModel.CanCalculateHash);

        viewModel.SelectHashFile(path);
        await viewModel.CalculateHashCommand.ExecuteAsync(null);

        Assert.Equal(expected, viewModel.HashResult);
        Assert.False(viewModel.IsHashingFile);
        Assert.False(viewModel.HasHashComparison);
        foreach (var known in new[]
                 {
                     expected.ToUpperInvariant(), $" {expected}  download.bin", "sha256:" + expected,
                     Convert.ToBase64String(SHA256.HashData(content))
                 })
        {
            viewModel.ExpectedHash = known;
            Assert.True(viewModel.IsHashMatch, known);
        }
        viewModel.ExpectedHash = "0" + expected[1..^1] + "x";
        Assert.True(viewModel.IsHashMismatch);

        // The format changes in place; another algorithm needs the file again.
        viewModel.HashUseBase64 = true;
        Assert.Equal(Convert.ToBase64String(SHA256.HashData(content)), viewModel.HashResult);
        viewModel.SelectedHashAlgorithm = viewModel.HashAlgorithms[0];
        Assert.False(viewModel.HasHashResult);
        Assert.False(viewModel.HasHashComparison);
    }

    [Theory]
    [InlineData(TextHashAlgorithm.Md5)]
    [InlineData(TextHashAlgorithm.Sha1)]
    [InlineData(TextHashAlgorithm.Sha256)]
    [InlineData(TextHashAlgorithm.Sha384)]
    [InlineData(TextHashAlgorithm.Sha512)]
    public async Task FileHasher_AgreesWithTheTextHash(TextHashAlgorithm algorithm)
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "a.txt");
        foreach (var text in new[] { "", "abc" })
        {
            await File.WriteAllTextAsync(path, text);
            Assert.Equal(
                TextCryptoService.ComputeHashHex(text, algorithm),
                Convert.ToHexStringLower(await FileHasher.ComputeAsync(path, algorithm)));
        }
    }

    [Fact]
    public async Task FileHasher_StopsWhenCancelled()
    {
        using var temp = new TempDirectory();
        var path = Path.Combine(temp.Path, "a.bin");
        await File.WriteAllBytesAsync(path, new byte[4 * 1_048_576]);
        using var cts = new CancellationTokenSource();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => FileHasher.ComputeAsync(
            path, TextHashAlgorithm.Sha256, new CancelOnReport(cts), cts.Token));
    }

    private sealed class CancelOnReport(CancellationTokenSource cts) : IProgress<double>
    {
        public void Report(double value) => cts.Cancel();
    }

    private static ToolsViewModel CreateViewModel() => new(
        new NoFilePicker(), new NoClipboard(), new NoErrorDialog(), new SettingsService(),
        NullLogger<FileEncryptor>.Instance);

    private sealed class NoClipboard : IClipboardService
    {
        public Task SetTextAsync(string text) => Task.CompletedTask;
    }

    private sealed class NoErrorDialog : IErrorDialogService
    {
        public Task ShowErrorAsync(string message, string? title = null) =>
            throw new InvalidOperationException(message);
    }

    private sealed class NoFilePicker : IFilePickerService
    {
        public Task<string?> PickFileAsync(string title, IReadOnlyList<FilePickerFileType>? filters = null) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> PickFilesAsync(string title, IReadOnlyList<FilePickerFileType>? filters = null) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> PickFoldersAsync(string title) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, IReadOnlyList<FilePickerFileType>? filters = null) => Task.FromResult<string?>(null);
        public void OpenFolder(string path) { }
    }
}
