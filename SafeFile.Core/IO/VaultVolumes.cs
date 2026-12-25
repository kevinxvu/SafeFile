using System.Globalization;
using SafeFile.Core.Crypto;

namespace SafeFile.Core.IO;

/// <summary>
/// A vault written in several parts: <c>name.safe.001</c>, <c>name.safe.002</c>, ...
/// The parts are the bytes of an ordinary vault cut in pieces, so joining them
/// in order gives a valid <c>name.safe</c>. Parts end only between chunk records,
/// so a missing part loses exactly the chunks it held.
/// </summary>
public static class VaultVolumes
{
    /// <summary>
    /// Room in a part, besides one data chunk, for the header, the filename chunk
    /// and the framing of a chunk record.
    /// </summary>
    public const int Overhead = 65_536;

    /// <summary>Bytes a chunk record adds to its ciphertext: sizes, nonce, tag and flag.</summary>
    public const int RecordOverhead = 4 + AesGcmEngine.NonceSize + 4 + AesGcmEngine.TagSize + 1;

    /// <summary>The smallest part size allowed with a given chunk size.</summary>
    public static long MinimumVolumeSize(int chunkSizeBytes) => (long)chunkSizeBytes + Overhead;

    public static void ValidateVolumeSize(long volumeSizeBytes, int chunkSizeBytes)
    {
        var minimum = MinimumVolumeSize(chunkSizeBytes);
        if (volumeSizeBytes < minimum)
            throw new ArgumentOutOfRangeException(
                nameof(volumeSizeBytes),
                $"The volume size must be at least {minimum} bytes (the chunk size plus {Overhead}).");
    }

    /// <summary>The path of part <paramref name="number"/> (from 1) of the vault at <paramref name="vaultPath"/>.</summary>
    public static string PartPath(string vaultPath, int number)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(number, 1);
        return vaultPath + "." + number.ToString("D3", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// True when <paramref name="path"/> names a part, such as <c>x.safe.002</c>;
    /// gives the path of the vault (<c>x.safe</c>) and the part number.
    /// </summary>
    public static bool TryParsePart(string path, out string vaultPath, out int number)
    {
        vaultPath = "";
        number = 0;
        var dot = path.LastIndexOf('.');
        if (dot < 0)
            return false;
        var digits = path[(dot + 1)..];
        var stem = path[..dot];
        if (digits.Length < 3 || !digits.All(char.IsAsciiDigit) ||
            !stem.EndsWith(".safe", StringComparison.OrdinalIgnoreCase) ||
            Path.GetFileName(stem).Length <= ".safe".Length ||
            !int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var parsed) ||
            parsed < 1 ||
            digits != parsed.ToString("D3", CultureInfo.InvariantCulture))
        {
            return false;
        }

        vaultPath = stem;
        number = parsed;
        return true;
    }

    /// <summary>True for <c>x.safe.001</c>.</summary>
    public static bool IsFirstPart(string path) => TryParsePart(path, out _, out var number) && number == 1;

    /// <summary>
    /// The parts that follow each other from <c>.001</c>, stopping at the first
    /// one missing. The first part must exist.
    /// </summary>
    public static IReadOnlyList<string> FindParts(string firstPartPath)
    {
        if (!TryParsePart(firstPartPath, out var vaultPath, out var number) || number != 1)
            throw new ArgumentException("Not the first part of a vault: " + firstPartPath, nameof(firstPartPath));
        if (!File.Exists(firstPartPath))
            throw new FileNotFoundException($"Source file not found: {firstPartPath}");

        var parts = new List<string> { firstPartPath };
        while (parts.Count < int.MaxValue)
        {
            var next = PartPath(vaultPath, parts.Count + 1);
            if (!File.Exists(next))
                break;
            parts.Add(next);
        }
        return parts;
    }

