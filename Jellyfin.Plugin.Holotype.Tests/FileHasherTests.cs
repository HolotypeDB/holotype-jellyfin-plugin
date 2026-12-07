using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.Holotype.Matching;
using Xunit;

namespace Jellyfin.Plugin.Holotype.Tests;

public class FileHasherTests
{
    // Byte i is i*7+seed, mod 256: differs from place to place, so that
    // reading the wrong part of a file gives the wrong sum.
    private static byte[] Pattern(int size, byte seed)
    {
        var data = new byte[size];
        for (var i = 0; i < size; i++)
        {
            data[i] = unchecked((byte)((i * 7) + seed));
        }

        return data;
    }

    private static byte[] Filled(int size, byte fill)
    {
        var data = new byte[size];
        Array.Fill(data, fill);
        return data;
    }

    // The same vectors are asserted by the server (server/internal/hashing):
    // both implementations must agree or nothing will ever match.
    [Fact]
    public async Task MatchesServerVectors()
    {
        var vectors = new (byte[] Data, string Expected)[]
        {
            (Filled(128 * 1024, 0xAB), "eaeaeaeaeaecc000"),
            (new byte[200_000], "0000000000030d40"),
            (Pattern(1_000_003, 3), "00407fc0004ea243"),
        };
        foreach (var (data, expected) in vectors)
        {
            using var stream = new MemoryStream(data);
            Assert.Equal(expected, await FileHasher.V2.HashAsync(stream, data.Length, CancellationToken.None));
        }
    }

    [Fact]
    public async Task HashesFilesFromDisk()
    {
        var path = Path.GetTempFileName();
        try
        {
            await File.WriteAllBytesAsync(path, Pattern(1_000_003, 3));
            Assert.Equal("00407fc0004ea243", await FileHasher.V2.HashFileAsync(path, CancellationToken.None));
        }
        finally
        {
            File.Delete(path);
        }
    }

    // The file and the hash OpenSubtitles publishes for implementers:
    //   curl -O https://www.opensubtitles.org/addons/avi/breakdance.avi
    //   OSHASH_REFERENCE_FILE=$PWD/breakdance.avi dotnet test
    [Fact]
    public async Task MatchesTheOpenSubtitlesReferenceFile()
    {
        var path = Environment.GetEnvironmentVariable("OSHASH_REFERENCE_FILE");
        if (string.IsNullOrEmpty(path))
        {
            return; // not downloaded
        }

        Assert.Equal(12909756, new FileInfo(path).Length);
        Assert.Equal("8e245d9679d31e12", await FileHasher.V2.HashFileAsync(path, CancellationToken.None));
    }

    [Fact]
    public async Task OnlyBothEndsCount()
    {
        var data = Pattern(5 * 1024 * 1024, 1);
        async Task<string?> Hash(int flipped)
        {
            var copy = (byte[])data.Clone();
            if (flipped >= 0)
            {
                copy[flipped] ^= 0xff;
            }

            using var stream = new MemoryStream(copy);
            return await FileHasher.V2.HashAsync(stream, copy.Length, CancellationToken.None);
        }

        var whole = await Hash(-1);
        Assert.Equal(whole, await Hash(data.Length / 2)); // the middle is not read
        Assert.NotEqual(whole, await Hash(0));
        Assert.NotEqual(whole, await Hash(FileHasher.ChunkBytes - 1));
        Assert.NotEqual(whole, await Hash(data.Length - FileHasher.ChunkBytes));
        Assert.NotEqual(whole, await Hash(data.Length - 1));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(11)]
    [InlineData(64 * 1024)]
    [InlineData((128 * 1024) - 1)]
    public async Task FilesUnder128KibHaveNoFingerprint(int size)
    {
        using var stream = new MemoryStream(new byte[size]);
        Assert.Null(await FileHasher.V2.HashAsync(stream, size, CancellationToken.None));
    }

    [Fact]
    public async Task FailsWhenTheFileIsShorterThanItSaid()
    {
        using var stream = new MemoryStream(new byte[100_000]);
        await Assert.ThrowsAsync<EndOfStreamException>(() => FileHasher.V2.HashAsync(stream, 200_000, CancellationToken.None));
    }

    [Fact]
    public void VersionTwoStaysWhatItIsAndNewestComesFirst()
    {
        // Entries stored with hash_version 2 only match while version 2 keeps
        // meaning exactly this.
        Assert.Equal(2, FileHasher.V2.Version);
        Assert.Equal("oshash", FileHasher.V2.Name);
        Assert.Equal(64 * 1024, FileHasher.V2.ChunkBytes);
        Assert.Equal(128 * 1024, FileHasher.V2.MinFileBytes);

        Assert.Contains(FileHasher.V2, FileHasher.Algorithms);
        var versions = FileHasher.Algorithms.Select(a => a.Version).ToArray();
        Assert.Equal(versions.OrderByDescending(v => v), versions);
        Assert.Equal(versions.Distinct(), versions);
        Assert.DoesNotContain(1, versions); // the first algorithm is gone
    }

    [Fact]
    public async Task SizeIsPartOfTheHash()
    {
        // The same bytes at both ends, in files of different lengths.
        var a = new byte[(128 * 1024) + 1000];
        var b = new byte[(128 * 1024) + 1001];
        using var first = new MemoryStream(a);
        using var second = new MemoryStream(b);
        Assert.NotEqual(
            await FileHasher.V2.HashAsync(first, a.Length, CancellationToken.None),
            await FileHasher.V2.HashAsync(second, b.Length, CancellationToken.None));
    }
}
