// Remote Stats wire format v1/v2 decoder (see protocol/PROTOCOL.md).
// Pure .NET, no WinUI types: shared with the cross-platform test project.
using System.Text;

namespace RemoteStats;

public sealed class InvalidFrameException() : Exception("Invalid Remote Stats frame");

public enum CoreKind : ushort { Unknown = 0, Performance = 1, Efficiency = 2, Offline = 3 }

public sealed record RemoteProcess(uint Pid, double Cpu, ulong Rss, ulong Start, string Name);

public sealed class Snapshot
{
    public const int Size = 1024;
    public ulong Sequence { get; }
    public DateTimeOffset Timestamp { get; }
    public double Interval { get; }
    public int Cores { get; }
    public double Cpu { get; }
    public int ProcessCount { get; }
    public ulong MemoryTotal { get; }
    public ulong MemoryAvailable { get; }
    public ulong SwapTotal { get; }
    public ulong SwapFree { get; }
    public ulong Rx { get; }
    public ulong Tx { get; }
    public ulong DiskRead { get; }
    public ulong DiskWrite { get; }
    public ulong FsTotal { get; }
    public ulong FsAvailable { get; }
    public ulong Uptime { get; }
    public double[] Load { get; }
    public bool Ready { get; }
    public ulong CollectMicros { get; }
    public string Hostname { get; }
    public double[] CoreUsage { get; }
    public CoreKind[] CoreKinds { get; }
    public int PerformanceCores { get; }
    public int EfficiencyCores { get; }
    public double User { get; }
    public double System { get; }
    public ulong MemoryFree { get; }
    public ulong Cached { get; }
    public ulong Buffers { get; }
    public RemoteProcess[] TopCpu { get; }
    public RemoteProcess[] TopMemory { get; }

    public ulong MemoryUsed => MemoryTotal - Math.Min(MemoryAvailable, MemoryTotal);
    public double MemoryPercent => MemoryTotal == 0 ? 0 : (double)MemoryUsed / MemoryTotal * 100;
    public ulong SwapUsed => SwapTotal - Math.Min(SwapFree, SwapTotal);
    public double SwapPercent => SwapTotal == 0 ? 0 : (double)SwapUsed / SwapTotal * 100;
    public bool HasHybridCores => CoreKinds.Contains(CoreKind.Performance) && CoreKinds.Contains(CoreKind.Efficiency);
    public int[] Indices(CoreKind kind) => Enumerable.Range(0, CoreKinds.Length).Where(i => CoreKinds[i] == kind).ToArray();
    public double UsageFor(CoreKind kind)
    {
        var ids = Indices(kind);
        return ids.Length == 0 ? 0 : ids.Sum(i => CoreUsage[i]) / ids.Length;
    }

