using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;

namespace Sanyappc.Extensions.RabbitMq.Tests;

file readonly record struct Segment(long ReadAt, byte[] Bytes);

// Relays AMQP between the client and the broker so a test can drop every live connection the way a network does:
// the client reads end of stream, exactly what production logged.
internal sealed class SeverableProxy : IAsyncDisposable
{
    private readonly TcpListener listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource stopping = new();
    private readonly List<TcpClient> connections = [];
    private readonly string brokerHostname;
    private readonly int brokerPort;
    private readonly TimeSpan latency;
    private readonly Task accepting;
    private volatile bool refusing;

    public SeverableProxy(string brokerHostname, int brokerPort, TimeSpan latency)
    {
        this.brokerHostname = brokerHostname;
        this.brokerPort = brokerPort;
        this.latency = latency;
        listener.Start();
        accepting = AcceptAsync();
    }

    public int Port => ((IPEndPoint)listener.LocalEndpoint).Port;

    // Every segment arrives the latency late, as on a distant link: one that waited for the segment before it would turn requests sent together into a queue.
    private async Task PumpAsync(NetworkStream from, NetworkStream to, CancellationToken cancellationToken)
    {
        Channel<Segment> inTransit = Channel.CreateUnbounded<Segment>();
        byte[] buffer = new byte[64 * 1024];

        async Task DeliverAsync()
        {
            try
            {
                await foreach (Segment segment in inTransit.Reader.ReadAllAsync(cancellationToken))
                {
                    TimeSpan remaining = latency - Stopwatch.GetElapsedTime(segment.ReadAt);
                    if (remaining > TimeSpan.Zero)
                        await Task.Delay(remaining, cancellationToken);

                    await to.WriteAsync(segment.Bytes, cancellationToken);
                }
            }
            catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
            {
            }
        }

        Task delivering = DeliverAsync();

        try
        {
            while (true)
            {
                int read = await from.ReadAsync(buffer, cancellationToken);
                if (read == 0)
                    break;

                inTransit.Writer.TryWrite(new Segment(Stopwatch.GetTimestamp(), buffer.AsSpan(0, read).ToArray()));
            }
        }
        catch (Exception exception) when (exception is OperationCanceledException or IOException or ObjectDisposedException)
        {
        }

        inTransit.Writer.TryComplete();
        await delivering;
    }

    private async Task AcceptAsync()
    {
        try
        {
            while (true)
            {
                TcpClient client = await listener.AcceptTcpClientAsync(stopping.Token);
                if (refusing)
                {
                    client.Dispose();
                    continue;
                }

                _ = RelayAsync(client);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private async Task RelayAsync(TcpClient client)
    {
        TcpClient broker = new();
        lock (connections)
        {
            connections.Add(client);
            connections.Add(broker);
        }

        try
        {
            await broker.ConnectAsync(brokerHostname, brokerPort, stopping.Token);
            NetworkStream clientStream = client.GetStream();
            NetworkStream brokerStream = broker.GetStream();

            await Task.WhenAny(
                PumpAsync(clientStream, brokerStream, stopping.Token),
                PumpAsync(brokerStream, clientStream, stopping.Token));
        }
        catch (Exception exception) when (exception is OperationCanceledException or SocketException or IOException or ObjectDisposedException)
        {
        }
        finally
        {
            client.Dispose();
            broker.Dispose();
        }
    }

    public void Sever()
    {
        lock (connections)
        {
            foreach (TcpClient connection in connections)
                connection.Dispose();

            connections.Clear();
        }
    }

    public void Refuse() => refusing = true;

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        await accepting;
        listener.Dispose();
        Sever();
        stopping.Dispose();
    }
}
