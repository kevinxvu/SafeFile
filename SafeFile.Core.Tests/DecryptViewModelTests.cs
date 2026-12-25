using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using Avalonia.Platform.Storage;
using Microsoft.Extensions.Logging.Abstractions;
using SafeFile.Core.Crypto;
using SafeFile.Core.Format;
using SafeFile.Core.IO;
using SafeFile.Core.Models;
using SafeFile.Core.Services;
using SafeFile.Services;
using SafeFile.ViewModels;

namespace SafeFile.Core.Tests;

public sealed class DecryptViewModelTests
{
    private static readonly Argon2Parameters FastKdf = new(16_384, 1, 1);

    [Theory]
    [InlineData("", false, false, false)]
    [InlineData("abc", true, false, false)]
    [InlineData("abcdefgh", false, true, false)]
    [InlineData("abcDEF123!", false, false, true)]
    public void PasswordStrength_HasOneLevelForEachPassword(
        string password, bool weak, bool medium, bool strong)
    {
        var viewModel = new EncryptViewModel(
            new StubFilePicker(), new RecordingErrorDialog(), new SettingsService(),
            NullLogger<FileEncryptor>.Instance)
        { Password = password };

        Assert.Equal(weak, viewModel.IsPasswordWeak);
        Assert.Equal(medium, viewModel.IsPasswordMedium);
        Assert.Equal(strong, viewModel.IsPasswordStrong);
    }

