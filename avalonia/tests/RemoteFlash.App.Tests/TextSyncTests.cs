using RemoteFlash.App.Services;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class TextSyncTests
{
    [Fact]
    public void ChunkDoesNotSplitSurrogatePairAt256Boundary()
    {
        var value = new string('a', 255) + "😀" + "b";
        var chunks = TextSync.Chunk(value).ToArray();

        Assert.Equal(2, chunks.Length);
        Assert.Equal(255, chunks[0].Length);
        Assert.Equal("😀b", chunks[1]);
        Assert.Equal(value, string.Concat(chunks));
        foreach (var chunk in chunks)
        {
            Assert.False(char.IsHighSurrogate(chunk[^1]));
            Assert.True(chunk.Length <= 256);
        }
    }

    [Fact]
    public void ChunkPreservesBackspaceOrderAcrossBoundaries()
    {
        var value = new string('a', 254) + "😀" + "\b\n\t" + new string('b', 256) + "\b";
        var chunks = TextSync.Chunk(value).ToArray();

        Assert.Equal(value, string.Concat(chunks));
        Assert.All(chunks, chunk => Assert.InRange(chunk.Length, 1, 256));
        Assert.All(chunks, chunk =>
        {
            Assert.False(char.IsHighSurrogate(chunk[^1]));
            Assert.False(char.IsLowSurrogate(chunk[0]));
        });
        Assert.Equal("\b\n\t" + new string('b', 253), chunks[1]);
        Assert.Equal(new string('b', 3) + "\b", chunks[2]);
    }
}
