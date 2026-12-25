using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using SafeFile.Core.Crypto;
using SafeFile.Core.IO;
using SafeFile.Core.Models;
using SafeFile.Core.Services;
using SafeFile.Services;
using SafeFile.ViewModels;

namespace SafeFile.Core.Tests;

public sealed class DecryptViewModelTests
{
    private static readonly Argon2Parameters FastKdf = new(16_384, 1, 1);

    [Fact]
    public async Task ExcludedFolder_FiltersQueue_AndClearRestoresVaults()
    {
        using var temp = new TempDirectory();
        var sourceFiles = Directory.CreateDirectory(Path.Combine(temp.Path, "plain")).FullName;
        var vaultRoot = Directory.CreateDirectory(Path.Combine(temp.Path, "vaults")).FullName;
        var excludedVaultRoot = Directory.CreateDirectory(Path.Combine(vaultRoot, "excluded")).FullName;
        var firstSource = Path.Combine(sourceFiles, "first.txt");
        var secondSource = Path.Combine(sourceFiles, "second.txt");
        await File.WriteAllTextAsync(firstSource, "first");
        await File.WriteAllTextAsync(secondSource, "second");
        var password = "decrypt-queue-password"u8.ToArray();
        var encryptor = new FileEncryptor(consumerThreads: 2);
        await encryptor.EncryptFileAsync(
            firstSource, Path.Combine(vaultRoot, "first.safe"),
            password, 1_048_576, FastKdf);
        await encryptor.EncryptFileAsync(
            secondSource, Path.Combine(excludedVaultRoot, "second.safe"),
            password, 1_048_576, FastKdf);

        var picker = new StubFilePicker { Folders = [excludedVaultRoot] };
        var errors = new RecordingErrorDialog();
        var viewModel = new DecryptViewModel(
            picker,
            errors,
            new SettingsService(),
            NullLogger<FileEncryptor>.Instance);

        await viewModel.AddDroppedSourcesAsync([vaultRoot]);
        Assert.Equal(2, viewModel.Items.Count);

        await viewModel.BrowseExcludedFoldersCommand.ExecuteAsync(null);
        Assert.Single(viewModel.Items);
        Assert.DoesNotContain(
            viewModel.Items,
            item => item.SourcePath.StartsWith(excludedVaultRoot, StringComparison.Ordinal));
        Assert.Empty(errors.Messages);

        await viewModel.ClearExcludedFoldersCommand.ExecuteAsync(null);
        Assert.Equal(2, viewModel.Items.Count);
    }

    [Fact]
    public async Task VaultInParts_IsOneRow_AndDecrypts()
    {
        using var temp = new TempDirectory();
        var (firstPart, content) = await CreateVaultInPartsAsync(temp.Path);
        var parts = VaultVolumes.FindParts(firstPart);
        var errors = new RecordingErrorDialog();
        var viewModel = CreateViewModel(temp.Path, errors);

        // The folder, and every part selected at once, give the same single row.
        await viewModel.AddDroppedSourcesAsync([Path.GetDirectoryName(firstPart)!]);
        await viewModel.AddDroppedSourcesAsync(parts);

        var item = Assert.Single(viewModel.Items);
        Assert.Empty(errors.Messages);
        Assert.True(item.IsValid);
        Assert.Equal(parts.Count, item.PartCount);
        Assert.Equal(parts.Sum(part => new FileInfo(part).Length), item.VaultSizeBytes);

        viewModel.Password = PartsPassword;
        await viewModel.DecryptCommand.ExecuteAsync(null);

        Assert.Empty(errors.Messages);
        Assert.Equal(content, await File.ReadAllBytesAsync(
            Path.Combine(viewModel.OutputPath, "movie.bin")));
    }

    [Fact]
    public async Task VaultInParts_MissingPart_IsInvalidAndNamed()
    {
        using var temp = new TempDirectory();
        var (firstPart, _) = await CreateVaultInPartsAsync(temp.Path);
        var second = VaultVolumes.FindParts(firstPart)[1];
        File.Delete(second);
        var viewModel = CreateViewModel(temp.Path, new RecordingErrorDialog());

        await viewModel.AddDroppedSourcesAsync([firstPart]);

        var item = Assert.Single(viewModel.Items);
        Assert.False(item.IsValid);
        Assert.Contains(Path.GetFileName(second), item.ErrorMessage);
    }

