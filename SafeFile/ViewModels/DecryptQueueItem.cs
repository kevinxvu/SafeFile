using System;
using CommunityToolkit.Mvvm.ComponentModel;
using SafeFile.Services;
using CommunityToolkit.Mvvm.Input;
using SafeFile.Core.Format;

namespace SafeFile.ViewModels;

public enum QueueItemState { Neutral, Active, Success, Error }

public sealed partial class DecryptQueueItem : ObservableObject
{
    private readonly Action<DecryptQueueItem> _remove;

    public string SourcePath { get; }
    public string SourceRoot { get; }
    public string RelativeDirectory { get; }
    public string VaultName { get; }
    public long VaultSizeBytes { get; }
    public string VaultSizeText { get; }
    public DateTime LastModifiedUtc { get; }
    public VaultHeader? Header { get; }
    /// <summary>Number of parts of a vault in parts (<c>x.safe.001</c>, ...); 0 for a single file.</summary>
    public int PartCount { get; }
    public bool HasParts => PartCount > 0;
    public string PartsText { get; }
    /// <summary>True when a part of the vault was not found, so it cannot be decrypted.</summary>
    public bool IsMissingPart { get; }
    public bool IsValid => Header is not null && !IsMissingPart;

    [ObservableProperty] private int _sequenceNumber;
    [ObservableProperty] private string _originalFileName = L("NotVerified");
    [ObservableProperty] private string _status = L("Ready");
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsActive))]
    [NotifyPropertyChangedFor(nameof(IsSuccess))]
    [NotifyPropertyChangedFor(nameof(IsError))]
    [NotifyPropertyChangedFor(nameof(IsNameLocked))]
    private QueueItemState _state;
    [ObservableProperty] private string _errorMessage = "";
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress))]
    private double _progress;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNameLocked))]
    private bool _hasVerifiedMetadata;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasProgress))]
    private bool _isProcessing;
    [ObservableProperty] private bool _isLocked;

    /// <summary>True once decryption of this vault has started.</summary>
    public bool HasProgress => IsProcessing || Progress > 0;
    /// <summary>True while the original file name is unknown because no password opened it yet.</summary>
    public bool IsNameLocked => IsValid && !HasVerifiedMetadata && !IsError;
    public string ProgressText => $"{Progress:P0}";
    public bool IsActive => State == QueueItemState.Active;
    public bool IsSuccess => State == QueueItemState.Success;
    public bool IsError => State == QueueItemState.Error;
    public bool HasError => !string.IsNullOrWhiteSpace(ErrorMessage);
    public IRelayCommand RemoveCommand { get; }

    public DecryptQueueItem(
        string sourcePath,
        string sourceRoot,
        string relativeDirectory,
        long vaultSizeBytes,
        string vaultSizeText,
        DateTime lastModifiedUtc,
        VaultHeader? header,
        string initialStatus,
        string initialError,
        Action<DecryptQueueItem> remove,
        int partCount = 0,
        bool isMissingPart = false)
    {
        SourcePath = sourcePath;
        VaultName = System.IO.Path.GetFileName(
            System.IO.Path.TrimEndingDirectorySeparator(sourcePath));
        SourceRoot = sourceRoot;
        RelativeDirectory = relativeDirectory;
        VaultSizeBytes = vaultSizeBytes;
        VaultSizeText = vaultSizeText;
        LastModifiedUtc = lastModifiedUtc;
        Header = header;
        PartCount = partCount;
        PartsText = partCount > 0
            ? LocalizationService.Instance.Format("VaultPartCount", partCount)
            : "";
        IsMissingPart = isMissingPart;
        Status = initialStatus;
        ErrorMessage = initialError;
        OriginalFileName = IsValid ? L("NotVerified") : "—";
        State = IsValid ? QueueItemState.Neutral : QueueItemState.Error;
        _remove = remove;
        RemoveCommand = new RelayCommand(() => _remove(this));
    }

    partial void OnProgressChanged(double value) =>
        OnPropertyChanged(nameof(ProgressText));

    partial void OnErrorMessageChanged(string value) =>
        OnPropertyChanged(nameof(HasError));

    public void ResetAuthentication()
    {
        if (!IsValid)
            return;

        OriginalFileName = L("NotVerified");
        HasVerifiedMetadata = false;
        ErrorMessage = "";
        Progress = 0;
        Status = L("Ready");
        State = QueueItemState.Neutral;
    }

    private static string L(string key) => LocalizationService.Instance.Get(key);
}