    /// <summary>
    /// Every existing part of the vault at <paramref name="vaultPath"/>, in any
    /// numbering, ordered by number. Used to find what a new vault would collide with.
    /// </summary>
    public static IReadOnlyList<string> ExistingParts(string vaultPath)
    {
        var directory = Path.GetDirectoryName(Path.GetFullPath(vaultPath));
        if (directory is null || !Directory.Exists(directory))
            return [];
        var fullVaultPath = Path.GetFullPath(vaultPath);
        return Directory.EnumerateFiles(directory, Path.GetFileName(vaultPath) + ".*")
            .Select(path => (path, ok: TryParsePart(path, out var stem, out var number), stem, number))
            .Where(p => p.ok && string.Equals(p.stem, fullVaultPath, StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.number)
            .Select(p => p.path)
            .ToList();
    }

    /// <summary>
    /// The missing first parts (<c>x.safe.001</c>) of the vaults that have only later
    /// parts in <paramref name="directory"/>. Subfolders are not searched, and parts
    /// that are reparse points do not count.
    /// </summary>
    public static IReadOnlyList<string> FindMissingFirstParts(string directory) =>
        new DirectoryInfo(directory).EnumerateFiles("*.safe.*")
            .Where(file => (file.Attributes & FileAttributes.ReparsePoint) == 0)
            .Select(file => TryParsePart(file.FullName, out var vaultPath, out _) ? PartPath(vaultPath, 1) : null)
            .OfType<string>()
            .Distinct(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .Where(firstPart => !File.Exists(firstPart))
            .ToList();

    /// <summary>
    /// Looks at the parts of a vault without a password. A part is reported
    /// missing when a later one exists after a gap, or when the last part found
    /// does not end with the final chunk. When the first part itself is missing,
    /// the result describes the later parts.
    /// </summary>
    public static VolumeSetInfo Inspect(string firstPartPath)
    {
        var firstPartMissing = TryParsePart(firstPartPath, out var vaultPath, out var number) &&
            number == 1 && !File.Exists(firstPartPath);
        var parts = firstPartMissing ? ExistingParts(vaultPath) : FindParts(firstPartPath);
        if (parts.Count == 0)
            throw new FileNotFoundException($"Source file not found: {firstPartPath}");
        long total = 0;
        DateTime lastWrite = DateTime.MinValue;
        foreach (var part in parts)
        {
            var info = new FileInfo(part);
            total += info.Length;
            if (info.LastWriteTimeUtc > lastWrite)
                lastWrite = info.LastWriteTimeUtc;
        }

        if (firstPartMissing)
            return new VolumeSetInfo(parts, total, lastWrite, firstPartPath);

        var next = PartPath(vaultPath, parts.Count + 1);
        string? missing = null;
        if (ExistingParts(vaultPath).Count > parts.Count || !EndsWithFinalChunk(parts[^1]))
            missing = next;
        return new VolumeSetInfo(parts, total, lastWrite, missing);
    }

    /// <summary>
    /// Parts end between chunk records, and a record ends with its final-chunk
    /// flag, so the last byte of the last part is 1 when the set is complete.
    /// </summary>
    private static bool EndsWithFinalChunk(string lastPart)
    {
        using var stream = new FileStream(lastPart, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length == 0)
            return false;
        stream.Seek(-1, SeekOrigin.End);
        return stream.ReadByte() == 1;
    }

    /// <summary>Opens a vault for reading: one file, or every part from <c>.001</c> on.</summary>
    public static Stream OpenRead(string path)
    {
        if (TryParsePart(path, out _, out var number))
        {
            if (number != 1)
                throw new ArgumentException(
                    "Not the first part of a vault; open the part that ends in .001: " + path, nameof(path));
            return new VolumeReadStream(path, FindParts(path));
        }
        return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
    }

    /// <summary>The exception for a vault that ends early: names the missing part when it has parts.</summary>
    internal static Exception Truncated(Stream stream, string message) =>
        stream is VolumeReadStream volumes
            ? new MissingVolumeException(volumes.NextPartPath)
            : new InvalidDataException(message);
}

public sealed record VolumeSetInfo(
    IReadOnlyList<string> Parts,
    long TotalLength,
    DateTime LastWriteTimeUtc,
    string? MissingPart);

/// <summary>A vault in parts could not be read to its end because a part is missing.</summary>
public sealed class MissingVolumeException(string missingPartPath)
    : IOException($"A part of the vault is missing: {Path.GetFileName(missingPartPath)}")
{
    public string MissingPartPath { get; } = missingPartPath;
}

/// <summary>
/// Writes a vault as parts of at most a given size. Callers announce each chunk
/// record with <see cref="BeginRecord"/>, so that a record never spans two parts.
/// Parts are created only when there are bytes to write in them.
/// </summary>
internal sealed class VolumeWriteStream : Stream
{
    private readonly string _vaultPath;
    private readonly long _volumeSize;
    private readonly FileMode _mode;
    private readonly List<string> _parts = [];
    private FileStream? _current;
    private long _currentLength;
    private bool _startNewPart = true;
    private long _position;

    public VolumeWriteStream(string vaultPath, long volumeSize, bool overwrite)
    {
        _vaultPath = vaultPath;
        _volumeSize = volumeSize;
        _mode = overwrite ? FileMode.Create : FileMode.CreateNew;
    }

    /// <summary>The parts this stream created or overwrote, in order.</summary>
    public IReadOnlyList<string> Parts => _parts;

    public string FirstPartPath => VaultVolumes.PartPath(_vaultPath, 1);

    /// <summary>Starts a new part first if a record of this length does not fit in the current one.</summary>
    public void BeginRecord(long length)
    {
        if (length > _volumeSize)
            throw new InvalidOperationException("A chunk record is larger than the volume size.");
        if (_current is not null && _currentLength > 0 && _currentLength + length > _volumeSize)
            _startNewPart = true;
    }

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        while (buffer.Length > 0)
        {
            if (_startNewPart || _current is null || _currentLength == _volumeSize)
                OpenNextPart();
            var count = (int)Math.Min(buffer.Length, _volumeSize - _currentLength);
            _current!.Write(buffer[..count]);
            _currentLength += count;
            _position += count;
            buffer = buffer[count..];
        }
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void WriteByte(byte value) => Write([value]);

    private void OpenNextPart()
    {
        _current?.Dispose();
        _current = null;
        var path = VaultVolumes.PartPath(_vaultPath, _parts.Count + 1);
        _current = new FileStream(path, _mode, FileAccess.Write, FileShare.None);
        _parts.Add(path);
        _currentLength = 0;
        _startNewPart = false;
    }

    public override void Flush() => _current?.Flush();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _current?.Dispose();
            _current = null;
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => _position;
    public override long Position { get => _position; set => throw new NotSupportedException(); }
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
}

/// <summary>Reads the parts of a vault as one stream. Seeking is supported.</summary>
internal sealed class VolumeReadStream : Stream
{
    private readonly string[] _paths;
    private readonly long[] _starts;
    private readonly long _length;
    private FileStream? _current;
    private int _currentIndex = -1;
    private long _position;

    public VolumeReadStream(string firstPartPath, IReadOnlyList<string> parts)
    {
        VaultVolumes.TryParsePart(firstPartPath, out var vaultPath, out _);
        NextPartPath = VaultVolumes.PartPath(vaultPath, parts.Count + 1);
        _paths = [.. parts];
        _starts = new long[_paths.Length];
        long total = 0;
        for (var i = 0; i < _paths.Length; i++)
        {
            _starts[i] = total;
            total += new FileInfo(_paths[i]).Length;
        }
        _length = total;
    }

    /// <summary>The part that would come after the last one found.</summary>
    public string NextPartPath { get; }

    public int PartCount => _paths.Length;

    public override int Read(Span<byte> buffer)
    {
        var total = 0;
        while (buffer.Length > 0 && _position < _length)
        {
            var index = PartAt(_position);
            if (index != _currentIndex)
            {
                _current?.Dispose();
                _current = new FileStream(_paths[index], FileMode.Open, FileAccess.Read, FileShare.Read);
                _currentIndex = index;
            }
            _current!.Position = _position - _starts[index];
            var read = _current.Read(buffer);
            if (read == 0)
                throw new IOException("A part of the vault changed while it was being read: " + _paths[index]);
            _position += read;
            total += read;
            buffer = buffer[read..];
        }
        return total;
    }

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int ReadByte()
    {
        Span<byte> one = stackalloc byte[1];
        return Read(one) == 0 ? -1 : one[0];
    }

    private int PartAt(long position)
    {
        var index = Array.BinarySearch(_starts, position);
        if (index < 0)
            index = ~index - 1;
        // Skip empty parts that start at the same offset.
        while (index < _paths.Length - 1 && _starts[index + 1] <= position)
            index++;
        return index;
    }

    public override long Seek(long offset, SeekOrigin origin)
    {
        var target = origin switch
        {
            SeekOrigin.Begin => offset,
            SeekOrigin.Current => _position + offset,
            SeekOrigin.End => _length + offset,
            _ => throw new ArgumentOutOfRangeException(nameof(origin))
        };
        if (target < 0)
            throw new IOException("Cannot seek before the start of the vault.");
        _position = target;
        return _position;
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _current?.Dispose();
            _current = null;
        }
        base.Dispose(disposing);
    }

    public override bool CanRead => true;
    public override bool CanSeek => true;
    public override bool CanWrite => false;
    public override long Length => _length;
    public override long Position { get => _position; set => Seek(value, SeekOrigin.Begin); }
    public override void Flush() { }
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
}
