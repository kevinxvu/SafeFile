using System.Buffers;
using System.IO.Compression;

namespace SafeFile.Core.IO;

public sealed class StreamZipper
{
    public static async Task WriteZipStreamAsync(
        string folderPath,
        Stream destination,
        CancellationToken cancellationToken = default,
        Action<int>? bytesRead = null)
    {
        ArgumentNullException.ThrowIfNull(folderPath);
        ArgumentNullException.ThrowIfNull(destination);

        if (!Directory.Exists(folderPath))
            throw new DirectoryNotFoundException($"Folder not found: {folderPath}");

        await WriteZipStreamAsync(
            folderPath, destination, excludedFolders: null,
            cancellationToken, bytesRead).ConfigureAwait(false);
    }

    internal static async Task WriteZipStreamAsync(
        string folderPath,
        Stream destination,
        ExcludedFolderMatcher? excludedFolders,
        CancellationToken cancellationToken = default,
        Action<int>? bytesRead = null)
    {
        ArgumentNullException.ThrowIfNull(folderPath);
        ArgumentNullException.ThrowIfNull(destination);

        if (!Directory.Exists(folderPath))
            throw new DirectoryNotFoundException($"Folder not found: {folderPath}");

        var folderInfo = new DirectoryInfo(folderPath);
        using (var zipArchive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true))
        {
            await AddDirectoryToZipAsync(
                zipArchive, folderInfo, "", excludedFolders,
                bytesRead, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Writes several files and folders into one ZIP archive, each at its root
    /// under its own name. The names must be unique.
    /// </summary>
    internal static async Task WriteBundleZipStreamAsync(
        IReadOnlyList<ZipSource> sources,
        Stream destination,
        CancellationToken cancellationToken = default,
        Action<int>? bytesRead = null)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(destination);

        using var zipArchive = new ZipArchive(destination, ZipArchiveMode.Create, leaveOpen: true);
        foreach (var source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (source.Item is DirectoryInfo directory)
            {
                await AddDirectoryToZipAsync(
                    zipArchive, directory, directory.Name, source.ExcludedFolders,
                    bytesRead, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                var file = (FileInfo)source.Item;
                await AddFileToZipAsync(
                    zipArchive, file, file.Name, bytesRead, cancellationToken).ConfigureAwait(false);
            }
        }
    }

    internal static long GetInputSize(IReadOnlyList<ZipSource> sources)
    {
        long totalBytes = 0;
        foreach (var source in sources)
        {
            totalBytes = checked(totalBytes + (source.Item is DirectoryInfo directory
                ? GetDirectoryInputSize(directory, source.ExcludedFolders)
                : ((FileInfo)source.Item).Length));
        }

        return totalBytes;
    }

    public static long GetInputSize(string folderPath)
    {
        ArgumentNullException.ThrowIfNull(folderPath);
        if (!Directory.Exists(folderPath))
            throw new DirectoryNotFoundException($"Folder not found: {folderPath}");

        return GetDirectoryInputSize(new DirectoryInfo(folderPath), excludedFolders: null);
    }

    internal static long GetInputSize(
        string folderPath,
        ExcludedFolderMatcher excludedFolders)
    {
        ArgumentNullException.ThrowIfNull(folderPath);
        if (!Directory.Exists(folderPath))
            throw new DirectoryNotFoundException($"Folder not found: {folderPath}");
        return GetDirectoryInputSize(new DirectoryInfo(folderPath), excludedFolders);
    }

    private static async Task AddDirectoryToZipAsync(
        ZipArchive zipArchive,
        DirectoryInfo directory,
        string entryPrefix,
        ExcludedFolderMatcher? excludedFolders,
        Action<int>? bytesRead,
        CancellationToken cancellationToken)
    {
        var files = directory.GetFiles();
        foreach (var file in files)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsReparsePoint(file))
                continue;

            var entryName = string.IsNullOrEmpty(entryPrefix)
                ? file.Name
                : $"{entryPrefix}/{file.Name}";

            await AddFileToZipAsync(
                zipArchive, file, entryName, bytesRead, cancellationToken).ConfigureAwait(false);
        }

        var subDirectories = directory.GetDirectories();
        foreach (var subDir in subDirectories)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (IsReparsePoint(subDir) || excludedFolders?.IsExcluded(subDir) == true)
                continue;

            var newPrefix = string.IsNullOrEmpty(entryPrefix)
                ? subDir.Name
                : $"{entryPrefix}/{subDir.Name}";

            await AddDirectoryToZipAsync(
                zipArchive, subDir, newPrefix, excludedFolders,
                bytesRead, cancellationToken).ConfigureAwait(false);
        }
    }

    private static async Task AddFileToZipAsync(
        ZipArchive zipArchive,
        FileInfo file,
        string entryName,
        Action<int>? bytesRead,
        CancellationToken cancellationToken)
    {
        var entry = zipArchive.CreateEntry(entryName);
        using var stream = file.OpenRead();
        using var entryStream = entry.Open();
        var buffer = new byte[81_920];
        while (true)
        {
            var read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read == 0)
                break;

            await entryStream.WriteAsync(
                buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
            bytesRead?.Invoke(read);
        }
    }

    private static long GetDirectoryInputSize(
        DirectoryInfo directory,
        ExcludedFolderMatcher? excludedFolders)
    {
        long totalBytes = 0;

        foreach (var file in directory.GetFiles())
        {
            if (!IsReparsePoint(file))
                totalBytes = checked(totalBytes + file.Length);
        }

        foreach (var subDirectory in directory.GetDirectories())
        {
            if (!IsReparsePoint(subDirectory) &&
                excludedFolders?.IsExcluded(subDirectory) != true)
            {
                totalBytes = checked(totalBytes +
                    GetDirectoryInputSize(subDirectory, excludedFolders));
            }
        }

        return totalBytes;
    }

    private static bool IsReparsePoint(FileSystemInfo item) =>
        (item.Attributes & FileAttributes.ReparsePoint) != 0;

    public static async Task ExtractZipStreamAsync(
        Stream zipStream,
        string destinationPath,
        CancellationToken cancellationToken = default,
        Action<double>? progressCallback = null)
    {
        ArgumentNullException.ThrowIfNull(zipStream);
        ArgumentNullException.ThrowIfNull(destinationPath);

        if (!Directory.Exists(destinationPath))
            Directory.CreateDirectory(destinationPath);

        var destinationRoot = Path.GetFullPath(destinationPath);
        var rootWithSeparator = Path.TrimEndingDirectorySeparator(destinationRoot) + Path.DirectorySeparatorChar;
        using var zipArchive = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
        var totalBytes = zipArchive.Entries
            .Where(entry => !entry.FullName.EndsWith("/", StringComparison.Ordinal))
            .Sum(entry => entry.Length);
        long extractedBytes = 0;
        double lastReportedProgress = 0;

        foreach (var entry in zipArchive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var fullPath = Path.GetFullPath(Path.Combine(destinationRoot, entry.FullName));
            if (!fullPath.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Zip entry escapes the destination directory: {entry.FullName}");

            var dirPath = Path.GetDirectoryName(fullPath);

            if (!string.IsNullOrEmpty(dirPath) && !Directory.Exists(dirPath))
                Directory.CreateDirectory(dirPath);

            if (!entry.FullName.EndsWith("/"))
            {
                using (var entryStream = entry.Open())
                using (var fileStream = File.Create(fullPath))
                {
                    var buffer = ArrayPool<byte>.Shared.Rent(81_920);
                    try
                    {
                        int bytesRead;
                        while ((bytesRead = await entryStream.ReadAsync(
                                   buffer.AsMemory(0, buffer.Length),
                                   cancellationToken).ConfigureAwait(false)) > 0)
                        {
                            await fileStream.WriteAsync(
                                buffer.AsMemory(0, bytesRead),
                                cancellationToken).ConfigureAwait(false);
                            extractedBytes += bytesRead;
                            if (totalBytes > 0)
                            {
                                var progress = Math.Min(
                                    (double)extractedBytes / totalBytes,
                                    1);
                                if (progress - lastReportedProgress >= 0.001)
                                {
                                    progressCallback?.Invoke(progress);
                                    lastReportedProgress = progress;
                                }
                            }
                        }
                    }
                    finally
                    {
                        ArrayPool<byte>.Shared.Return(buffer);
                    }
                }
            }
        }

        progressCallback?.Invoke(1);
    }
}
