using System.Security.Cryptography;

namespace SafeFile.Core.Services;

/// <summary>Hashes a file of any size without loading it into memory.</summary>
public static class FileHasher
{
    private const int BufferSize = 1_048_576;

    /// <param name="progress">Reports 0 to 1, at most once per percent.</param>
    public static async Task<byte[]> ComputeAsync(
        string path,
        TextHashAlgorithm algorithm,
        IProgress<double>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        using var hash = IncrementalHash.CreateHash(algorithm switch
        {
            TextHashAlgorithm.Md5 => HashAlgorithmName.MD5,
            TextHashAlgorithm.Sha1 => HashAlgorithmName.SHA1,
            TextHashAlgorithm.Sha256 => HashAlgorithmName.SHA256,
            TextHashAlgorithm.Sha384 => HashAlgorithmName.SHA384,
            TextHashAlgorithm.Sha512 => HashAlgorithmName.SHA512,
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm))
        });
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 0,
            FileOptions.Asynchronous | FileOptions.SequentialScan);

        var buffer = new byte[BufferSize];
        var length = stream.Length;
        long processed = 0;
        var reported = 0;
        int read;
        while ((read = await stream.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
        {
            hash.AppendData(buffer, 0, read);
            processed += read;
            var percent = (int)(Math.Min(processed, length) * 100 / Math.Max(length, 1));
            if (percent <= reported)
                continue;
            reported = percent;
            progress?.Report(percent / 100.0);
        }
        return hash.GetHashAndReset();
    }
}