    [Fact]
    public void QueueItem_ShowsProgressOnlyOnceStarted()
    {
        var item = new DecryptQueueItem(
            "x.safe", "", "", 1, "1 B", DateTime.UtcNow, null, "", "", _ => { });
        var changed = new List<string?>();
        item.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        Assert.False(item.HasProgress);
        Assert.False(item.IsNameLocked);

        item.IsProcessing = true;
        Assert.True(item.HasProgress);
        Assert.Contains(nameof(item.HasProgress), changed);

        item.Progress = 1;
        item.IsProcessing = false;
        Assert.True(item.HasProgress);
    }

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
    public async Task VaultInParts_FolderWithoutTheFirstPart_IsAnInvalidRow()
    {
        using var temp = new TempDirectory();
        var (firstPart, _) = await CreateVaultInPartsAsync(temp.Path);
        File.Delete(firstPart);
        var errors = new RecordingErrorDialog();
        var viewModel = CreateViewModel(temp.Path, errors);

        await viewModel.AddDroppedSourcesAsync([temp.Path]);

        Assert.Empty(errors.Messages);
        var item = Assert.Single(viewModel.Items);
        Assert.Equal(firstPart, item.SourcePath);
        Assert.False(item.IsValid);
        Assert.Equal(2, item.PartCount);
        Assert.Contains(Path.GetFileName(firstPart), item.ErrorMessage);

        // Without the later parts there is nothing to report.
        viewModel.ClearItemsCommand.Execute(null);
        foreach (var part in VaultVolumes.ExistingParts(firstPart[..^4]))
            File.Delete(part);
        await viewModel.AddDroppedSourcesAsync([temp.Path]);
        Assert.Empty(viewModel.Items);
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
    public async Task FolderNames_ViewNames_ListsTheMapAndChangesNothing()
    {
        using var temp = new TempDirectory();
        Directory.CreateDirectory(Path.Combine(temp.Path, "album", "summer"));
        var errors = new RecordingErrorDialog();
        var viewModel = new FolderNamesViewModel(
            new StubFilePicker(), errors, new SettingsService(),
            new FolderNameProtectionService(
                new TextCryptoService(), NullLogger<FolderNameProtectionService>.Instance));
        await viewModel.SelectFolderAsync(temp.Path);
        viewModel.Password = viewModel.ConfirmPassword = PartsPassword;
        await viewModel.EncryptCommand.ExecuteAsync(null);
        string[] Tree() => Directory.GetFileSystemEntries(temp.Path, "*", SearchOption.AllDirectories)
            .Order(StringComparer.Ordinal).ToArray();
        var before = Tree();
        Assert.DoesNotContain(before, path => path.Contains("album"));

        await viewModel.ShowNameMapCommand.ExecuteAsync(null);

        Assert.Empty(errors.Messages);
        Assert.True(viewModel.IsNameMapVisible);
        Assert.Equal(["album", "album/summer"], viewModel.NameMapRows.Select(row => row.OriginalPath));
        Assert.All(viewModel.NameMapRows, row => Assert.True(
            Directory.Exists(Path.Combine(temp.Path, row.ProtectedPath))));
        Assert.Equal(before, Tree());

        // Search works from the original name and from the name on disk.
        var summer = viewModel.NameMapRows[1];
        viewModel.NameMapSearch = "SUMMER";
        Assert.Equal(summer, Assert.Single(viewModel.NameMapRows));
        viewModel.NameMapSearch = summer.ProtectedName;
        Assert.Equal(summer, Assert.Single(viewModel.NameMapRows));

        // Another password hides the names; a wrong one does not show them.
        viewModel.Password = "another-password";
        Assert.False(viewModel.IsNameMapVisible);
        Assert.Empty(viewModel.NameMapRows);
        await viewModel.ShowNameMapCommand.ExecuteAsync(null);
        Assert.False(viewModel.IsNameMapVisible);
        Assert.Single(errors.Messages);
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

        viewModel.SelectSources([source]);
        Assert.Equal(Text("PasswordRequired"), viewModel.ReadinessHint);

        viewModel.Password = new string('a', minimum - 1);
        Assert.False(viewModel.CanEncrypt);
        Assert.True(viewModel.HasReadinessHint);

        viewModel.Password = viewModel.ConfirmPassword = new string('a', minimum);
        Assert.True(viewModel.CanEncrypt);
        Assert.False(viewModel.HasReadinessHint);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Encrypt_SeveralFiles_OneVaultEachOrOneForAll(bool bundle)
    {
        using var temp = new TempDirectory();
        var files = new[] { "a.txt", "b.txt" }
            .Select(name => Path.Combine(temp.Path, name)).ToArray();
        foreach (var file in files)
            await File.WriteAllTextAsync(file, "content of " + Path.GetFileName(file));
        var errors = new RecordingErrorDialog();
        var viewModel = CreateEncryptViewModel(temp.Path, errors, out var output);

        viewModel.SelectSources(files);
        viewModel.BundleFiles = bundle;
        viewModel.BundleName = "my files";
        viewModel.Password = viewModel.ConfirmPassword = PartsPassword;
        await viewModel.EncryptCommand.ExecuteAsync(null);

        Assert.Empty(errors.Messages);
        Assert.Equal(
            bundle ? ["my files.safe"] : ["a.txt.safe", "b.txt.safe"],
            Directory.GetFiles(output).Select(Path.GetFileName).Order());
        if (!bundle)
            return;

        var restored = Path.Combine(temp.Path, "restored");
        await new FileEncryptor(consumerThreads: 2).DecryptFolderZipAsync(
            Path.Combine(output, "my files.safe"), restored,
            Encoding.UTF8.GetBytes(PartsPassword));
        foreach (var file in files)
            Assert.Equal(
                await File.ReadAllTextAsync(file),
                await File.ReadAllTextAsync(Path.Combine(restored, Path.GetFileName(file))));
    }

    [Fact]
    public void Encrypt_Bundle_NeedsAValidNameAndDifferentFileNames()
    {
        using var temp = new TempDirectory();
        var other = Directory.CreateDirectory(Path.Combine(temp.Path, "other")).FullName;
        string[] files =
        [
            Path.Combine(temp.Path, "a.txt"), Path.Combine(temp.Path, "b.txt"),
            Path.Combine(other, "A.txt")
        ];
        foreach (var file in files)
            File.WriteAllText(file, "content");
        var viewModel = CreateEncryptViewModel(temp.Path, new RecordingErrorDialog(), out _);
        viewModel.SelectSources(files[..2]);
        viewModel.Password = viewModel.ConfirmPassword = PartsPassword;
        viewModel.BundleFiles = true;
        Assert.Equal(Path.GetFileName(temp.Path), viewModel.BundleName);
        Assert.True(viewModel.CanEncrypt);

        foreach (var name in new[] { " ", "..", "a/b" })
        {
            viewModel.BundleName = name;
            Assert.False(viewModel.CanEncrypt);
            Assert.Equal(Text("BundleNameInvalid"), viewModel.ReadinessHint);

            // With encrypted names the box is hidden, so its text cannot block.
            viewModel.EncryptFileNames = true;
            Assert.False(viewModel.IsBundleNameEditable);
            Assert.True(viewModel.CanEncrypt);
            Assert.Contains(Path.GetFileName(temp.Path), viewModel.BundleFolderHint);
            viewModel.EncryptFileNames = false;
            Assert.True(viewModel.IsBundleNameEditable);
        }

        // The first file is the same as before; the added one repeats its name.
        viewModel.SelectSources(files);
        Assert.False(viewModel.CanEncrypt);
        viewModel.BundleFiles = false;
        Assert.True(viewModel.CanEncrypt);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Encrypt_SplitVault_WritesPartsWithinTheLimit(bool bundle)
    {
        using var temp = new TempDirectory();
        var large = Path.Combine(temp.Path, "large.bin");
        var small = Path.Combine(temp.Path, "small.txt");
        var content = RandomNumberGenerator.GetBytes(27 * 1_048_576);
        await File.WriteAllBytesAsync(large, content);
        await File.WriteAllTextAsync(small, "small");
        var errors = new RecordingErrorDialog();
        var viewModel = CreateEncryptViewModel(temp.Path, errors, out var output);

        viewModel.SelectSources(bundle ? [large, small] : [large]);
        viewModel.BundleFiles = bundle;
        viewModel.BundleName = "bundle";
        viewModel.SplitVault = true;
        viewModel.SelectedVolumeSize = viewModel.VolumeSizeOptions[0];
        viewModel.Password = viewModel.ConfirmPassword = PartsPassword;
        await viewModel.EncryptCommand.ExecuteAsync(null);

        Assert.Empty(errors.Messages);
        var name = bundle ? "bundle.safe" : "large.bin.safe";
        var parts = VaultVolumes.FindParts(Path.Combine(output, name + ".001"));
        Assert.Equal(2, parts.Count);
        Assert.Equal(2, Directory.GetFiles(output).Length);
        Assert.All(parts, part => Assert.True(
            new FileInfo(part).Length <= viewModel.SelectedVolumeSize.Bytes));

        // The app opens the vault it wrote.
        var decrypt = CreateViewModel(temp.Path, errors);
        await decrypt.AddDroppedSourcesAsync([parts[0]]);
        decrypt.Password = PartsPassword;
        await decrypt.DecryptCommand.ExecuteAsync(null);
        Assert.Empty(errors.Messages);
        var restored = Directory.GetFiles(
            decrypt.OutputPath, "large.bin", SearchOption.AllDirectories);
        Assert.Equal(content, await File.ReadAllBytesAsync(Assert.Single(restored)));
    }

    [Fact]
    public async Task Encrypt_FilesAndFolders_ShareOneVaultWithoutExcludedFolders()
    {
        using var temp = new TempDirectory();
        var photos = Path.Combine(temp.Path, "photos");
        foreach (var folder in new[] { "keep", "private" })
        {
            Directory.CreateDirectory(Path.Combine(photos, folder));
            await File.WriteAllTextAsync(Path.Combine(photos, folder, "a.txt"), folder);
        }
        var note = Path.Combine(temp.Path, "note.txt");
        await File.WriteAllTextAsync(note, "note");
        var errors = new RecordingErrorDialog();
        var viewModel = CreateEncryptViewModel(temp.Path, errors, out var output,
            new StubFilePicker { Folders = [Path.Combine(photos, "private")] });

        // A folder first, with an exclusion that must survive adding a file.
        viewModel.SelectSources([photos]);
        Assert.True(viewModel.IsFolderSource);
        viewModel.IsFolderModePerFile = true;
        await viewModel.BrowseExcludedFoldersCommand.ExecuteAsync(null);
        viewModel.AddSources([note]);

        Assert.True(viewModel.IsMixedSource);
        Assert.True(viewModel.IsBundle);
        Assert.False(viewModel.IsFolderSource);
        Assert.False(viewModel.CanChooseVaultPerFile);
        Assert.Single(viewModel.ExcludedFolders);
        Assert.Equal(Path.GetFileName(temp.Path), viewModel.BundleName);
        viewModel.BundleName = "trip";
        viewModel.Password = viewModel.ConfirmPassword = PartsPassword;
        await viewModel.EncryptCommand.ExecuteAsync(null);

        Assert.Empty(errors.Messages);
        var restored = Path.Combine(temp.Path, "restored");
        await new FileEncryptor(consumerThreads: 2).DecryptFolderZipAsync(
            Path.Combine(output, "trip.safe"), restored, Encoding.UTF8.GetBytes(PartsPassword));
        Assert.Equal(
            ["note.txt", Path.Combine("photos", "keep", "a.txt")],
            Directory.GetFiles(restored, "*", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(restored, path)).Order(StringComparer.Ordinal));

        // A new selection starts over.
        viewModel.SelectSources([note]);
        Assert.False(viewModel.HasFolderSources);
        Assert.Empty(viewModel.ExcludedFolders);
        Assert.False(viewModel.IsBundle);
    }

    [Theory]
    [InlineData(OutputFileNameMode.Md5)]
    [InlineData(OutputFileNameMode.Sha256)]
    [InlineData(OutputFileNameMode.Aes)]
    public async Task Encrypt_BundleWithEncryptedNames_HidesTheVaultName(OutputFileNameMode mode)
    {
        using var temp = new TempDirectory();
        var files = new[] { "a.txt", "b.txt" }.Select(name => Path.Combine(temp.Path, name)).ToArray();
        foreach (var file in files)
            await File.WriteAllTextAsync(file, Path.GetFileName(file));
        var errors = new RecordingErrorDialog();
        var viewModel = CreateEncryptViewModel(temp.Path, errors, out var output);
        viewModel.SelectSources(files);
        viewModel.BundleFiles = true;
        viewModel.BundleName = "secret";
        viewModel.EncryptFileNames = true;
        viewModel.SelectedOutputFileNameMode = mode;
        viewModel.Password = viewModel.ConfirmPassword = PartsPassword;
        await viewModel.EncryptCommand.ExecuteAsync(null);

        Assert.Empty(errors.Messages);
        var vault = Assert.Single(Directory.GetFiles(output));
        Assert.DoesNotContain("secret", Path.GetFileName(vault));

        var decrypt = CreateViewModel(temp.Path, errors);
        await decrypt.AddDroppedSourcesAsync([vault]);
        decrypt.Password = PartsPassword;
        await decrypt.DecryptCommand.ExecuteAsync(null);
        Assert.Empty(errors.Messages);
        Assert.Equal(2, Directory.GetFiles(Path.Combine(decrypt.OutputPath, "secret")).Length);
    }

    [Fact]
    public void Encrypt_FolderPerFile_CannotBeSplit()
    {
        using var temp = new TempDirectory();
        var viewModel = CreateEncryptViewModel(temp.Path, new RecordingErrorDialog(), out _);
        viewModel.SelectSourceFolder(temp.Path);
        viewModel.SplitVault = true;
        Assert.True(viewModel.CanSplitVault);
        Assert.Equal(2_000_000_000, viewModel.SelectedVolumeSize.Bytes);
        Assert.All(viewModel.VolumeSizeOptions, option => Assert.True(
            option.Bytes >= VaultVolumes.MinimumVolumeSize(16 * 1_048_576)));
        Assert.Contains(".001", viewModel.EstimatedOutputName);

        viewModel.IsFolderModePerFile = true;
        Assert.False(viewModel.CanSplitVault);
        Assert.DoesNotContain(".001", viewModel.EstimatedOutputName);
    }

    /// <summary>A view model that encrypts below <paramref name="root"/>, not into the user's folder.</summary>
    private static EncryptViewModel CreateEncryptViewModel(
        string root, IErrorDialogService errors, out string output, IFilePickerService? picker = null)
    {
        var viewModel = new EncryptViewModel(
            picker ?? new StubFilePicker(), errors, new SettingsService(),
            NullLogger<FileEncryptor>.Instance);
        output = Path.Combine(root, "encrypted");
        typeof(EncryptViewModel)
            .GetField("_settings", BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(viewModel, new AppSettings
            {
                DefaultOutputPath = output, MaxThreads = 2, DefaultChunkSizeMb = 1,
                Argon2MemorySizeKb = FastKdf.MemorySizeKb, Argon2Iterations = 1, Argon2Parallelism = 1
            });
        return viewModel;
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
