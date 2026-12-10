using System.Net.Sockets;

namespace RemoteStats;

/// Direct TCP reader for the collector (intended for a Tailscale address).
/// One connection, a small receive buffer, exponential reconnect backoff (1-30 s), and
/// a stall timeout so a silently dead path is noticed within a few intervals.
/// Results go to a latest-wins mailbox; nothing is queued for the UI.
public sealed class StatsClient : IDisposable
{
    private CancellationTokenSource? run;

    public SampleMailbox Mailbox { get; } = new();

    public void Start(string host, int port)
    {
        Cancel();
        int gen = Mailbox.Begin("Connecting…");
        var cts = new CancellationTokenSource();
        run = cts;
        _ = Task.Run(() => LoopAsync(host, port, gen, cts.Token));
    }

    /// Disconnects and shows a status instead of data.
    public void Stop(string status)
    {
        Cancel();
        Mailbox.Begin(status);
    }

    private void Cancel()
    {
        run?.Cancel();
        run?.Dispose();
        run = null;
    }

    private async Task LoopAsync(string host, int port, int gen, CancellationToken token)
    {
        var delay = TimeSpan.FromSeconds(1);
        var buffer = new byte[4096];
        while (!token.IsCancellationRequested)
        {
            try
            {
                // 4 KiB: at most a few frames can wait in our own kernel buffer. The collector
                // sends only when its previous frame was acknowledged, so the link holds no backlog.
                using var tcp = new TcpClient { NoDelay = true, ReceiveBufferSize = 4096 };
                tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                Mailbox.Fail(gen, "Connecting…");
                using (var connect = CancellationTokenSource.CreateLinkedTokenSource(token))
                {
                    connect.CancelAfter(TimeSpan.FromSeconds(8));
                    await tcp.ConnectAsync(host, port, connect.Token);
                }
                var stream = tcp.GetStream();
                var decoder = new FrameDecoder();
                var stall = TimeSpan.FromSeconds(10);
                while (!token.IsCancellationRequested)
                {
                    using var read = CancellationTokenSource.CreateLinkedTokenSource(token);
                    read.CancelAfter(stall);
                    int count;
                    try { count = await stream.ReadAsync(buffer, read.Token); }
                    catch (OperationCanceledException) when (!token.IsCancellationRequested)
                    {
                        throw new IOException("No data for " + (int)stall.TotalSeconds + " s");
                    }
                    if (count == 0) throw new IOException("Collector closed the connection");
                    var now = DateTimeOffset.UtcNow;
                    foreach (var frame in decoder.Append(buffer.AsSpan(0, count)))
                    {
                        stall = TimeSpan.FromSeconds(Math.Max(10, frame.Interval * 3));
                        delay = TimeSpan.FromSeconds(1);
                        Mailbox.Post(gen, frame, now);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { Mailbox.Fail(gen, $"Timed out connecting to {host}:{port}"); }
            catch (Exception e) when (e is SocketException or IOException or InvalidFrameException)
            {
                Mailbox.Fail(gen, e.Message);
            }
            try { await Task.Delay(delay, token); } catch (OperationCanceledException) { return; }
            delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
        }
    }

    public void Dispose() => Cancel();
}
