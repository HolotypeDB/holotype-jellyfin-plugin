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

    // Version 3: SHA-1 of the first MiB, whatever the file's size. The same
    // vectors are asserted by the server.
    [Theory]
    [InlineData(0, 0x00, "3b71f43ff30f4b15b5cd85dd9e95ebc7e84eb5a3")]
    [InlineData(0, 0xAB, "c79e0b3f447dfaecde63b51aa8cc6a80b7485707")]
    [InlineData(3, 0, "9d4a07b141606cf1c54373230e895e684c654460")]
    public async Task VersionThreeMatchesServerVectors(int patternSeed, int fill, string expected)
    {
        var head = patternSeed > 0 ? Pattern(1024 * 1024, (byte)patternSeed) : Filled(1024 * 1024, (byte)fill);
        foreach (var size in new[] { 50L * 1024 * 1024, 4L * 1024 * 1024 * 1024 })
        {
            // Only the first MiB is read: the stream holds nothing else.
            using var stream = new MemoryStream(head);
            Assert.Equal(expected, await FileHasher.V3.HashAsync(stream, size, CancellationToken.None));
        }
    }

    [Fact]
    public async Task VersionThreeSkipsFilesUnder50Mib()
    {
        using var stream = new MemoryStream(new byte[1024 * 1024]);
        Assert.Null(await FileHasher.V3.HashAsync(stream, (50L * 1024 * 1024) - 1, CancellationToken.None));
    }

    [Fact]
    public async Task VersionThreeHashesFilesFromDisk()
    {
        var path = Path.GetTempFileName();
        try
        {
            using (var stream = File.OpenWrite(path))
            {
                stream.Write(Pattern(1024 * 1024, 3));
                stream.SetLength(60L * 1024 * 1024); // the rest is not read
            }

            Assert.Equal("9d4a07b141606cf1c54373230e895e684c654460", await FileHasher.V3.HashFileAsync(path, CancellationToken.None));
        }
        finally
        {
            File.Delete(path);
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
    public void VersionsStayWhatTheyAreAndVersionTwoComesFirst()
    {
        // Entries stored with a hash_version only match while that version
        // keeps meaning exactly this.
        Assert.Equal(2, FileHasher.V2.Version);
        Assert.Equal("oshash", FileHasher.V2.Name);
        Assert.Equal(64 * 1024, FileHasher.V2.ChunkBytes);
        Assert.Equal(128 * 1024, FileHasher.V2.MinFileBytes);
        Assert.Equal(3, FileHasher.V3.Version);
        Assert.Equal("sha1-head", FileHasher.V3.Name);
        Assert.Equal(1024 * 1024, FileHasher.V3.ChunkBytes);
        Assert.Equal(50 * 1024 * 1024, FileHasher.V3.MinFileBytes);

        // Version 3 is only a fallback, after version 2.
        var versions = FileHasher.Algorithms.Select(a => a.Version).ToArray();
        Assert.Equal(new[] { 2, 3 }, versions);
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
