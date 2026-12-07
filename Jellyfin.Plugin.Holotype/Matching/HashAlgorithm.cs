using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Holotype.Matching;

/// <summary>
/// One version of the fingerprint. The server stores the version next to every
/// hash, so several versions can coexist: see <see cref="FileHasher.Algorithms"/>.
/// </summary>
public sealed class HashAlgorithm
{
    private readonly Func<Stream, long, CancellationToken, Task<string>> _hash;

    internal HashAlgorithm(int version, string name, long chunkBytes, long minFileBytes, Func<Stream, long, CancellationToken, Task<string>> hash)
    {
        Version = version;
        Name = name;
        ChunkBytes = chunkBytes;
        MinFileBytes = minFileBytes;
        _hash = hash;
    }

    /// <summary>Gets the version number, as stored by the server (hash_version).</summary>
    public int Version { get; }

    public string Name { get; }

    /// <summary>Gets how much is read from the start of a file and, by oshash, from its end.</summary>
    public long ChunkBytes { get; }

    /// <summary>Gets the size below which a file has no fingerprint.</summary>
    public long MinFileBytes { get; }

    /// <summary>
    /// Fingerprints a seekable stream holding a file of the given size.
    /// Returns null for a file too small to have a fingerprint.
    /// </summary>
    public async Task<string?> HashAsync(Stream stream, long fileSize, CancellationToken cancellationToken)
        => fileSize < MinFileBytes ? null : await _hash(stream, fileSize, cancellationToken).ConfigureAwait(false);

    public async Task<string?> HashFileAsync(string path, CancellationToken cancellationToken)
    {
        // A short read at the start, and for oshash one at the end: no
        // read-ahead buffer, no hint that the file will be read through.
        var stream = new FileStream(
            path,
            FileMode.Open,
            FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 0,
            FileOptions.Asynchronous | FileOptions.RandomAccess);
        await using (stream.ConfigureAwait(false))
        {
            return await HashAsync(stream, stream.Length, cancellationToken).ConfigureAwait(false);
        }
    }
}