    public Snapshot(ReadOnlySpan<byte> b)
    {
        if (b.Length != Size) throw new InvalidFrameException();
        ulong N(ReadOnlySpan<byte> s, int offset, int width)
        {
            ulong r = 0;
            for (int i = 0; i < width; i++) r |= (ulong)s[offset + i] << (i * 8);
            return r;
        }
        string Str(ReadOnlySpan<byte> s, int offset, int length)
        {
            var slice = s.Slice(offset, length);
            int end = slice.IndexOf((byte)0);
            if (end >= 0) slice = slice[..end];
            var text = Encoding.UTF8.GetString(slice);
            return new string(text.Select(c => char.IsControl(c) ? ' ' : c).ToArray());
        }
        var version = N(b, 4, 2);
        if (!(b[0] == 'R' && b[1] == 'S' && b[2] == 'T' && b[3] == '1') || (version != 1 && version != 2) || N(b, 6, 2) != Size
            || N(b, 344, 4) > 64 || N(b, 24, 4) < 500 || N(b, 24, 4) > 60000
            || N(b, 32, 4) > 100000 || N(b, 28, 4) == 0 || N(b, 40, 8) == 0
            || N(b, 48, 8) > N(b, 40, 8) || N(b, 64, 8) > N(b, 56, 8))
            throw new InvalidFrameException();
        Sequence = N(b, 8, 8);
        Timestamp = DateTimeOffset.FromUnixTimeMilliseconds((long)Math.Min(N(b, 16, 8), (ulong)long.MaxValue / 2));
        Interval = N(b, 24, 4) / 1000.0;
        Cores = (int)N(b, 28, 4); Cpu = N(b, 32, 4) / 1000.0; ProcessCount = (int)N(b, 36, 4);
        MemoryTotal = N(b, 40, 8); MemoryAvailable = N(b, 48, 8); SwapTotal = N(b, 56, 8); SwapFree = N(b, 64, 8);
        Rx = N(b, 72, 8); Tx = N(b, 80, 8); DiskRead = N(b, 88, 8); DiskWrite = N(b, 96, 8);
        FsTotal = N(b, 104, 8); FsAvailable = N(b, 112, 8); Uptime = N(b, 120, 8);
        Load = [N(b, 128, 4) / 1000.0, N(b, 132, 4) / 1000.0, N(b, 136, 4) / 1000.0];
        Ready = (N(b, 140, 4) & 1) != 0; CollectMicros = N(b, 144, 8); Hostname = Str(b, 152, 64);
        int count = (int)N(b, 344, 4);
        var raw = new ushort[count];
        for (int i = 0; i < count; i++) raw[i] = (ushort)N(b, 216 + i * 2, 2);
        if (raw.Any(v => (version == 2 ? v & 0x3fff : v) > 10000)) throw new InvalidFrameException();
        if (version == 2 && (N(b, 380, 2) > 64 || N(b, 382, 2) > 64)) throw new InvalidFrameException();
        CoreUsage = raw.Select(v => (version == 2 ? v & 0x3fff : v) / 100.0).ToArray();
        CoreKinds = raw.Select(v => version == 2 ? (CoreKind)(v >> 14) : CoreKind.Unknown).ToArray();
        PerformanceCores = version == 2 ? (int)N(b, 380, 2) : 0;
        EfficiencyCores = version == 2 ? (int)N(b, 382, 2) : 0;
        User = N(b, 348, 4) / 1000.0; System = N(b, 352, 4) / 1000.0;
        MemoryFree = N(b, 356, 8); Cached = N(b, 364, 8); Buffers = N(b, 372, 8);
        var processes = new RemoteProcess[10];
        for (int i = 0; i < 10; i++)
        {
            int o = 384 + i * 64;
            processes[i] = new RemoteProcess((uint)N(b, o, 4), N(b, o + 4, 4) / 1000.0, N(b, o + 8, 8), N(b, o + 16, 8), Str(b, o + 24, 40));
        }
        TopCpu = processes[..5].Where(p => p.Pid != 0).ToArray();
        TopMemory = processes[5..].Where(p => p.Pid != 0).ToArray();
    }
}

/// TCP can split or coalesce frames at any byte; never assume read boundaries.
public sealed class FrameDecoder
{
    private readonly byte[] buffer = new byte[Snapshot.Size];
    private int filled;

    public List<Snapshot> Append(ReadOnlySpan<byte> data)
    {
        var frames = new List<Snapshot>();
        while (!data.IsEmpty)
        {
            int take = Math.Min(Snapshot.Size - filled, data.Length);
            data[..take].CopyTo(buffer.AsSpan(filled));
            filled += take; data = data[take..];
            if (filled == Snapshot.Size)
            {
                filled = 0;
                frames.Add(new Snapshot(buffer));
            }
        }
        return frames;
    }
}

public static class Format
{
    public static string Bytes(ulong value)
    {
        string[] units = ["B", "KiB", "MiB", "GiB", "TiB"];
        double n = value; int i = 0;
        while (n >= 1024 && i < units.Length - 1) { n /= 1024; i++; }
        return n < 10 && i > 0 ? $"{n:0.00} {units[i]}" : $"{n:0} {units[i]}";
    }
    public static string Percent(double n) => $"{n:0}%";
    public static string Uptime(ulong s) => $"{s / 86400}d {s % 86400 / 3600}h {s % 3600 / 60}m";
}
