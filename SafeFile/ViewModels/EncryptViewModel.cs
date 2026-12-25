using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SafeFile.Core.Format;
using SafeFile.Core.IO;
using SafeFile.Core.Models;
using SafeFile.Core.Services;
using SafeFile.Models;
using SafeFile.Services;
using Serilog;

namespace SafeFile.ViewModels;

public sealed partial class EncryptViewModel : ViewModelBase
{
    private static readonly ILogger Logger =
        Log.ForContext<EncryptViewModel>();
    private readonly IFilePickerService _filePicker;
    private readonly IErrorDialogService _errorDialog;
    private readonly SettingsService _settingsService;
    private readonly Microsoft.Extensions.Logging.ILogger<FileEncryptor> _fileEncryptorLogger;
    private readonly TaskbarProgressTracker _taskbarProgress;
    private AppSettings _settings;
    private CancellationTokenSource? _activeCts;
    private CancellationTokenSource? _sourceInfoCts;
    private IReadOnlyList<string> _sourcePaths = [];
    private IReadOnlyList<string> _folderSources = [];

    public ObservableCollection<ExcludedFolderItem> ExcludedFolders { get; } = [];
    public bool HasExcludedFolders => ExcludedFolders.Count > 0;

    // ── Source ────────────────────────────────────────────────────
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EstimatedOutputName))]
    [NotifyPropertyChangedFor(nameof(IsFolderSource))]
    private bool _isFileSource = true;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EstimatedOutputName))]
    private string _sourcePath = "";

    [ObservableProperty] private bool _hasSourceInfo;
    [ObservableProperty] private string _sourceDisplayName = "";
    [ObservableProperty] private string _sourceTypeText = "";
    [ObservableProperty] private string _sourceSizeText = "";
    [ObservableProperty] private string _sourceFileCountText = "";

    public bool IsFolderSource => !IsFileSource;
    /// <summary>A folder is selected, alone or among other items.</summary>
    public bool HasFolderSources => _folderSources.Count > 0;

    /// <summary>Several items with a folder among them: they can only share one vault.</summary>
    public bool IsMixedSource => IsMultipleFileSource && HasFolderSources;
    public bool CanChooseVaultPerFile => IsMultipleFileSource && !HasFolderSources;

    /// <summary>Several files or folders are selected.</summary>
    public bool IsMultipleFileSource => IsFileSource && _sourcePaths.Count > 1;
    public string SourceFilesTooltip => IsMultipleFileSource
        ? FormatNumberedLines(
            _sourcePaths.Select(path => Path.GetFileName(path) ?? path))
        : Path.GetFileName(SourcePath.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar));
    public string SourcePathsTooltip => IsMultipleFileSource
        ? FormatNumberedLines(_sourcePaths)
        : SourcePath;

    partial void OnIsFileSourceChanged(bool value)
    {
        OnPropertyChanged(nameof(IsFolderSource));
        _sourcePaths = [];
        _folderSources = [];
        SourcePath = "";
    }

    partial void OnSourcePathChanged(string value)
    {
        if (!string.IsNullOrWhiteSpace(value) &&
            (_sourcePaths.Count == 0 || !_sourcePaths.Contains(value, PathComparer)))
            _sourcePaths = [value];
        if (string.IsNullOrWhiteSpace(value))
        {
            _sourcePaths = [];
            _folderSources = [];
        }
        OnPropertyChanged(nameof(SourceFilesTooltip));
        OnPropertyChanged(nameof(SourcePathsTooltip));
        NotifyOutputShape();
        _sourceInfoCts?.Cancel();
        _sourceInfoCts?.Dispose();
        _sourceInfoCts = new CancellationTokenSource();
        _ = RefreshSourceInfoAsync(value, _sourceInfoCts.Token);
    }

    private async Task RefreshSourceInfoAsync(
        string path,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            HasSourceInfo = false;
            SourceDisplayName = "";
            SourceTypeText = "";
            SourceSizeText = "";
            SourceFileCountText = "";
            return;
        }

        var selectedPaths = IsFileSource
            ? _sourcePaths.Where(item => File.Exists(item) || Directory.Exists(item)).ToArray()
            : [path];
        var normalizedPath = path.TrimEnd(
            Path.DirectorySeparatorChar,
            Path.AltDirectorySeparatorChar);
        var isFile = selectedPaths.Length > 0 && IsFileSource;
        var isFolder = Directory.Exists(path);
        if (!isFile && !isFolder)
        {
            HasSourceInfo = false;
            return;
        }

        HasSourceInfo = true;
        SourceDisplayName = selectedPaths.Length > 1
            ? F(IsMixedSource ? "ItemsSelected" : "FilesSelected", selectedPaths.Length)
            : Path.GetFileName(normalizedPath);
        SourceTypeText = L(IsMixedSource ? "SeveralItems" : selectedPaths.Length > 1 ? "Files" : isFile ? "File" : "Folder");
        SourceSizeText = L("CalculatingSourceInfo");
        SourceFileCountText = L("CalculatingSourceInfo");
        var excludedPaths = ExcludedFolders.Select(item => item.FullPath).ToArray();

        try
        {
            var result = await Task.Run(() =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                long size = 0;
                var fileCount = 0;
                foreach (var file in EnumerateSourceFiles(selectedPaths, excludedPaths))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    size += file.Length;
                    fileCount++;
                }

                return (Size: size, FileCount: fileCount);
            }, cancellationToken);

            if (SourcePath != path)
                return;

            SourceSizeText = FormatBytes(result.Size);
            SourceFileCountText = F("SourceFileCount", result.FileCount);
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (SourcePath == path)
            {
                SourceSizeText = L("SourceInfoUnavailable");
                SourceFileCountText = L("SourceInfoUnavailable");
            }
        }
    }

    // ── Password ──────────────────────────────────────────────────
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordStrength))]
    [NotifyPropertyChangedFor(nameof(PasswordStrengthLabel))]
    [NotifyPropertyChangedFor(nameof(IsPasswordWeak))]
    [NotifyPropertyChangedFor(nameof(IsPasswordMedium))]
    [NotifyPropertyChangedFor(nameof(IsPasswordStrong))]
    [NotifyPropertyChangedFor(nameof(PasswordChar))]
    private string _password = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfirmPasswordChar))]
    private string _confirmPassword = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(PasswordChar))]
    private bool _showPassword;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ConfirmPasswordChar))]
    private bool _showConfirmPassword;

    public char PasswordChar => ShowPassword ? '\0' : '•';
    public char ConfirmPasswordChar => ShowConfirmPassword ? '\0' : '•';
    public bool IsPasswordConfirmationRequired =>
        _settings.ConfirmPasswordToggle;

    public double PasswordStrength
    {
        get
        {
            if (string.IsNullOrEmpty(Password)) return 0;
            double score = 0;
            if (Password.Length >= 8) score += 25;
            if (Password.Length >= 12) score += 15;
            if (Password.Length >= 16) score += 10;
            if (Password.Any(char.IsUpper)) score += 15;
            if (Password.Any(char.IsLower)) score += 10;
            if (Password.Any(char.IsDigit)) score += 15;
            if (Password.Any(c => !char.IsLetterOrDigit(c))) score += 10;
            return Math.Min(score, 100);
        }
    }

    public bool IsPasswordWeak => PasswordStrength is > 0 and < 30;
    public bool IsPasswordMedium => PasswordStrength is >= 30 and < 60;
    public bool IsPasswordStrong => PasswordStrength >= 60;

    public string PasswordStrengthLabel =>
        PasswordStrength switch
        {
            0 => "",
            < 30 => L("Weak"),
            < 60 => L("Medium"),
            < 80 => L("Strong"),
            _ => L("VeryStrong")
        };

    // ── Encryption options ────────────────────────────────────────
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(EstimatedOutputName))]
    [NotifyPropertyChangedFor(nameof(IsBundleNameEditable))]
    [NotifyPropertyChangedFor(nameof(HasBundleFolderHint))]
    private bool _encryptFileNames;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsAesOutputFileNameMode))]
    [NotifyPropertyChangedFor(nameof(IsSha256OutputFileNameMode))]
    [NotifyPropertyChangedFor(nameof(IsMd5OutputFileNameMode))]
    [NotifyPropertyChangedFor(nameof(EstimatedOutputName))]
    private OutputFileNameMode _selectedOutputFileNameMode = OutputFileNameMode.Md5;

    public bool IsAesOutputFileNameMode
    {
        get => SelectedOutputFileNameMode == OutputFileNameMode.Aes;
        set
        {
            if (value)
                SelectedOutputFileNameMode = OutputFileNameMode.Aes;
        }
    }

    public bool IsSha256OutputFileNameMode
    {
        get => SelectedOutputFileNameMode == OutputFileNameMode.Sha256;
        set
        {
            if (value)
                SelectedOutputFileNameMode = OutputFileNameMode.Sha256;
        }
    }

    public bool IsMd5OutputFileNameMode
    {
        get => SelectedOutputFileNameMode == OutputFileNameMode.Md5;
        set
        {
            if (value)
                SelectedOutputFileNameMode = OutputFileNameMode.Md5;
        }
    }

    private OutputFileNameMode EffectiveOutputFileNameMode =>
        EncryptFileNames
            ? SelectedOutputFileNameMode
            : OutputFileNameMode.None;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsFolderModePerFile))]
    [NotifyPropertyChangedFor(nameof(CanSplitVault))]
    [NotifyPropertyChangedFor(nameof(EstimatedOutputName))]
    private bool _isFolderModeZip = true;

    [ObservableProperty]
    private bool _overwriteExisting;

    // ── Several files in one vault ────────────────────────────────
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsOneVaultPerFile))]
    private bool _bundleFiles;

    [ObservableProperty] private string _bundleName = "";

    public bool IsOneVaultPerFile
    {
        get => !BundleFiles;
        set => BundleFiles = !value;
    }

    /// <summary>The selected files go into one vault, instead of one vault each.</summary>
    public bool IsBundle => IsMultipleFileSource && (BundleFiles || HasFolderSources);

    /// <summary>With encrypted names, the chosen method names the vault, not the user.</summary>
    public bool IsBundleNameEditable => IsBundle && !EncryptFileNames;
    public bool HasBundleFolderHint => IsBundle && EncryptFileNames;
    public string BundleFolderHint => F("BundleFolderHint", EffectiveBundleName);

    /// <summary>
    /// The name stored in the vault, which becomes the decrypted folder. A hidden
    /// name that is not valid must not block encryption, so the default replaces it.
    /// </summary>
    private string EffectiveBundleName =>
        EncryptFileNames && !IsValidBundleName(BundleName.Trim()) && _sourcePaths.Count > 0
            ? DefaultBundleName(_sourcePaths[0])
            : BundleName.Trim();

    private static bool IsValidBundleName(string name) =>
        name is not ("" or "." or "..") &&
        name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    partial void OnEncryptFileNamesChanged(bool value) => NotifyOutputShape();

    partial void OnBundleFilesChanged(bool value) => NotifyOutputShape();
    partial void OnBundleNameChanged(string value) => NotifyOutputShape();

    // ── Vault in parts ────────────────────────────────────────────
    public sealed record VolumeSizeOption(string Label, long Bytes)
    {
        public override string ToString() => Label;
    }

    // Decimal units: the parts then also fit where 1 GB means 1,000,000,000 bytes.
    public IReadOnlyList<VolumeSizeOption> VolumeSizeOptions { get; } =
    [
        new("25 MB", 25_000_000),
        new("100 MB", 100_000_000),
        new("700 MB (CD)", 700_000_000),
        new("1 GB", 1_000_000_000),
        new("2 GB", 2_000_000_000),
        new("4 GB (FAT32)", 4_000_000_000)
    ];

    private VolumeSizeOption DefaultVolumeSize =>
        VolumeSizeOptions.Single(option => option.Bytes == 2_000_000_000);

    [ObservableProperty] private bool _splitVault;
    [ObservableProperty] private VolumeSizeOption _selectedVolumeSize;

    /// <summary>One vault per file of a folder cannot be written in parts.</summary>
    public bool CanSplitVault => IsFileSource || IsFolderModeZip;

    private long? EffectiveVolumeSizeBytes =>
        SplitVault && CanSplitVault ? SelectedVolumeSize.Bytes : null;

    partial void OnSplitVaultChanged(bool value) => NotifyOutputShape();

    private void NotifyOutputShape()
    {
        OnPropertyChanged(nameof(IsBundleNameEditable));
        OnPropertyChanged(nameof(HasBundleFolderHint));
        OnPropertyChanged(nameof(BundleFolderHint));
        OnPropertyChanged(nameof(IsMultipleFileSource));
        OnPropertyChanged(nameof(HasFolderSources));
        OnPropertyChanged(nameof(IsMixedSource));
        OnPropertyChanged(nameof(CanChooseVaultPerFile));
        OnPropertyChanged(nameof(IsBundle));
        OnPropertyChanged(nameof(CanSplitVault));
        OnPropertyChanged(nameof(EstimatedOutputName));
        NotifyReadiness();
    }

    public bool IsFolderModePerFile
    {
        get => !IsFolderModeZip;
        set => IsFolderModeZip = !value;
    }

    // ── Output preview ────────────────────────────────────────────
    public string EstimatedOutputName
    {
        get
        {
            if (string.IsNullOrEmpty(SourcePath)) return "";

            if (IsMultipleFileSource && !IsBundle)
                return F("MultipleFilesOutput", _sourcePaths.Count);

            var sourceName = IsBundle
                ? BundleName.Trim()
                : Path.GetFileName(
                    SourcePath.TrimEnd(Path.DirectorySeparatorChar));

            if (IsFolderSource && !IsFolderModeZip)
            {
                var folderName = sourceName + "_encrypted";
                return EncryptFileNames
                    ? F("EncryptedFileNamesSuffix", folderName)
                    : folderName;
            }

            var vaultName = EncryptFileNames
                ? SelectedOutputFileNameMode switch
                {
                    OutputFileNameMode.Sha256 => L("Sha256FileNamePlaceholder"),
                    OutputFileNameMode.Md5 => L("Md5FileNamePlaceholder"),
                    _ => IsFileSource
                        ? L("EncryptedFileNamePlaceholder")
                        : L("EncryptedFolderNamePlaceholder")
                }
                : sourceName + ".safe";
            return EffectiveVolumeSizeBytes is null
                ? vaultName
                : vaultName + ".001, .002, …";
        }
    }

    // ── Operation state ───────────────────────────────────────────
    [ObservableProperty]
    private bool _isEncrypting;

    [ObservableProperty] private bool _isStatusBarVisible;
    [ObservableProperty] private string _statusAction = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusDetails))]
    private string _statusCurrentFile = "";

    [ObservableProperty]
    private string _statusCurrentFilePath = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusProgressPercent))]
    private double _statusProgress;

    public int StatusProgressPercent => StatusProgress >= 1
        ? 100
        : (int)Math.Floor(Math.Clamp(StatusProgress, 0, 1) * 100);

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusDetails))]
    private string _statusBytes = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusDetails))]
    [NotifyPropertyChangedFor(nameof(StatusTiming))]
    private string _statusSpeed = "";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusTiming))]
    private string _statusEta = "";

    public string StatusDetails => StatusBytes;

    public string StatusTiming => string.Join(
        " \u2022 ",
        new[] { StatusSpeed, StatusEta }
            .Where(s => !string.IsNullOrEmpty(s)));

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusMessage))]
    private string _statusMessage = "";

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);
    [ObservableProperty] private bool _hasError;

    public bool CanEncrypt => !IsEncrypting && MissingInput.Length == 0;

    /// <summary>What is still missing before the main action can run; empty when ready.</summary>
    public string ReadinessHint
    {
        get
        {
            return IsEncrypting ? "" : MissingInput;
        }
    }
    public bool HasReadinessHint => ReadinessHint.Length > 0;
    public bool IsStatusProgressVisible => IsEncrypting || StatusProgress > 0;

    private string MissingInput
    {
        get
        {
            if (string.IsNullOrWhiteSpace(SourcePath))
                return L("SourceRequired");
            if (IsBundle)
            {
                if (!IsValidBundleName(EffectiveBundleName))
                    return L("BundleNameInvalid");
                if (DuplicateFileName is { } duplicate)
                    return F("BundleDuplicateName", duplicate);
            }
            if (string.IsNullOrEmpty(Password))
                return L("PasswordRequired");
            // Core counts the UTF-8 bytes of the password.
            if (Encoding.UTF8.GetByteCount(Password) < _settings.MinPasswordLength)
                return F("PasswordTooShort", _settings.MinPasswordLength);
            if (IsPasswordConfirmationRequired && Password != ConfirmPassword)
                return L("PasswordsDoNotMatch");
            return "";
        }
    }

    /// <summary>
    /// A name shared by two selected files, which cannot sit in one vault. Core
    /// compares the names without case.
    /// </summary>
    private string? DuplicateFileName => _sourcePaths
        .GroupBy(path => Path.GetFileName(path), StringComparer.OrdinalIgnoreCase)
        .FirstOrDefault(group => group.Count() > 1)?.Key;

    private void NotifyReadiness()
    {
        OnPropertyChanged(nameof(CanEncrypt));
        OnPropertyChanged(nameof(ReadinessHint));
        OnPropertyChanged(nameof(HasReadinessHint));
        OnPropertyChanged(nameof(IsStatusProgressVisible));
    }

    partial void OnPasswordChanged(string value) => NotifyReadiness();
    partial void OnConfirmPasswordChanged(string value) => NotifyReadiness();

    // ── Commands ──────────────────────────────────────────────────
    public IAsyncRelayCommand BrowseSourceCommand { get; }
    public IAsyncRelayCommand BrowseSourceFolderCommand { get; }
    public IAsyncRelayCommand AddFilesCommand { get; }
    public IAsyncRelayCommand AddFoldersCommand { get; }
    public IAsyncRelayCommand BrowseExcludedFoldersCommand { get; }
    public IRelayCommand ClearExcludedFoldersCommand { get; }
    public IAsyncRelayCommand EncryptCommand { get; }
    public IRelayCommand ResetCommand { get; }
    public IRelayCommand OpenOutputFolderCommand { get; }
    public IRelayCommand CloseStatusCommand { get; }
    public IRelayCommand TogglePasswordVisibilityCommand { get; }
    public IRelayCommand ToggleConfirmPasswordVisibilityCommand { get; }

    public EncryptViewModel(
        IFilePickerService filePicker,
        IErrorDialogService errorDialog,
        SettingsService settingsService,
        Microsoft.Extensions.Logging.ILogger<FileEncryptor> fileEncryptorLogger,
        ITaskbarProgressService? taskbarProgress = null)
    {
        _filePicker = filePicker;
        _errorDialog = errorDialog;
        _settingsService = settingsService;
        _fileEncryptorLogger = fileEncryptorLogger;
        _taskbarProgress = new TaskbarProgressTracker(
            taskbarProgress ?? NullTaskbarProgressService.Instance,
            Logger);
        _settings = _settingsService.Load();
        _encryptFileNames = false;
        _selectedVolumeSize = DefaultVolumeSize;

        BrowseSourceCommand = new AsyncRelayCommand(BrowseFileAsync);
        BrowseSourceFolderCommand = new AsyncRelayCommand(BrowseFolderAsync);
        AddFilesCommand = new AsyncRelayCommand(async () =>
            AddSources(await _filePicker.PickFilesAsync(L("SelectSourceFiles"))));
        AddFoldersCommand = new AsyncRelayCommand(async () =>
            AddSources(await _filePicker.PickFoldersAsync(L("SelectSourceFolder"))));
        BrowseExcludedFoldersCommand = new AsyncRelayCommand(BrowseExcludedFoldersAsync);
        ClearExcludedFoldersCommand = new RelayCommand(ClearExcludedFolders);
        EncryptCommand = new AsyncRelayCommand(EncryptAsync);
        ResetCommand = new RelayCommand(Reset);
        OpenOutputFolderCommand = new RelayCommand(OpenOutputFolder);
        CloseStatusCommand = new RelayCommand(CloseOrCancelStatus);
        TogglePasswordVisibilityCommand = new RelayCommand(
            () => ShowPassword = !ShowPassword);
        ToggleConfirmPasswordVisibilityCommand = new RelayCommand(
            () => ShowConfirmPassword = !ShowConfirmPassword);
    }

    partial void OnIsEncryptingChanged(bool value)
    {
        if (value)
            _taskbarProgress.Begin();
        else
            _taskbarProgress.End();
        NotifyReadiness();
    }

    partial void OnStatusProgressChanged(double value)
    {
        _taskbarProgress.Report(value);
        OnPropertyChanged(nameof(IsStatusProgressVisible));
    }

    public void RefreshSettings()
    {
        if (IsEncrypting)
            return;

        _settings = _settingsService.Load();
        OnPropertyChanged(nameof(IsPasswordConfirmationRequired));
        NotifyReadiness();
    }

    private async Task BrowseFileAsync()
    {
        var paths = await _filePicker.PickFilesAsync(L("SelectSourceFiles"));

        if (paths.Count > 0)
            SelectSources(paths);
    }

    /// <summary>Replaces the selection with these files and folders.</summary>
    public void SelectSources(IEnumerable<string> paths)
    {
        var items = ExistingItems(paths);
        if (items.Length == 0)
            return;
        if (items.Length == 1 && Directory.Exists(items[0]))
        {
            SelectSourceFolder(items[0]);
            return;
        }

        ClearExcludedFolders();
        BundleName = "";
        SetSourceItems(items);
    }

    /// <summary>Adds files and folders to the selection; excluded folders and the vault name stay.</summary>
    public void AddSources(IEnumerable<string> paths)
    {
        if (_sourcePaths.Count == 0)
        {
            SelectSources(paths);
            return;
        }

        var items = ExistingItems(_sourcePaths.Concat(paths));
        if (items.Length > _sourcePaths.Count)
            SetSourceItems(items);
    }

    private static string[] ExistingItems(IEnumerable<string> paths) => paths
        .Where(path => File.Exists(path) || Directory.Exists(path))
        .Select(Path.TrimEndingDirectorySeparator)
        .Distinct(PathComparer)
        .ToArray();

    private void SetSourceItems(string[] items)
    {
        IsFileSource = true;
        _sourcePaths = items;
        _folderSources = items.Where(Directory.Exists).ToArray();
        if (string.IsNullOrWhiteSpace(BundleName))
            BundleName = DefaultBundleName(items[0]);
        if (SourcePath == items[0])
            OnSourcePathChanged(items[0]); // The other items may still differ.
        else
            SourcePath = items[0];
    }

    /// <summary>The name of the folder that holds the item, when it has one.</summary>
    private static string DefaultBundleName(string file)
    {
        var folder = Path.GetFileName(Path.GetDirectoryName(file));
        return string.IsNullOrWhiteSpace(folder) ? "SafeFile" : folder;
    }

    public void SelectSourceFolder(string path)
    {
        if (!Directory.Exists(path))
            return;

        ClearExcludedFolders();
        IsFileSource = false;
        BundleName = "";
        _sourcePaths = [path];
        _folderSources = [path];
        SourcePath = path;
        OnPropertyChanged(nameof(HasFolderSources));
        OnPropertyChanged(nameof(SourceFilesTooltip));
        OnPropertyChanged(nameof(SourcePathsTooltip));
    }

    private async Task BrowseFolderAsync()
    {
        var path = await _filePicker.PickFolderAsync(L("SelectSourceFolder"));

        if (path is not null)
        {
            SelectSourceFolder(path);
        }
    }

    private async Task BrowseExcludedFoldersAsync()
    {
        if (!HasFolderSources)
            return;
        var paths = await _filePicker.PickFoldersAsync(L("SelectExcludedFolders"));
        if (paths.Count == 0)
            return;
        try
        {
            var merged = ExcludedFolderPathValidator.MergeAndValidate(
                paths, _folderSources, ExcludedFolders.Select(item => item.FullPath));
            ReplaceExcludedFolders(merged);
        }
        catch (Exception ex)
        {
            var message = ex is ExcludedFolderValidationException validation
                ? L(validation.ResourceKey)
                : ex.Message;
            await _errorDialog.ShowErrorAsync(message, L("CannotAddExcludedFolders"));
        }
    }

    private void RemoveExcludedFolder(ExcludedFolderItem item)
    {
        if (IsEncrypting || !ExcludedFolders.Remove(item))
            return;
        RefreshExcludedState();
    }

    private void ClearExcludedFolders()
    {
        if (ExcludedFolders.Count == 0)
            return;
        ExcludedFolders.Clear();
        RefreshExcludedState();
    }

    private void ReplaceExcludedFolders(IEnumerable<string> paths)
    {
        ExcludedFolders.Clear();
        foreach (var path in paths)
            ExcludedFolders.Add(new ExcludedFolderItem(path, RemoveExcludedFolder));
        RefreshExcludedState();
    }

    private void RefreshExcludedState()
    {
        OnPropertyChanged(nameof(HasExcludedFolders));
        _sourceInfoCts?.Cancel();
        _sourceInfoCts?.Dispose();
        _sourceInfoCts = new CancellationTokenSource();
        _ = RefreshSourceInfoAsync(SourcePath, _sourceInfoCts.Token);
    }

    private async Task EncryptAsync()
    {
        if (IsEncrypting)
            return;

        if (MissingInput is { Length: > 0 } missing)
        {
            await ShowSubmitErrorAsync(missing);
            return;
        }

        var isBundle = IsBundle;
        var isBatch = IsMultipleFileSource && !isBundle;
        var bundleName = EffectiveBundleName;
        var volumeSizeBytes = EffectiveVolumeSizeBytes;
        HasError = false;
        StatusMessage = "";
        Logger.Information(
            "Encryption started for {SourceCount} source(s) using {SourceType} mode {FolderMode}",
            IsFileSource ? _sourcePaths.Count : 1,
            IsFileSource ? "File" : "Folder",
            isBundle ? "Bundle" : IsFileSource ? "File" : IsFolderModeZip ? "Zip" : "PerFile");
        IsEncrypting = true;
        IsStatusBarVisible = true;

        var cts = new CancellationTokenSource();
        _activeCts = cts;
        StatusAction = L("Encrypting");
        StatusCurrentFile = isBatch
            ? F("FilesSelected", _sourcePaths.Count)
            : isBundle
                ? bundleName + ".safe"
                : Path.GetFileName(SourcePath.TrimEnd(Path.DirectorySeparatorChar));
        StatusCurrentFilePath = isBatch || isBundle
            ? FormatNumberedLines(_sourcePaths)
            : SourcePath;
        StatusProgress = 0;
        StatusBytes = "";
        StatusSpeed = "";
        StatusEta = "";

        var sourceMetrics = await Task.Run(() =>
        {
            var size = TryGetSourceSize();
            var fileCount = !IsFileSource && !IsFolderModeZip
                ? TryGetSourceFileCount()
                : 0;
            return (Size: size, FileCount: fileCount);
        });
        long? sourceSize = sourceMetrics.Size;
        long completedBatchBytes = 0;
        long currentBatchFileBytes = 0;
        var perFileTotal = sourceMetrics.FileCount;
        var succeededFileCount = 0;
        var failedFileCount = 0;
        var collisionFileCount = 0;
        var otherFailedFileCount = 0;
        var etaEstimator = new TransferMetricsEstimator();
        var transferredPerFileBytes = 0L;
        var resolvedPerFileBytes = 0L;
        var completedPerFilePaths = new HashSet<string>(PathComparer);
        var perFileProgressByPath = new Dictionary<string, double>(PathComparer);

        if (sourceSize is > 0)
            StatusEta = L("CalculatingEta");

        var progress = new Progress<double>(p =>
        {
            if (perFileTotal > 0)
                return;

            var overallProgress = isBatch && sourceSize is > 0
                ? Math.Clamp((completedBatchBytes + currentBatchFileBytes * p) /
                    (double)sourceSize.Value, 0, 1)
                : p;
            StatusProgress = overallProgress;
            if (sourceSize is > 0)
            {
                var bytesProcessed = (long)(sourceSize.Value * overallProgress);
                var estimate = etaEstimator.Update(
                    bytesProcessed,
                    sourceSize.Value,
                    bytesProcessed);
                StatusBytes = isBatch
                    ? F(
                        "BatchSummary",
                        succeededFileCount,
                        failedFileCount,
                        Math.Max(
                            0,
                            _sourcePaths.Count - succeededFileCount - failedFileCount))
                    : FormatBytes(bytesProcessed) + " / " + FormatBytes(sourceSize.Value);
                StatusSpeed = estimate.BytesPerSecond is > 0
                    ? FormatSpeed(estimate.BytesPerSecond.Value)
                    : "";
                StatusEta = (isBundle || !IsFileSource && IsFolderModeZip) &&
                            overallProgress >= 0.99 && overallProgress < 1
                    ? L("FinalizingEncryption")
                    : estimate.RemainingSeconds is { } remaining
                        ? F("EstimatedTimeRemaining", FormatEta(remaining))
                        : L("CalculatingEta");
            }
        });

        var perFileProgress = new Progress<PerFileProgress>(p =>
        {
            switch (p.Result)
            {
                case PerFileResult.Succeeded:
                    succeededFileCount++;
                    break;
                case PerFileResult.DestinationExists:
                    collisionFileCount++;
                    failedFileCount++;
                    break;
                case PerFileResult.Failed:
                    otherFailedFileCount++;
                    failedFileCount++;
                    break;
            }

            StatusCurrentFile = Path.GetFileName(p.SourceFilePath);
            StatusCurrentFilePath = p.SourceFilePath;
            var completed = succeededFileCount + failedFileCount;
            StatusProgress = perFileTotal > 0
                ? Math.Clamp(
                    (completed + (p.Result == PerFileResult.InProgress ? p.Progress : 0)) /
                    perFileTotal,
                    0,
                    1)
                : p.Progress;
            StatusBytes = F(
                "BatchSummary",
                succeededFileCount,
                failedFileCount,
                Math.Max(0, perFileTotal - completed));

            if (sourceSize is > 0)
            {
                var fileSize = TryGetFileSize(p.SourceFilePath);
                var observedProgress = Math.Clamp(p.Progress, 0, 1);
                if (p.Result == PerFileResult.InProgress)
                    perFileProgressByPath[p.SourceFilePath] = Math.Max(
                        perFileProgressByPath.GetValueOrDefault(p.SourceFilePath),
                        observedProgress);

                var lastObservedProgress = perFileProgressByPath.GetValueOrDefault(
                    p.SourceFilePath);
                if (p.Result != PerFileResult.InProgress &&
                    completedPerFilePaths.Add(p.SourceFilePath))
                {
                    resolvedPerFileBytes += fileSize;
                    transferredPerFileBytes += p.Result == PerFileResult.Succeeded
                        ? fileSize
                        : (long)(fileSize * lastObservedProgress);
                }

                var currentTransferredBytes = p.Result == PerFileResult.InProgress
                    ? (long)(fileSize * lastObservedProgress)
                    : 0;
                var estimate = etaEstimator.Update(
                    transferredPerFileBytes + currentTransferredBytes,
                    sourceSize.Value,
                    resolvedPerFileBytes + currentTransferredBytes,
                    includeSample: p.Result != PerFileResult.DestinationExists);
                StatusSpeed = estimate.BytesPerSecond is > 0
                    ? FormatSpeed(estimate.BytesPerSecond.Value)
                    : "";
                StatusEta = estimate.RemainingSeconds is { } remaining
                    ? F("EstimatedTimeRemaining", FormatEta(remaining))
                    : L("CalculatingEta");
            }
        });

        byte[]? passwordBytes = null;
        try
        {
            passwordBytes = Encoding.UTF8.GetBytes(Password);
            var encryptor = new FileEncryptor(
                consumerThreads: _settings.MaxThreads,
                progress: progress,
                settings: _settings,
                perFileProgress: perFileProgress,
                logger: _fileEncryptorLogger)
            {
                VolumeSizeBytes = volumeSizeBytes
            };

            var chunkSizeBytes = _settings.GetChunkSizeBytes();
            var kdfParams = _settings.GetKdfParameters();
            var outputDirectory = Path.GetFullPath(_settings.DefaultOutputPath);
            Directory.CreateDirectory(outputDirectory);

            string actualOutputPath;
            if (isBundle)
            {
                actualOutputPath = await encryptor.EncryptBundleZipAsync(
                    _sourcePaths, bundleName,
                    Path.Combine(outputDirectory, bundleName + ".safe"),
                    passwordBytes, chunkSizeBytes, kdfParams,
                    outputFileNameMode: EffectiveOutputFileNameMode,
                    cancellationToken: cts.Token,
                    overwriteExisting: OverwriteExisting,
                    excludedFolderPaths: ExcludedFolders.Select(item => item.FullPath).ToArray());
            }
            else if (IsFileSource)
            {
                var failures = new List<string>();
                actualOutputPath = outputDirectory;
                foreach (var sourceFile in _sourcePaths)
                {
                    cts.Token.ThrowIfCancellationRequested();
                    StatusCurrentFile = Path.GetFileName(sourceFile);
                    StatusCurrentFilePath = sourceFile;
                    currentBatchFileBytes = new FileInfo(sourceFile).Length;
                    var destPath = Path.Combine(outputDirectory, Path.GetFileName(sourceFile) + ".safe");
                    try
                    {
                        actualOutputPath = await encryptor.EncryptFileAsync(
                            sourceFile, destPath, passwordBytes,
                            chunkSizeBytes, kdfParams,
                            outputFileNameMode: EffectiveOutputFileNameMode,
                            cancellationToken: cts.Token,
                            overwriteExisting: OverwriteExisting);
                        succeededFileCount++;
                        Logger.Information("Encrypted batch source {SourcePath} to {OutputPath}", sourceFile, actualOutputPath);
                    }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) when (isBatch)
                    {
                        failedFileCount++;
                        failures.Add($"{Path.GetFileName(sourceFile)}: {ex.Message}");
                        Logger.Error(ex, "Failed to encrypt batch source {SourcePath}", sourceFile);
                    }
                    finally
                    {
                        completedBatchBytes += currentBatchFileBytes;
                        currentBatchFileBytes = 0;
                    }
                }

                if (failures.Count > 0)
                    throw new IOException(string.Join(Environment.NewLine, failures));
            }
            else if (IsFolderModeZip)
            {
                var src = SourcePath.TrimEnd(Path.DirectorySeparatorChar);
                var destPath = Path.Combine(
                    outputDirectory,
                    Path.GetFileName(src) + ".safe");
                actualOutputPath = await encryptor.EncryptFolderZipAsync(
                    SourcePath, destPath, passwordBytes,
                    chunkSizeBytes, kdfParams,
                    outputFileNameMode: EffectiveOutputFileNameMode,
                    cancellationToken: cts.Token,
                    overwriteExisting: OverwriteExisting,
                    excludedFolderPaths: ExcludedFolders.Select(item => item.FullPath).ToArray());
            }
            else
            {
                var src = SourcePath.TrimEnd(Path.DirectorySeparatorChar);
                var destFolder = Path.Combine(
                    outputDirectory,
                    Path.GetFileName(src) + "_encrypted");
                await encryptor.EncryptFolderPerFileAsync(
                    SourcePath, destFolder, passwordBytes,
                    chunkSizeBytes, kdfParams,
                    outputFileNameMode: EffectiveOutputFileNameMode,
                    cancellationToken: cts.Token,
                    overwriteExisting: OverwriteExisting,
                    excludedFolderPaths: ExcludedFolders.Select(item => item.FullPath).ToArray());
                actualOutputPath = destFolder;
            }

            StatusProgress = 1.0;
            StatusAction = L("EncryptionCompleted");
            StatusCurrentFile = isBatch
                ? F("FilesEncrypted", _sourcePaths.Count)
                : Path.GetFileName(actualOutputPath);
            StatusCurrentFilePath = isBatch
                ? outputDirectory
                : actualOutputPath;
            StatusEta = "";
            if (isBatch || perFileTotal > 0)
            {
                StatusBytes = F(
                    "SuccessFailureSummary",
                    succeededFileCount,
                    failedFileCount);
                StatusSpeed = "";
            }
            StatusMessage = isBatch
                ? F("MultipleEncryptionSucceeded", _sourcePaths.Count)
                : volumeSizeBytes is null
                    ? F("EncryptionSucceeded", Path.GetFileName(actualOutputPath))
                    : F("EncryptionSucceededInParts",
                        Path.GetFileName(actualOutputPath),
                        VaultVolumes.FindParts(actualOutputPath).Count);
            HasError = false;
            Logger.Information(
                "Encryption completed successfully: {OutputPath}",
                actualOutputPath);
        }
        catch (OperationCanceledException)
        {
            StatusAction = L("EncryptionCancelled");
            StatusEta = "";
            StatusMessage = L("OperationCancelled");
            HasError = false;
            Logger.Warning("Encryption cancelled for {SourcePath}", SourcePath);
        }
        catch (InvalidOperationException ex)
        {
            StatusAction = L("EncryptionFailed");
            StatusEta = "";
            Logger.Error(
                ex,
                "Encryption failed for {SourcePath}",
                SourcePath);
            await ShowSubmitErrorAsync(
                F("CorruptData", ex.Message),
                L("EncryptionFailed"));
        }
        catch (Exception ex)
        {
            StatusAction = succeededFileCount > 0 && failedFileCount > 0
                ? L("EncryptionCompletedWithErrors")
                : L("EncryptionFailed");
            StatusEta = "";
            if (isBatch || perFileTotal > 0)
            {
                StatusBytes = F(
                    "SuccessFailureSummary",
                    succeededFileCount,
                    failedFileCount);
                StatusSpeed = "";
            }
            Logger.Error(
                ex,
                "Encryption failed for {SourcePath}",
                SourcePath);
            if (perFileTotal > 0 && failedFileCount > 0)
            {
                var summaries = new List<string>();
                if (collisionFileCount > 0)
                    summaries.Add(F("PerFileCollisionFailures", collisionFileCount));
                if (otherFailedFileCount > 0)
                    summaries.Add(F("PerFileOtherFailures", otherFailedFileCount));
                await ShowSubmitErrorAsync(
                    string.Join(Environment.NewLine, summaries),
                    L("EncryptionCompletedWithErrors"));
            }
            else
            {
                await ShowSubmitErrorAsync(ex.Message, L("EncryptionFailed"));
            }
        }
        finally
        {
            if (passwordBytes is not null)
                CryptographicOperations.ZeroMemory(passwordBytes);
            IsEncrypting = false;
            _activeCts?.Dispose();
            _activeCts = null;
        }
    }

    private async Task ShowSubmitErrorAsync(
        string message,
        string? title = null)
    {
        StatusMessage = "";
        HasError = false;
        await _errorDialog.ShowErrorAsync(message, title ?? L("CannotEncrypt"));
    }

    private void CloseOrCancelStatus()
    {
        if (IsEncrypting)
        {
            StatusAction = L("CancellationRequested");
            StatusMessage = L("CancellationRequested");
            _activeCts?.Cancel();
            return;
        }

        IsStatusBarVisible = false;
    }

    private void Reset()
    {
        SourcePath = "";
        _sourcePaths = [];
        ClearExcludedFolders();
        Password = "";
        ConfirmPassword = "";
        StatusMessage = "";
        HasError = false;
        IsFileSource = true;
        EncryptFileNames = false;
        SelectedOutputFileNameMode = OutputFileNameMode.Md5;
        OverwriteExisting = false;
        IsFolderModeZip = true;
        BundleFiles = false;
        BundleName = "";
        SplitVault = false;
        SelectedVolumeSize = DefaultVolumeSize;
    }

    private void OpenOutputFolder()
    {
        if (string.IsNullOrWhiteSpace(_settings.DefaultOutputPath))
            return;

        try
        {
            Directory.CreateDirectory(_settings.DefaultOutputPath);
            _filePicker.OpenFolder(_settings.DefaultOutputPath);
            Logger.Debug(
                "Opened encrypted output directory {OutputDirectory}",
                _settings.DefaultOutputPath);
        }
        catch (Exception ex)
        {
            Logger.Error(ex, "Failed to open encrypted output directory");
            StatusMessage = $"{L("CannotOpenOutput")}: {ex.Message}";
            HasError = true;
        }
    }

    private long? TryGetSourceSize()
    {
        try
        {
            if (File.Exists(SourcePath) || Directory.Exists(SourcePath))
                return EnumerateSourceFiles(
                        _sourcePaths,
                        ExcludedFolders.Select(item => item.FullPath).ToArray())
                    .Sum(file => file.Length);
        }
        catch { }
        return null;
    }

    private int TryGetSourceFileCount()
    {
        try
        {
            return Directory.Exists(SourcePath)
                ? EnumerateRegularFiles(
                    new DirectoryInfo(SourcePath),
                    ExcludedFolders.Select(item => item.FullPath).ToArray()).Count()
                : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static long TryGetFileSize(string path)
    {
        try
        {
            return File.Exists(path) ? new FileInfo(path).Length : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static IEnumerable<FileInfo> EnumerateSourceFiles(
        IEnumerable<string> sources,
        IReadOnlyCollection<string> excludedFolderPaths) =>
        sources.SelectMany(path => Directory.Exists(path)
            ? EnumerateRegularFiles(new DirectoryInfo(path), excludedFolderPaths)
            : [new FileInfo(path)]);

    private static IEnumerable<FileInfo> EnumerateRegularFiles(
        DirectoryInfo directory,
        IReadOnlyCollection<string>? excludedFolderPaths = null)
    {
        foreach (var file in directory.EnumerateFiles())
        {
            if ((file.Attributes & FileAttributes.ReparsePoint) == 0)
                yield return file;
        }

        foreach (var subdirectory in directory.EnumerateDirectories())
        {
            if ((subdirectory.Attributes & FileAttributes.ReparsePoint) != 0)
                continue;
            if (excludedFolderPaths?.Any(path =>
                    ExcludedFolderPathValidator.IsSameOrDescendant(
                        path, subdirectory.FullName)) == true)
                continue;

            foreach (var file in EnumerateRegularFiles(
                         subdirectory, excludedFolderPaths))
                yield return file;
        }
    }

    internal static string FormatBytes(long bytes) =>
        bytes switch
        {
            >= 1_073_741_824 => $"{bytes / 1_073_741_824.0:F1} GB",
            >= 1_048_576     => $"{bytes / 1_048_576.0:F1} MB",
            >= 1_024         => $"{bytes / 1_024.0:F1} KB",
            _                => $"{bytes} B"
        };

    private static string FormatSpeed(double bytesPerSecond) =>
        bytesPerSecond switch
        {
            >= 1_000_000 => $"{bytesPerSecond / 1_000_000:F0} MB/s",
            >= 1_000 => $"{bytesPerSecond / 1_000:F0} KB/s",
            _ => $"{bytesPerSecond:F0} B/s"
        };

    private static string FormatEta(double seconds)
    {
        if (seconds < 0) return "";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.TotalHours >= 1
            ? $"{(int)ts.TotalHours:D2}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{ts.Minutes:D2}:{ts.Seconds:D2}";
    }

    private static string L(string key) => LocalizationService.Instance.Get(key);
    private static string F(string key, params object?[] args) =>
        LocalizationService.Instance.Format(key, args);

    private static string FormatNumberedLines(IEnumerable<string> values) =>
        string.Join(
            Environment.NewLine,
            values.Select((value, index) => $"{index + 1}. {value}"));

    private static StringComparer PathComparer => OperatingSystem.IsWindows()
        ? StringComparer.OrdinalIgnoreCase
        : StringComparer.Ordinal;
}
