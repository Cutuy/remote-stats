using RemoteStats;
using Xunit;

// Mirrors tests/ProtocolTests.swift so both clients agree on the wire format.
public class ProtocolTests
{
    private static byte[] Frame(ushort version = 1)
    {
        var f = new byte[1024];
        void Put(int o, ulong n, int width) { for (int i = 0; i < width; i++) f[o + i] = (byte)(n >> (i * 8)); }
        "RST1"u8.CopyTo(f);
        Put(4, version, 2); Put(6, 1024, 2); Put(8, 42, 8); Put(24, 2000, 4); Put(28, 20, 4);
        Put(32, 12345, 4); Put(40, 32768, 8); Put(48, 8192, 8); Put(140, 1, 4);
        Put(344, 2, 4); Put(216, 2512, 2); Put(218, 9978, 2);
        Put(384, 77, 4); Put(388, 101234, 4); Put(392, 4096, 8); Put(400, 999, 8);
        "api-gateway"u8.CopyTo(f.AsSpan(408));
        return f;
    }

    [Fact]
    public void DecodesFields()
    {
        var s = new Snapshot(Frame());
        Assert.Equal(42UL, s.Sequence);
        Assert.Equal(12.345, s.Cpu, 6);
        Assert.Equal(75, s.MemoryPercent, 6);
        Assert.Equal(new[] { 25.12, 99.78 }, s.CoreUsage);
        var p = Assert.Single(s.TopCpu);
        Assert.Equal((77u, 101.234, 4096UL, 999UL, "api-gateway"), (p.Pid, p.Cpu, p.Rss, p.Start, p.Name));
        Assert.False(s.HasHybridCores);
    }

    [Fact]
    public void ReassemblesEverySplitAndCoalescedFrames()
    {
        var f = Frame();
        for (int split = 1; split < 1024; split++)
        {
            var d = new FrameDecoder();
            Assert.Empty(d.Append(f.AsSpan(0, split)));
            Assert.Equal(42UL, Assert.Single(d.Append(f.AsSpan(split))).Sequence);
        }
        Assert.Equal(3, new FrameDecoder().Append([.. f, .. f, .. f]).Count);
    }

    [Theory]
    [InlineData(0)] [InlineData(4)] [InlineData(6)] [InlineData(24)] [InlineData(28)] [InlineData(40)] [InlineData(344)]
    public void RejectsMalformedFrames(int offset)
    {
        var f = Frame();
        if (offset == 344) f[offset] = 65;
        else if (offset == 6) f[offset + 1] = 0;
        else if (offset == 24) { f[24] = 0; f[25] = 0; }
        else if (offset == 40) Array.Clear(f, 40, 8);
        else f[offset] = 0;
        Assert.Throws<InvalidFrameException>(() => new Snapshot(f));
    }

    [Fact]
    public void RejectsTruncatedFrame() => Assert.Throws<InvalidFrameException>(() => new Snapshot(Frame().AsSpan(0, 500)));

    [Fact]
    public void DecodesHybridV2()
    {
        var f = Frame(2);
        void Put(int o, ulong n, int width) { for (int i = 0; i < width; i++) f[o + i] = (byte)(n >> (i * 8)); }
        Put(344, 20, 4); Put(380, 8, 2); Put(382, 4, 2);
        for (int i = 0; i < 20; i++) Put(216 + 2 * i, i < 16 ? (1UL << 14) | 6000 : (2UL << 14) | 2000, 2);
        var s = new Snapshot(f);
        Assert.True(s.HasHybridCores);
        Assert.Equal((8, 4), (s.PerformanceCores, s.EfficiencyCores));
        Assert.Equal(Enumerable.Range(0, 16), s.Indices(CoreKind.Performance));
        Assert.Equal(60, s.UsageFor(CoreKind.Performance), 6);
        Assert.Equal(20, s.UsageFor(CoreKind.Efficiency), 6);
        Put(216, (1UL << 14) | 10001, 2);
        Assert.Throws<InvalidFrameException>(() => new Snapshot(f));
    }

    [Fact]
    public void FormatsBytes()
    {
        Assert.Equal("512 B", Format.Bytes(512));
        Assert.Equal("1.50 KiB", Format.Bytes(1536));
        Assert.Equal("1.91 GiB", Format.Bytes(2050000000));
    }
}
