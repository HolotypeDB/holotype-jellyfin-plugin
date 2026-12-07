using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Holotype.Matching;

/// <summary>
/// The fingerprint algorithms, identical to the server's implementations
/// (server/internal/hashing). An algorithm is never changed in place: a new
/// scheme gets the next version number and is added in front of the old ones,
/// which stay so that entries the server stored with them keep matching.
/// Version 1 (SHA-256 over the file size and the first 5 MiB) was replaced
/// before any server kept entries made with it, and is gone.
/// </summary>
public static class FileHasher
{
    /// <summary>How much is read at each end of a file.</summary>
    public const int ChunkBytes = 64 * 1024;

    /// <summary>
    /// Version 2, "oshash", the OpenSubtitles hash:
    /// <c>hex16(fileSize + Σ first 64 KiB + Σ last 64 KiB)</c>, where Σ adds
    /// the bytes up as little-endian 64-bit words and everything wraps around
    /// at 64 bits. Files shorter than 128 KiB have no fingerprint.
    /// </summary>
    public static readonly HashAlgorithm V2 = new(2, "oshash", ChunkBytes, 2 * ChunkBytes, OpenSubtitlesHashAsync);

    /// <summary>
    /// Gets every known algorithm, newest first. A file is looked up with each
    /// in turn until one matches, so older versions act as a fallback.
    /// </summary>
    public static IReadOnlyList<HashAlgorithm> Algorithms { get; } = [V2];

    private static async Task<string> OpenSubtitlesHashAsync(Stream stream, long fileSize, CancellationToken cancellationToken)
    {
        var sum = unchecked((ulong)fileSize);
        var buffer = ArrayPool<byte>.Shared.Rent(ChunkBytes);
        try
        {
            foreach (var offset in new[] { 0L, fileSize - ChunkBytes })
            {
                stream.Seek(offset, SeekOrigin.Begin);

                // Throws EndOfStreamException if the file is shorter than it said.
                await stream.ReadExactlyAsync(buffer.AsMemory(0, ChunkBytes), cancellationToken).ConfigureAwait(false);
                sum = unchecked(sum + SumWords(buffer.AsSpan(0, ChunkBytes)));
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        return sum.ToString("x16", CultureInfo.InvariantCulture);
    }

    private static ulong SumWords(ReadOnlySpan<byte> chunk)
    {
        ulong sum = 0;
        for (; chunk.Length >= sizeof(ulong); chunk = chunk[sizeof(ulong)..])
        {
            sum = unchecked(sum + BinaryPrimitives.ReadUInt64LittleEndian(chunk));
        }

        return sum;
    }
}
