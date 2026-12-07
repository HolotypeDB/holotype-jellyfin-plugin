using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;

namespace Jellyfin.Plugin.Holotype.Matching;

/// <summary>
/// The fingerprint algorithms, identical to the server's implementations.
/// An algorithm is never changed in place: a new scheme gets the next version
/// number, and the old ones stay so that entries the server stored with them
/// keep matching. Version 1 (SHA-256 over the file size and the first 5 MiB)
/// was replaced before any server kept entries made with it, and is gone.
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
    /// Version 3, "sha1-head": the SHA-1 of the file's first MiB, as 40 hex
    /// digits, with nothing else in it. The server does not compute it: its
    /// entries come from a list of files of over 50 MiB that was imported once,
    /// so smaller files are not looked up with it. Files that begin alike share
    /// it, which version 2 tells apart, so it is tried only after version 2.
    /// </summary>
    public static readonly HashAlgorithm V3 = new(3, "sha1-head", 1024 * 1024, 50L * 1024 * 1024, Sha1HeadAsync);

    /// <summary>
    /// Gets every known algorithm, in the order a file is looked up with them
    /// until one matches: the versions the server computes, newest first, and
    /// then version 3, which only imported entries have.
    /// </summary>
    public static IReadOnlyList<HashAlgorithm> Algorithms { get; } = [V2, V3];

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

    private static async Task<string> Sha1HeadAsync(Stream stream, long fileSize, CancellationToken cancellationToken)
    {
        var length = (int)V3.ChunkBytes;
        var buffer = ArrayPool<byte>.Shared.Rent(length);
        try
        {
            stream.Seek(0, SeekOrigin.Begin);
            await stream.ReadExactlyAsync(buffer.AsMemory(0, length), cancellationToken).ConfigureAwait(false);
            return Convert.ToHexStringLower(SHA1.HashData(buffer.AsSpan(0, length)));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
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
