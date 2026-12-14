using System.Net;

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Testing;

namespace Sanyappc.Extensions.RabbitMq.Tests;

internal sealed class ConsumerUnderTest : IAsyncDisposable
{
    private static readonly TimeSpan RecoveryInterval = TimeSpan.FromSeconds(1);

    private readonly ServiceProvider provider;
    private readonly CancellationTokenSource stopping;

    private ConsumerUnderTest(IReadOnlyList<string> queues, SeverableProxy proxy, ServiceProvider provider, CancellationTokenSource stopping, Task consuming)
    {
        Queues = queues;
        Proxy = proxy;
        this.provider = provider;
        this.stopping = stopping;
        Consuming = consuming;
    }

    public IReadOnlyList<string> Queues { get; }

    public string Queue => Queues[0];

    public SeverableProxy Proxy { get; }

    public Inbox Inbox => provider.GetRequiredService<Inbox>();

    public Hold Hold => provider.GetRequiredService<Hold>();

    public FakeLogCollector Logs => provider.GetRequiredService<FakeLogCollector>();

    public IRabbitMqChannelFactory ChannelFactory => provider.GetRequiredService<IRabbitMqChannelFactory>();

    public Task Consuming { get; }

    public static Task<ConsumerUnderTest> StartAsync<TProcessor>(TimeSpan recoveryTimeout, CancellationToken cancellationToken)
        where TProcessor : class, IRabbitMqMessageProcessingService
    {
        return StartAsync<TProcessor>(recoveryTimeout, 1, TimeSpan.Zero, cancellationToken);
    }

    // Every consumer shares the one connection, as the consumers of a host do.
    public static async Task<ConsumerUnderTest> StartAsync<TProcessor>(TimeSpan recoveryTimeout, int consumerCount, TimeSpan linkLatency, CancellationToken cancellationToken)
        where TProcessor : class, IRabbitMqMessageProcessingService
    {
        string[] queues = [.. Enumerable.Range(0, consumerCount).Select(_ => $"recovery-{Guid.NewGuid():N}")];

        // Declared up front, so a message published before the consumer attaches waits instead of being dropped as unroutable.
        foreach (string queue in queues)
            await Broker.DeclareQueueAsync(queue, cancellationToken);

        SeverableProxy proxy = new(Broker.Hostname, Broker.Port, linkLatency);

        ServiceCollection services = new();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Trace).AddFakeLogging());
        services.AddSingleton<Inbox>();
        services.AddSingleton<Hold>();
        services.AddScoped<TProcessor>();
        services.AddRabbitMqService(options =>
        {
            options.Hostname = IPAddress.Loopback.ToString();
            options.Port = proxy.Port;
            options.Username = Broker.Username;
            options.Password = Broker.Password;
            options.RecoveryInterval = RecoveryInterval;
            options.RecoveryTimeout = recoveryTimeout;
        });

        ServiceProvider provider = services.BuildServiceProvider();
        CancellationTokenSource stopping = new();
        Task consuming = Task.WhenAll(queues.Select(queue => provider.GetRequiredService<IRabbitMqConsumeService>().ConsumeAsync<TProcessor>(queue, stopping.Token)));

        return new ConsumerUnderTest(queues, proxy, provider, stopping, consuming);
    }

    public async ValueTask DisposeAsync()
    {
        await stopping.CancelAsync();
        await Consuming.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        await provider.DisposeAsync();
        await Proxy.DisposeAsync();

        foreach (string queue in Queues)
            await Broker.DeleteQueueAsync(queue);

        stopping.Dispose();
    }
}
