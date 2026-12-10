using RemoteStats;
using Xunit;

public class MailboxTests
{
    private static readonly DateTimeOffset T0 = DateTimeOffset.FromUnixTimeMilliseconds(1_800_000_000_000);

    // A valid v2 frame with a given sequence, sample time and CPU percent; 2 s interval.
    private static Snapshot Frame(ulong sequence, DateTimeOffset sampled, double cpu = 10)
    {
        var f = new byte[1024];
        void Put(int o, ulong n, int width) { for (int i = 0; i < width; i++) f[o + i] = (byte)(n >> (i * 8)); }
        "RST1"u8.CopyTo(f);
        Put(4, 2, 2); Put(6, 1024, 2); Put(8, sequence, 8); Put(16, (ulong)sampled.ToUnixTimeMilliseconds(), 8);
        Put(24, 2000, 4); Put(28, 4, 4); Put(32, (ulong)(cpu * 1000), 4); Put(40, 1000, 8); Put(48, 500, 8); Put(140, 1, 4);
        return new Snapshot(f);
    }

    [Fact]
    public void NewerPostsReplaceUntakenOnesAndWakeOnce()
    {
        var box = new SampleMailbox();
        int wakes = 0;
        box.Wake += () => wakes++;
        int gen = box.Begin("Connecting…");
        Assert.Equal(1, wakes);
        Assert.NotNull(box.Take());

        for (ulong i = 1; i <= 5; i++) box.Post(gen, Frame(i, T0.AddSeconds(2 * i), cpu: i), T0.AddSeconds(2 * i));
        Assert.Equal(2, wakes); // one wake for five posts: at most one UI callback queued
        var r = box.Take()!;
        Assert.Equal(5UL, r.Latest!.Sequence);
        Assert.Equal(4, r.Coalesced);
        Assert.Equal(new double[] { 1, 2, 3, 4, 5 }, r.CpuHistory); // history keeps every sample
        Assert.Null(box.Take()); // nothing new

        box.Post(gen, Frame(6, T0.AddSeconds(12)), T0.AddSeconds(12));
        Assert.Equal(3, wakes);
    }

    [Fact]
    public void HistoryIsBounded()
    {
        var box = new SampleMailbox(historyLength: 3);
        int gen = box.Begin("");
        for (ulong i = 1; i <= 10; i++) box.Post(gen, Frame(i, T0, cpu: i), T0);
        Assert.Equal(new double[] { 8, 9, 10 }, box.Take()!.CpuHistory);
    }

    [Fact]
    public void PostsFromAnEarlierConnectionAreIgnored()
    {
        var box = new SampleMailbox();
        int old = box.Begin("");
        int current = box.Begin("Connecting…");
        box.Post(old, Frame(1, T0), T0);
        box.Fail(old, "boom");
        var r = box.Take()!;
        Assert.Null(r.Latest);
        Assert.Equal("Connecting…", r.Status);
        Assert.NotEqual(old, current);
    }

    [Fact]
    public void CollectorRestartClearsHistory()
    {
        var box = new SampleMailbox();
        int gen = box.Begin("");
        box.Post(gen, Frame(40, T0), T0);
        box.Post(gen, Frame(41, T0), T0);
        box.Post(gen, Frame(1, T0), T0);
        Assert.Single(box.Take()!.CpuHistory);
    }

    [Fact]
    public void FailureKeepsLastSampleButMarksOffline()
    {
        var box = new SampleMailbox();
        int gen = box.Begin("");
        box.Post(gen, Frame(1, T0), T0);
        box.Fail(gen, "Collector closed the connection");
        var r = box.Take()!;
        Assert.False(r.Connected);
        Assert.Equal(1UL, r.Latest!.Sequence);
        Assert.False(r.IsStale(T0.AddHours(1))); // offline, not stale: shown differently
    }

    [Fact]
    public void StaleAfterTwoAndAHalfIntervalsOfSilence()
    {
        var box = new SampleMailbox();
        int gen = box.Begin("");
        box.Post(gen, Frame(1, T0), T0);
        var r = box.Take()!;
        Assert.False(r.IsStale(T0.AddSeconds(4.9)));
        Assert.True(r.IsStale(T0.AddSeconds(5.1))); // 2 s interval: max(5 s, 2 s + 3 s)
    }

    [Fact]
    public void ClockSkewIsNotLagButLateDeliveryIs()
    {
        var box = new SampleMailbox();
        int gen = box.Begin("");
        var skew = TimeSpan.FromSeconds(37); // collector clock behind ours
        for (ulong i = 1; i <= 5; i++) box.Post(gen, Frame(i, T0.AddSeconds(2 * i) - skew), T0.AddSeconds(2 * i));
        var r = box.Take()!;
        Assert.Equal(TimeSpan.Zero, r.Lag);
        Assert.False(r.IsStale(T0.AddSeconds(10)));

        // Sample 6 arrives 4 s late (e.g. held up on the path): its data is already 4 s old.
        box.Post(gen, Frame(6, T0.AddSeconds(12) - skew), T0.AddSeconds(16));
        r = box.Take()!;
        Assert.Equal(TimeSpan.FromSeconds(4), r.Lag);
        Assert.True(r.IsStale(T0.AddSeconds(17.5))); // 1.5 s since arrival + 4 s late > 5 s
    }
}
