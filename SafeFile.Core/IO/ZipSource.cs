namespace SafeFile.Core.IO;

/// <summary>One file or folder of a bundle, with the folders to leave out of it.</summary>
internal sealed record ZipSource(FileSystemInfo Item, ExcludedFolderMatcher? ExcludedFolders);
