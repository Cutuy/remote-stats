// Latest-wins hand-off from the network thread to the UI thread.
// Pure .NET, no WinUI types: shared with the cross-platform test project.
namespace RemoteStats;

/// Everything the window shows, copied out of the mailbox in one piece.
public sealed record Reading(
    Snapshot? Latest, double[] CpuHistory, double[] RamHistory, string Status, bool Connected,
    DateTimeOffset ReceivedAt, TimeSpan Lag, long Coalesced)
{
    /// How old the shown sample is: time since it arrived plus how late it arrived.
    public TimeSpan Age(DateTimeOffset now) => now - ReceivedAt + Lag;

    /// No fresh sample for 2.5 intervals (at least interval + 3 s): network or collector stalled.
    public bool IsStale(DateTimeOffset now) =>
        Connected && Latest is { } s && Age(now) > TimeSpan.FromSeconds(Math.Max(s.Interval * 2.5, s.Interval + 3));
}

/// A mailbox, not a queue: posting overwrites what the UI has not taken yet, and the UI
/// is woken at most once per pending change. However far the UI falls behind (busy,
/// hidden, a modal dialog), its dispatcher queue never holds more than one callback and
/// it always renders the newest sample. History is a fixed ring, so nothing grows.
public sealed class SampleMailbox(int historyLength = 90)
{
    private const int OffsetWindow = 30;
    private readonly object gate = new();
    private readonly Queue<double> cpu = new(), ram = new();
    private readonly Queue<TimeSpan> offsets = new(); // local receive time − sample time
    private Snapshot? latest;
    private string status = "";
    private bool connected, dirty, wakePending, unread;
    private DateTimeOffset receivedAt;
    private TimeSpan lag;
    private int generation;
    private long coalesced;

    /// Raised on the posting thread when the UI should call Take(); never twice before a Take().
    public event Action? Wake;

    public int Generation { get { lock (gate) return generation; } }

    /// Starts a new connection (or idles with a status): earlier generations' posts are ignored.
    public int Begin(string message)
    {
        int gen;
        lock (gate)
        {
            gen = ++generation;
            latest = null; connected = false; unread = false; lag = TimeSpan.Zero;
            cpu.Clear(); ram.Clear(); offsets.Clear();
            status = message;
        }
        Signal();
        return gen;
    }

    public void Post(int gen, Snapshot frame, DateTimeOffset now)
    {
        lock (gate)
        {
            if (gen != generation) return;
            if (latest is { } old && frame.Sequence <= old.Sequence)
            {
                cpu.Clear(); ram.Clear(); offsets.Clear(); // collector restarted
            }
            if (frame.Ready)
            {
                Push(cpu, frame.Cpu);
                Push(ram, frame.MemoryPercent);
            }
            // Clock skew between hosts cancels out: lag is this frame's offset above the
            // smallest recent offset, i.e. how much later than the quickest delivery it came.
            var offset = now - frame.Timestamp;
            offsets.Enqueue(offset);
            while (offsets.Count > OffsetWindow) offsets.Dequeue();
            lag = offset - offsets.Min();
            if (unread) coalesced++;
            latest = frame; connected = true; receivedAt = now; unread = true;
        }
        Signal();
    }

    public void Fail(int gen, string message)
    {
        lock (gate)
        {
            if (gen != generation) return;
            status = message; connected = false;
        }
        Signal();
    }

    /// The newest state if anything changed since the last call, otherwise null.
    public Reading? Take()
    {
        lock (gate)
        {
            wakePending = false;
            if (!dirty) return null;
            dirty = false; unread = false;
            return new Reading(latest, [.. cpu], [.. ram], status, connected, receivedAt, lag, coalesced);
        }
    }

    private void Push(Queue<double> history, double value)
    {
        history.Enqueue(value);
        while (history.Count > historyLength) history.Dequeue();
    }

    private void Signal()
    {
        bool wake;
        lock (gate)
        {
            dirty = true;
            wake = !wakePending;
            wakePending = true;
        }
        if (wake) Wake?.Invoke();
    }
}