    [Fact]
    public async Task VaultInParts_OnlyLaterPartSelected_AsksForTheFirst()
    {
        using var temp = new TempDirectory();
        var (firstPart, _) = await CreateVaultInPartsAsync(temp.Path);
        var errors = new RecordingErrorDialog();
        var viewModel = CreateViewModel(temp.Path, errors);

        await viewModel.AddDroppedSourcesAsync([VaultVolumes.FindParts(firstPart)[1]]);

        Assert.Empty(viewModel.Items);
        Assert.Contains(Path.GetFileName(firstPart), Assert.Single(errors.Messages));
        Assert.False(viewModel.IsBusy);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedDecrypt_DeletesPartialOutputOnlyWhenAsked(bool delete)
    {
        using var temp = new TempDirectory();
        var (firstPart, _) = await CreateVaultInPartsAsync(temp.Path);
        var errors = new RecordingErrorDialog();
        var viewModel = CreateViewModel(temp.Path, errors);
        await viewModel.AddDroppedSourcesAsync([firstPart]);
        viewModel.Password = PartsPassword;
        Assert.False(viewModel.DeleteIncompleteOutput);
        viewModel.DeleteIncompleteOutput = delete;
        // The last part goes away after the scan, so decryption fails midway.
        var last = VaultVolumes.FindParts(firstPart)[^1];
        File.Delete(last);

        await viewModel.DecryptCommand.ExecuteAsync(null);

        Assert.Contains(Path.GetFileName(last), Assert.Single(viewModel.Items).ErrorMessage);
        Assert.Single(errors.Messages);
        Assert.Equal(!delete, File.Exists(Path.Combine(viewModel.OutputPath, "movie.bin")));
    }

    private const string PartsPassword = "decrypt-parts-password";

    private static async Task<(string FirstPart, byte[] Content)> CreateVaultInPartsAsync(string root)
    {
        const int chunk = 1_048_576;
        var source = Path.Combine(root, "movie.bin");
        var content = RandomNumberGenerator.GetBytes(3 * chunk + 12_345);
        await File.WriteAllBytesAsync(source, content);
        var vaults = Directory.CreateDirectory(Path.Combine(root, "vaults")).FullName;
        var encryptor = new FileEncryptor(consumerThreads: 2)
        {
            VolumeSizeBytes = VaultVolumes.MinimumVolumeSize(chunk)
        };
        var firstPart = await encryptor.EncryptFileAsync(
            source, Path.Combine(vaults, "movie.bin.safe"),
            Encoding.UTF8.GetBytes(PartsPassword), chunk, FastKdf);
        Assert.Equal(3, VaultVolumes.FindParts(firstPart).Count);
        return (firstPart, content);
    }

    /// <summary>A view model that decrypts below <paramref name="root"/>, not into the user's folder.</summary>
    private static DecryptViewModel CreateViewModel(string root, IErrorDialogService errors)
    {
        var viewModel = new DecryptViewModel(
            new StubFilePicker(), errors, new SettingsService(),
            NullLogger<FileEncryptor>.Instance)
        {
            OpenFolderWhenDone = false
        };
        var output = Path.Combine(root, "output");
        typeof(DecryptViewModel)
            .GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(viewModel, new AppSettings { DefaultDecryptOutputPath = output, MaxThreads = 2 });
        Assert.Equal(output, viewModel.OutputPath);
        return viewModel;
    }

    [Fact]
    public async Task FolderNames_AfterEncrypt_ReverifiesManifestAndEnablesActions()
    {
        using var temp = new TempDirectory();
        var root = Directory.CreateDirectory(Path.Combine(temp.Path, "folder-names")).FullName;
        Directory.CreateDirectory(Path.Combine(root, "album"));
        var errors = new RecordingErrorDialog();
        var service = new FolderNameProtectionService(
            new TextCryptoService(),
            NullLogger<FolderNameProtectionService>.Instance);
        var viewModel = new FolderNamesViewModel(
            new StubFilePicker(),
            errors,
            new SettingsService(),
            service);
        const string password = "folder-names-action-password";

        await viewModel.SelectFolderAsync(root);
        viewModel.Password = password;
        viewModel.ConfirmPassword = password;
        await viewModel.EncryptCommand.ExecuteAsync(null);

        Assert.True(viewModel.HasManifest);
        Assert.True(viewModel.IsManifestVerified);
        Assert.True(viewModel.CanEncrypt);
        Assert.True(viewModel.CanDecrypt);
        Assert.Empty(errors.Messages);
    }

    [Fact]
    public async Task Decrypt_IsReadyOnlyWithAValidVaultAndAPassword()
    {
        using var temp = new TempDirectory();
        var (firstPart, _) = await CreateVaultInPartsAsync(temp.Path);
        var viewModel = CreateViewModel(temp.Path, new RecordingErrorDialog());
        // Scan progress arrives on the thread pool here, where there is no UI thread.
        var changed = new System.Collections.Concurrent.ConcurrentQueue<string?>();
        viewModel.PropertyChanged += (_, e) => changed.Enqueue(e.PropertyName);

        Assert.False(viewModel.CanDecrypt);
        Assert.Equal(Text("DecryptSelectionRequired"), viewModel.ReadinessHint);

        await viewModel.AddDroppedSourcesAsync([firstPart]);
        Assert.False(viewModel.CanDecrypt);
        Assert.Equal(Text("DecryptPasswordRequired"), viewModel.ReadinessHint);
        Assert.False(viewModel.IsStatusProgressVisible);

        changed.Clear();
        viewModel.Password = "any-password";
        Assert.True(viewModel.CanDecrypt);
        Assert.False(viewModel.HasReadinessHint);
        Assert.Contains(nameof(viewModel.CanDecrypt), changed);

        viewModel.ClearItemsCommand.Execute(null);
        Assert.False(viewModel.CanDecrypt);
    }

    [Fact]
    public void Encrypt_IsReadyOnlyWithASourceAndALongEnoughPassword()
    {
        using var temp = new TempDirectory();
        var source = Path.Combine(temp.Path, "plain.txt");
        File.WriteAllText(source, "content");
        var settings = new SettingsService();
        var minimum = settings.Load().MinPasswordLength;
        var viewModel = new EncryptViewModel(
            new StubFilePicker(), new RecordingErrorDialog(), settings,
            NullLogger<FileEncryptor>.Instance);

        Assert.False(viewModel.CanEncrypt);
        Assert.Equal(Text("SourceRequired"), viewModel.ReadinessHint);

        viewModel.SelectSourceFiles([source]);
        Assert.Equal(Text("PasswordRequired"), viewModel.ReadinessHint);

        viewModel.Password = new string('a', minimum - 1);
        Assert.False(viewModel.CanEncrypt);
        Assert.True(viewModel.HasReadinessHint);

        viewModel.Password = viewModel.ConfirmPassword = new string('a', minimum);
        Assert.True(viewModel.CanEncrypt);
        Assert.False(viewModel.HasReadinessHint);
    }

    private static string Text(string key) => LocalizationService.Instance.Get(key);

    private sealed class StubFilePicker : IFilePickerService
    {
        public IReadOnlyList<string> Folders { get; init; } = [];
        public Task<string?> PickFileAsync(string title, IReadOnlyList<FilePickerFileType>? filters = null) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> PickFilesAsync(string title, IReadOnlyList<FilePickerFileType>? filters = null) => Task.FromResult<IReadOnlyList<string>>([]);
        public Task<string?> PickFolderAsync(string title) => Task.FromResult<string?>(null);
        public Task<IReadOnlyList<string>> PickFoldersAsync(string title) => Task.FromResult(Folders);
        public Task<string?> PickSaveFileAsync(string title, string suggestedFileName, IReadOnlyList<FilePickerFileType>? filters = null) => Task.FromResult<string?>(null);
        public void OpenFolder(string path) { }
    }

    private sealed class RecordingErrorDialog : IErrorDialogService
    {
        public List<string> Messages { get; } = [];
        public Task ShowErrorAsync(string message, string? title = null)
        {
            Messages.Add(message);
            return Task.CompletedTask;
        }
    }
}
