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
using SafeFile.Core.Models;
using SafeFile.Core.Services;
using SafeFile.Models;
using SafeFile.Services;
using Serilog;

namespace SafeFile.ViewModels;

/// <summary>One folder of the manifest: its original path, and the name it has while protected.</summary>
public sealed record FolderNameMapRow(string OriginalPath, string ProtectedName, string ProtectedPath);

public sealed partial class FolderNamesViewModel : ViewModelBase
{
    private static readonly Serilog.ILogger Logger = Log.ForContext<FolderNamesViewModel>();
    private readonly IFilePickerService _picker;
    private readonly IErrorDialogService _errors;
    private readonly SettingsService _settingsService;
    private readonly FolderNameProtectionService _service;
    private readonly TaskbarProgressTracker _taskbarProgress;
    private AppSettings _settings;
    private FolderNameSession? _session;
    private CancellationTokenSource? _operationCts;

    public ObservableCollection<ExcludedFolderItem> ExcludedFolders { get; } = [];
    public bool HasExcludedFolders => ExcludedFolders.Count > 0;

    [ObservableProperty] private string _rootPath = "";
    [ObservableProperty] private bool _hasFolder;
    [ObservableProperty] private bool _hasManifest;
    [ObservableProperty] private bool _isManifestVerified;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _password = "";
    [ObservableProperty] private string _confirmPassword = "";
    [ObservableProperty] private bool _showPassword;
    [ObservableProperty] private bool _showConfirmPassword;
    [ObservableProperty] private FolderNameProtectionMode _selectedMode = FolderNameProtectionMode.Md5;
    [ObservableProperty] private int _totalFolders;
    [ObservableProperty] private int _protectedFolders;
    [ObservableProperty] private int _clearFolders;
    [ObservableProperty] private int _newFolders;
    [ObservableProperty] private int _conflictingFolders;
    [ObservableProperty] private string _manifestStatus = "";
    [ObservableProperty] private string _statusMessage = "";
    [ObservableProperty] private bool _isStatusBarVisible;
    [ObservableProperty] private string _statusAction = "";
    [ObservableProperty] private string _statusCurrentFolder = "";
    [ObservableProperty] private string _statusCurrentPath = "";
    [ObservableProperty] private string _statusDetails = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(StatusProgressPercent))]
    private double _statusProgress;

    public int StatusProgressPercent => StatusProgress >= 1
        ? 100
        : (int)Math.Floor(Math.Clamp(StatusProgress, 0, 1) * 100);

    // ── Read-only list of the names in the manifest ───────────────
    private IReadOnlyList<FolderNameMapRow> _nameMap = [];
    [ObservableProperty] private bool _isNameMapVisible;
    [ObservableProperty] private string _nameMapSearch = "";
    public IReadOnlyList<FolderNameMapRow> NameMapRows { get; private set; } = [];
    public bool HasNoNameMapRows => NameMapRows.Count == 0;
    public string NameMapCount => F("FolderNameMapCount", NameMapRows.Count, _nameMap.Count);

    public string RootName => string.IsNullOrWhiteSpace(RootPath) ? "" : Path.GetFileName(RootPath.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
    public char PasswordChar => ShowPassword ? '\0' : '•';
    public char ConfirmPasswordChar => ShowConfirmPassword ? '\0' : '•';
    public bool IsPasswordConfirmationRequired => _settings.ConfirmPasswordToggle && !HasManifest;
    public bool IsModeLocked => HasManifest;
    public bool IsAesMode { get => SelectedMode == FolderNameProtectionMode.Aes; set { if (value && !IsModeLocked) SelectedMode = FolderNameProtectionMode.Aes; } }
    public bool IsShaMode { get => SelectedMode == FolderNameProtectionMode.Sha256; set { if (value && !IsModeLocked) SelectedMode = FolderNameProtectionMode.Sha256; } }
    public bool IsMd5Mode { get => SelectedMode == FolderNameProtectionMode.Md5; set { if (value && !IsModeLocked) SelectedMode = FolderNameProtectionMode.Md5; } }
    public bool HasConflicts => ConflictingFolders > 0;
    public bool IsStatusProgressVisible => IsBusy || StatusProgress > 0;
    public bool CanEncrypt => HasFolder && !IsBusy && ConflictingFolders == 0 && (!HasManifest || IsManifestVerified);
    public bool CanDecrypt => HasFolder && HasManifest && IsManifestVerified && !IsBusy &&
                              ConflictingFolders == 0 && !HasExcludedFolders;
    public bool CanCheckManifest => HasManifest && HasFolder && !IsBusy && !string.IsNullOrEmpty(Password);

    public IAsyncRelayCommand BrowseCommand { get; }
    public IAsyncRelayCommand RefreshCommand { get; }
    public IAsyncRelayCommand CheckManifestCommand { get; }
    public IAsyncRelayCommand ShowNameMapCommand { get; }
    public IRelayCommand HideNameMapCommand { get; }
    public IAsyncRelayCommand BrowseExcludedFoldersCommand { get; }
    public IRelayCommand ClearExcludedFoldersCommand { get; }
    public IAsyncRelayCommand EncryptCommand { get; }
    public IAsyncRelayCommand DecryptCommand { get; }
    public IRelayCommand ResetCommand { get; }
    public IRelayCommand OpenFolderCommand { get; }
    public IRelayCommand TogglePasswordVisibilityCommand { get; }
    public IRelayCommand ToggleConfirmPasswordVisibilityCommand { get; }
    public IRelayCommand CloseStatusCommand { get; }

    public FolderNamesViewModel(IFilePickerService picker, IErrorDialogService errors,
        SettingsService settingsService, FolderNameProtectionService service,
        ITaskbarProgressService? taskbarProgress = null)
    {
        _picker = picker; _errors = errors; _settingsService = settingsService; _service = service;
        _taskbarProgress = new TaskbarProgressTracker(
            taskbarProgress ?? NullTaskbarProgressService.Instance,
            Logger);
        _settings = settingsService.Load();
        BrowseCommand = new AsyncRelayCommand(BrowseAsync);
        RefreshCommand = new AsyncRelayCommand(RefreshAsync);
        CheckManifestCommand = new AsyncRelayCommand(CheckManifestAsync);
        ShowNameMapCommand = new AsyncRelayCommand(ShowNameMapAsync);
        HideNameMapCommand = new RelayCommand(ClearNameMap);
        BrowseExcludedFoldersCommand = new AsyncRelayCommand(BrowseExcludedFoldersAsync);
        ClearExcludedFoldersCommand = new RelayCommand(ClearExcludedFolders);
        EncryptCommand = new AsyncRelayCommand(() => RunAsync(true));
        DecryptCommand = new AsyncRelayCommand(() => RunAsync(false));
        ResetCommand = new RelayCommand(Reset);
        OpenFolderCommand = new RelayCommand(OpenFolder);
        TogglePasswordVisibilityCommand = new RelayCommand(() => ShowPassword = !ShowPassword);
        ToggleConfirmPasswordVisibilityCommand = new RelayCommand(() => ShowConfirmPassword = !ShowConfirmPassword);
        CloseStatusCommand = new RelayCommand(() => { if (IsBusy) _operationCts?.Cancel(); else IsStatusBarVisible = false; });
        ManifestStatus = L("FolderManifestNone");
    }

    partial void OnRootPathChanged(string value) => NotifyState();
    partial void OnShowPasswordChanged(bool value) => OnPropertyChanged(nameof(PasswordChar));
    partial void OnShowConfirmPasswordChanged(bool value) => OnPropertyChanged(nameof(ConfirmPasswordChar));
    partial void OnSelectedModeChanged(FolderNameProtectionMode value) { OnPropertyChanged(nameof(IsAesMode)); OnPropertyChanged(nameof(IsShaMode)); OnPropertyChanged(nameof(IsMd5Mode)); }
    partial void OnNameMapSearchChanged(string value) => FilterNameMap();
    partial void OnPasswordChanged(string value)
    {
        ClearNameMap();
        if (HasManifest && IsManifestVerified) { IsManifestVerified = false; _session = null; ManifestStatus = L("FolderManifestDetected"); }
        NotifyState();
    }
    partial void OnHasManifestChanged(bool value) { OnPropertyChanged(nameof(IsModeLocked)); OnPropertyChanged(nameof(IsPasswordConfirmationRequired)); NotifyState(); }
    partial void OnIsManifestVerifiedChanged(bool value) => NotifyState();
    partial void OnIsBusyChanged(bool value)
    {
        if (value)
            _taskbarProgress.Begin();
        else
            _taskbarProgress.End();

        NotifyState();
    }
    partial void OnStatusProgressChanged(double value)
    {
        _taskbarProgress.Report(value);
        OnPropertyChanged(nameof(IsStatusProgressVisible));
    }
    partial void OnConflictingFoldersChanged(int value) => NotifyState();

    public void RefreshSettings() { if (!IsBusy) { _settings = _settingsService.Load(); OnPropertyChanged(nameof(IsPasswordConfirmationRequired)); } }

    private async Task BrowseAsync()
    {
        var path = await _picker.PickFolderAsync(L("SelectFolderNameRoot"));
        if (path is not null) await SelectFolderAsync(path);
    }

    private async Task BrowseExcludedFoldersAsync()
    {
        if (!HasFolder || !Directory.Exists(RootPath))
            return;
        var paths = await _picker.PickFoldersAsync(L("SelectExcludedFolders"));
        if (paths.Count == 0)
            return;
        try
        {
            var merged = ExcludedFolderPathValidator.MergeAndValidate(
                paths, [RootPath], ExcludedFolders.Select(item => item.FullPath));
            ReplaceExcludedFolders(merged);
            await RefreshAfterExcludedChangeAsync();
        }
        catch (Exception ex)
        {
            var message = ex is ExcludedFolderValidationException validation
                ? L(validation.ResourceKey)
                : ex.Message;
            await _errors.ShowErrorAsync(message, L("CannotAddExcludedFolders"));
        }
    }

    private void RemoveExcludedFolder(ExcludedFolderItem item)
    {
        if (IsBusy || !ExcludedFolders.Remove(item))
            return;
        NotifyExcludedState();
        _ = RefreshAfterExcludedChangeAsync();
    }

    private void ClearExcludedFolders()
    {
        if (IsBusy || ExcludedFolders.Count == 0)
            return;
        ExcludedFolders.Clear();
        NotifyExcludedState();
        if (HasFolder)
            _ = RefreshAfterExcludedChangeAsync();
    }

    private void ReplaceExcludedFolders(IEnumerable<string> paths)
    {
        ExcludedFolders.Clear();
        foreach (var path in paths)
            ExcludedFolders.Add(new ExcludedFolderItem(path, RemoveExcludedFolder));
        NotifyExcludedState();
    }

    private void NotifyExcludedState()
    {
        OnPropertyChanged(nameof(HasExcludedFolders));
        NotifyState();
    }

    private async Task RefreshAfterExcludedChangeAsync()
    {
        IsManifestVerified = false;
        _session = null;
        await RefreshAsync();
    }

    public async Task SelectFolderAsync(string path)
    {
        if (!Directory.Exists(path) || IsBusy) return;
        ExcludedFolders.Clear();
        NotifyExcludedState();
        RootPath = Path.GetFullPath(path);
        Password = ConfirmPassword = "";
        _session = null;
        await RefreshAsync();
    }

    private async Task RefreshAsync()
    {
        ClearNameMap();
        if (!Directory.Exists(RootPath)) return;
        try
        {
            var scan = await _service.ScanAsync(
                RootPath,
                excludedFolderPaths: ExcludedFolders.Select(item => item.FullPath).ToArray());
            HasFolder = true; HasManifest = scan.HasManifest; TotalFolders = scan.PhysicalFolderCount;
            if (!HasManifest) SelectedMode = FolderNameProtectionMode.Md5;
            ProtectedFolders = ClearFolders = NewFolders = ConflictingFolders = 0;
            IsManifestVerified = false; _session = null;
            ManifestStatus = HasManifest ? L("FolderManifestDetected") : L("FolderManifestNone");
        }
        catch (Exception ex) { await _errors.ShowErrorAsync(ex.Message, L("FolderNamesCannotProcess")); }
        NotifyState();
    }

    private async Task CheckManifestAsync()
    {
        if (!CanCheckManifest) return;
        byte[]? bytes = null;
        try
        {
            bytes = Encoding.UTF8.GetBytes(Password);
            _session = await _service.VerifyManifestAsync(
                RootPath,
                bytes,
                excludedFolderPaths: ExcludedFolders.Select(item => item.FullPath).ToArray());
            IsManifestVerified = true; SelectedMode = _session.Mode;
            ApplySession(_session); ManifestStatus = L("FolderManifestVerified");
        }
        catch (Exception ex) { IsManifestVerified = false; _session = null; await _errors.ShowErrorAsync(ex.Message, L("FolderManifestInvalid")); }
        finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>Lists the names in the manifest. Nothing on disk changes.</summary>
    private async Task ShowNameMapAsync()
    {
        if (!CanCheckManifest) return;
        var (root, password) = (RootPath, Password);
        byte[]? bytes = null;
        try
        {
            bytes = Encoding.UTF8.GetBytes(password);
            var content = await _service.ReadManifestAsync(root, bytes);
            // The folder or the password may have changed while the key was derived.
            if (IsBusy || root != RootPath || password != Password) return;
            _nameMap = content.Directories
                .Select(entry => new FolderNameMapRow(
                    BelowRoot(entry.OriginalPath),
                    Path.GetFileName(entry.ProtectedPath),
                    BelowRoot(entry.ProtectedPath)))
                .OrderBy(row => row.OriginalPath, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            FilterNameMap();
            IsNameMapVisible = true;
        }
        catch (Exception ex) { await _errors.ShowErrorAsync(ex.Message, L("FolderNameMapCannotRead")); }
        finally { if (bytes is not null) CryptographicOperations.ZeroMemory(bytes); }
    }

    /// <summary>Manifest paths start with the name of the selected folder, which is not renamed.</summary>
    private static string BelowRoot(string manifestPath) =>
        manifestPath[(manifestPath.IndexOf('/') + 1)..];

    private void FilterNameMap()
    {
        var search = NameMapSearch.Trim();
        NameMapRows = search.Length == 0
            ? _nameMap
            : _nameMap.Where(row =>
                row.OriginalPath.Contains(search, StringComparison.CurrentCultureIgnoreCase) ||
                row.ProtectedPath.Contains(search, StringComparison.OrdinalIgnoreCase)).ToArray();
        OnPropertyChanged(nameof(NameMapRows));
        OnPropertyChanged(nameof(HasNoNameMapRows));
        OnPropertyChanged(nameof(NameMapCount));
    }

    private void ClearNameMap()
    {
        IsNameMapVisible = false;
        _nameMap = [];
        NameMapSearch = "";
        FilterNameMap();
    }

    private async Task RunAsync(bool encrypt)
    {
        if (!encrypt && HasExcludedFolders) { await _errors.ShowErrorAsync(L("FolderNamesClearExclusionsBeforeDecrypt")); return; }
        if (string.IsNullOrEmpty(Password)) { await _errors.ShowErrorAsync(L("PasswordRequired")); return; }
        if (encrypt && !HasManifest && Password.Length < _settings.MinPasswordLength) { await _errors.ShowErrorAsync(F("PasswordTooShort", _settings.MinPasswordLength)); return; }
        if (encrypt && IsPasswordConfirmationRequired && Password != ConfirmPassword) { await _errors.ShowErrorAsync(L("PasswordsDoNotMatch")); return; }
        if (HasManifest && !IsManifestVerified) { await _errors.ShowErrorAsync(L("FolderNamesManifestRequired")); return; }
        byte[]? bytes = null;
        try
        {
            IsBusy = true; IsStatusBarVisible = true; StatusProgress = 0;
            StatusAction = L(encrypt ? "FolderNamesEncrypting" : "FolderNamesDecrypting");
            _operationCts = new CancellationTokenSource();
            bytes = Encoding.UTF8.GetBytes(Password);
            var session = _session ?? await _service.CreateSessionAsync(
                RootPath,
                SelectedMode,
                _operationCts.Token,
                ExcludedFolders.Select(item => item.FullPath).ToArray());
            ApplySession(session);
            Logger.Information("Folder-name {Operation} started using {Mode} for {FolderCount} folders",
                encrypt ? "encryption" : "decryption", session.Mode,
                encrypt ? session.ClearCount : session.ProtectedCount);
            var progress = new Progress<FolderNameProgress>(p => { StatusCurrentPath = p.CurrentPath; StatusCurrentFolder = Path.GetFileName(p.CurrentPath); StatusDetails = $"{p.Completed:N0} / {p.Total:N0}"; StatusProgress = p.Total == 0 ? 1 : (double)p.Completed / p.Total; });
            if (encrypt) await _service.EncryptAsync(session, bytes, progress, _operationCts.Token);
            else await _service.DecryptAsync(session, bytes, progress, _operationCts.Token);
            StatusMessage = L(encrypt ? "FolderNamesEncrypted" : "FolderNamesDecrypted");
        }
        catch (OperationCanceledException) { Logger.Information("Folder-name operation cancelled; state remains resumable"); StatusAction = L("FolderNamesCancelled"); StatusMessage = L("FolderNamesCancelled"); }
        catch (Exception ex) { Logger.Error(ex, "Folder-name operation failed"); await _errors.ShowErrorAsync(ex.Message, L("FolderNamesCannotProcess")); }
        finally
        {
            if (bytes is not null) CryptographicOperations.ZeroMemory(bytes);
            _operationCts?.Dispose(); _operationCts = null; IsBusy = false;
            await RefreshAfterOperationAsync();
        }
    }

    private async Task RefreshAfterOperationAsync()
    {
        var password = Password;
        await RefreshAsync();
        if (!HasManifest || string.IsNullOrEmpty(password))
            return;

        byte[]? bytes = null;
        try
        {
            bytes = Encoding.UTF8.GetBytes(password);
            _session = await _service.VerifyManifestAsync(
                RootPath,
                bytes,
                excludedFolderPaths: ExcludedFolders.Select(item => item.FullPath).ToArray());
            IsManifestVerified = true;
            SelectedMode = _session.Mode;
            ApplySession(_session);
            ManifestStatus = L("FolderManifestVerified");
        }
        catch (Exception ex)
        {
            IsManifestVerified = false;
            _session = null;
            Logger.Error(ex, "Failed to refresh folder-name manifest after operation");
            await _errors.ShowErrorAsync(ex.Message, L("FolderManifestInvalid"));
        }
        finally
        {
            if (bytes is not null)
                CryptographicOperations.ZeroMemory(bytes);
        }
    }

    private void ApplySession(FolderNameSession s)
    { TotalFolders = s.TotalCount; ProtectedFolders = s.ProtectedCount; ClearFolders = s.ClearCount; NewFolders = s.NewCount; ConflictingFolders = s.ConflictCount; }

    private void Reset() { if (IsBusy) return; ClearNameMap(); RootPath = Password = ConfirmPassword = ""; HasFolder = HasManifest = IsManifestVerified = false; SelectedMode = FolderNameProtectionMode.Md5; ExcludedFolders.Clear(); NotifyExcludedState(); _session = null; TotalFolders = ProtectedFolders = ClearFolders = NewFolders = ConflictingFolders = 0; ManifestStatus = L("FolderManifestNone"); StatusMessage = ""; }
    private void OpenFolder()
    {
        if (!Directory.Exists(RootPath)) return;
        try { _picker.OpenFolder(RootPath); Logger.Debug("Opened selected folder"); }
        catch (Exception ex) { Logger.Error(ex, "Failed to open selected folder"); StatusMessage = $"{L("CannotOpenOutput")}: {ex.Message}"; }
    }
    private void NotifyState() { OnPropertyChanged(nameof(HasConflicts)); OnPropertyChanged(nameof(IsStatusProgressVisible)); OnPropertyChanged(nameof(RootName)); OnPropertyChanged(nameof(CanEncrypt)); OnPropertyChanged(nameof(CanDecrypt)); OnPropertyChanged(nameof(CanCheckManifest)); }
    private static string L(string key) => LocalizationService.Instance.Get(key);
    private static string F(string key, params object?[] args) => LocalizationService.Instance.Format(key, args);
}
