using SafeFile.Core.Format;
using SafeFile.Core.IO;

namespace SafeFile.Cli.Infrastructure;

internal sealed record ScannedVault(
    string Path,
    string RelativeDirectory,
    long Length,
    DateTime LastWriteTimeUtc,
    VaultHeader? Header,
    string? HeaderError)
{
    /// <summary>How many parts were found, for a vault in parts (<c>x.safe.001</c>).</summary>
    public int? Volumes { get; init; }

    /// <summary>The first part found missing, for a vault in parts that is not complete.</summary>
    public string? MissingVolume { get; init; }

    /// <summary>True when only later parts were found; <see cref="Path"/> then names the missing file.</summary>
    public bool IsFirstVolumeMissing => MissingVolume == Path;
}

/// <summary>
/// Finds .safe vaults the same way the desktop Decrypt page does: files are
/// taken as-is, folders are searched recursively and keep their relative layout.
/// </summary>
internal static class VaultScanner
{
    public static IReadOnlyList<ScannedVault> Scan(
        IReadOnlyList<string> inputs,
        IReadOnlyCollection<string> excluded,
        CancellationToken ct)
    {
        var vaults = new List<ScannedVault>();
        foreach (var input in inputs)
        {
            ct.ThrowIfCancellationRequested();
            if (Directory.Exists(input))
            {
                foreach (var file in EnumerateVaultFiles(new DirectoryInfo(input), excluded, ct))
                {
                    var directory = System.IO.Path.GetDirectoryName(file) ?? input;
                    var relative = System.IO.Path.GetRelativePath(input, directory);
                    vaults.Add(Read(file, relative == "." ? "" : relative));
                }
            }
            else if (VaultVolumes.TryParsePart(input, out _, out var number) && number > 1)
            {
                throw new CliException(
                    "invalid_argument",
                    $"Not the first part of a vault; give the part that ends in .001: {input}",
                    ExitCodes.InvalidUsage);
            }
            else if (IsVaultFileName(input) &&
                     !PathUtil.IsExcluded(input, excluded))
            {
                vaults.Add(Read(input, ""));
            }
            else
            {
                throw new CliException(
                    "invalid_argument",
                    $"Not a .safe vault or folder: {input}",
                    ExitCodes.InvalidUsage);
            }
        }
        return vaults;
    }

    private static IEnumerable<string> EnumerateVaultFiles(
        DirectoryInfo directory,
        IReadOnlyCollection<string> excluded,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        foreach (var file in directory.EnumerateFiles("*.safe*"))
        {
            if (IsVaultFileName(file.Name) &&
                (file.Attributes & FileAttributes.ReparsePoint) == 0 &&
                !PathUtil.IsExcluded(file.FullName, excluded))
                yield return file.FullName;
        }

        // Later parts without a .001 are reported as a vault that fails, not skipped.
        foreach (var firstPart in VaultVolumes.FindMissingFirstParts(directory.FullName))
        {
            if (!PathUtil.IsExcluded(firstPart, excluded))
                yield return firstPart;
        }

        foreach (var child in directory.EnumerateDirectories())
        {
            if ((child.Attributes & FileAttributes.ReparsePoint) != 0 ||
                PathUtil.IsExcluded(child.FullName, excluded))
                continue;
            foreach (var file in EnumerateVaultFiles(child, excluded, ct))
                yield return file;
        }
    }

    /// <summary>A vault file (<c>x.safe</c>) or the first part of a vault in parts (<c>x.safe.001</c>).</summary>
    private static bool IsVaultFileName(string path) =>
        string.Equals(System.IO.Path.GetExtension(path), ".safe", StringComparison.OrdinalIgnoreCase) ||
        VaultVolumes.IsFirstPart(path);

    private static ScannedVault Read(string path, string relativeDirectory)
    {
        VaultHeader? header = null;
        string? error = null;
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            header = VaultHeader.ReadFrom(stream);
        }
        catch (Exception ex)
        {
            error = ex.Message;
        }

        if (VaultVolumes.IsFirstPart(path))
        {
            var set = VaultVolumes.Inspect(path);
            return new ScannedVault(path, relativeDirectory, set.TotalLength, set.LastWriteTimeUtc, header, error)
            {
                Volumes = set.Parts.Count,
                MissingVolume = set.MissingPart
            };
        }

        var info = new FileInfo(path);
        return new ScannedVault(path, relativeDirectory, info.Length, info.LastWriteTimeUtc, header, error);
    }

    public static object DescribeHeader(VaultHeader header) => new
    {
        version = header.Version,
        mode = header.Mode.ToString().ToLowerInvariant(),
        nameMode = header.OutputFileNameMode.ToString().ToLowerInvariant(),
        chunkSizeBytes = header.ChunkSize,
        kdf = new
        {
            algorithm = "argon2id",
            memoryKb = header.KdfParameters.MemorySizeKb,
            iterations = header.KdfParameters.Iterations,
            parallelism = header.KdfParameters.Parallelism
        }
    };
}
