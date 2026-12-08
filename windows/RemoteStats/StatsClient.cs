using System.Net.Sockets;

namespace RemoteStats;

/// Direct TCP reader for the collector (intended for a Tailscale address).
/// One connection, a 4 KiB buffer, exponential reconnect backoff (1-30 s), and
/// a stall timeout so a silently dead path is noticed within a few intervals.
public sealed class StatsClient : IDisposable
{
    private CancellationTokenSource? run;

    public event Action<Snapshot>? Received;
    public event Action<string>? StatusChanged;

    public void Start(string host, int port)
    {
        Stop();
        var cts = new CancellationTokenSource();
        run = cts;
        _ = Task.Run(() => LoopAsync(host, port, cts.Token));
    }

    public void Stop()
    {
        run?.Cancel();
        run?.Dispose();
        run = null;
    }

    private async Task LoopAsync(string host, int port, CancellationToken token)
    {
        var delay = TimeSpan.FromSeconds(1);
        var buffer = new byte[4096];
        while (!token.IsCancellationRequested)
        {
            try
            {
                using var tcp = new TcpClient { NoDelay = true, ReceiveBufferSize = 8192 };
                tcp.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.KeepAlive, true);
                StatusChanged?.Invoke("Connecting…");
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
                    foreach (var frame in decoder.Append(buffer.AsSpan(0, count)))
                    {
                        stall = TimeSpan.FromSeconds(Math.Max(10, frame.Interval * 3));
                        delay = TimeSpan.FromSeconds(1);
                        Received?.Invoke(frame);
                    }
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (OperationCanceledException) { StatusChanged?.Invoke($"Timed out connecting to {host}:{port}"); }
            catch (Exception e) when (e is SocketException or IOException or InvalidFrameException)
            {
                StatusChanged?.Invoke(e.Message);
            }
            try { await Task.Delay(delay, token); } catch (OperationCanceledException) { return; }
            delay = TimeSpan.FromSeconds(Math.Min(30, delay.TotalSeconds * 2));
        }
    }

    public void Dispose() => Stop();
}
