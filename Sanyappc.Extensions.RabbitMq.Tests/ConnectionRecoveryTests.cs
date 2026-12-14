using System.Diagnostics;

using Microsoft.Extensions.Logging;

using RabbitMQ.Client;

namespace Sanyappc.Extensions.RabbitMq.Tests;

public sealed class ConnectionRecoveryTests
{
    private const string RecoveryDuration = "sanyappc.rabbitmq.connection.recovery.duration";
    private const string ServerPortTag = "server.port";
    private const int ChannelShutDownEvent = 42;
    private const int ConsumeResumedEvent = 47;
    private const int ConsumerCount = 30;
    private const int HeldChannelCount = 5;

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan LinkLatency = TimeSpan.FromMilliseconds(50);

    // Thirty consumers attaching together are back 2 s after the drop on this link; one after another, as the client recovers them, they need 9 s or more.
    private static readonly TimeSpan TogetherWithin = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(10);

    private static async Task UntilAsync(Func<bool> condition, CancellationToken cancellationToken)
    {
        using CancellationTokenSource deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(Patience);

        while (!condition())
            await Task.Delay(PollInterval, deadline.Token);
    }

    [Fact]
    public async Task AConsumerKeepsConsumingAfterItsConnectionDrops()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await Broker.SkipUnlessRunningAsync(cancellationToken);
        await using ConsumerUnderTest consumer = await ConsumerUnderTest.StartAsync<InboxProcessor>(Patience, cancellationToken);

        await Broker.PublishAsync(consumer.Queue, "before", cancellationToken);
        await consumer.Inbox.WaitForAsync("before", Patience, cancellationToken);

        consumer.Proxy.Sever();
        await Broker.PublishAsync(consumer.Queue, "after", cancellationToken);

        await consumer.Inbox.WaitForAsync("after", Patience, cancellationToken);
        Assert.False(consumer.Consuming.IsCompleted);
    }

    [Fact]
    public async Task EveryRecoveryIsMeasured()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await Broker.SkipUnlessRunningAsync(cancellationToken);
        await using ConsumerUnderTest consumer = await ConsumerUnderTest.StartAsync<InboxProcessor>(Patience, cancellationToken);
        using Measurements recoveries = new(RecoveryDuration, ServerPortTag, consumer.Proxy.Port);

        await Broker.PublishAsync(consumer.Queue, "before", cancellationToken);
        await consumer.Inbox.WaitForAsync("before", Patience, cancellationToken);
        consumer.Proxy.Sever();

        Measurement recovery = await recoveries.NextAsync(Patience, cancellationToken);

        // At least the one-second interval the client waits before its first reconnect attempt.
        Assert.InRange(recovery.Value, 0.9, Patience.TotalSeconds);
    }

    [Fact]
    public async Task AConsumerGivesUpWhenItsConnectionStaysDown()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await Broker.SkipUnlessRunningAsync(cancellationToken);
        await using ConsumerUnderTest consumer = await ConsumerUnderTest.StartAsync<InboxProcessor>(TimeSpan.FromSeconds(3), cancellationToken);

        await Broker.PublishAsync(consumer.Queue, "before", cancellationToken);
        await consumer.Inbox.WaitForAsync("before", Patience, cancellationToken);

        consumer.Proxy.Refuse();
        consumer.Proxy.Sever();

        RabbitMqUnavailableException failure = await Assert.ThrowsAsync<RabbitMqUnavailableException>(
            () => consumer.Consuming.WaitAsync(Patience, cancellationToken));

        Assert.Contains("was not recovered within", failure.Message);
    }

    [Fact]
    public async Task AChannelTheBrokerClosesAloneFailsAtOnce()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await Broker.SkipUnlessRunningAsync(cancellationToken);
        await using ConsumerUnderTest consumer = await ConsumerUnderTest.StartAsync<DoubleAckingProcessor>(TimeSpan.FromMinutes(1), cancellationToken);

        await Broker.PublishAsync(consumer.Queue, "acked twice", cancellationToken);

        // Far inside the recovery timeout: waiting for a recovery that never comes would take the whole minute.
        RabbitMqUnavailableException failure = await Assert.ThrowsAsync<RabbitMqUnavailableException>(
            () => consumer.Consuming.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken));

        Assert.Contains("shut down unexpectedly", failure.Message);
    }

    [Fact]
    public async Task ConsumersOfOneConnectionResumeTogether()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await Broker.SkipUnlessRunningAsync(cancellationToken);
        await using ConsumerUnderTest consumers = await ConsumerUnderTest.StartAsync<InboxProcessor>(Patience, ConsumerCount, LinkLatency, cancellationToken);

        await Task.WhenAll(consumers.Queues.Select(queue => Broker.PublishAsync(queue, $"before {queue}", cancellationToken)));
        await consumers.Inbox.WaitForAllAsync(consumers.Queues.Select(queue => $"before {queue}"), Patience, cancellationToken);

        long severedAt = Stopwatch.GetTimestamp();
        consumers.Proxy.Sever();
        await Task.WhenAll(consumers.Queues.Select(queue => Broker.PublishAsync(queue, $"after {queue}", cancellationToken)));

        await consumers.Inbox.WaitForAllAsync(consumers.Queues.Select(queue => $"after {queue}"), Patience, cancellationToken);
        TimeSpan resumedAfter = Stopwatch.GetElapsedTime(severedAt);

        Assert.InRange(resumedAfter, TimeSpan.Zero, TogetherWithin);
        Assert.False(consumers.Consuming.IsCompleted);

        foreach (string queue in consumers.Queues)
            Assert.Equal(1u, await Broker.CountConsumersAsync(queue, cancellationToken));

        Assert.Equal(
            ConsumerCount,
            consumers.Logs.GetSnapshot().Count(record => record.Id.Id == ConsumeResumedEvent && record.Level == LogLevel.Information));
    }

    [Fact]
    public async Task AConsumerKeepsConsumingWhenItsConnectionDropsAgainWhileItResumes()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await Broker.SkipUnlessRunningAsync(cancellationToken);
        await using ConsumerUnderTest consumer = await ConsumerUnderTest.StartAsync<InboxProcessor>(Patience, 1, LinkLatency, cancellationToken);
        using Measurements recoveries = new(RecoveryDuration, ServerPortTag, consumer.Proxy.Port);

        await Broker.PublishAsync(consumer.Queue, "before", cancellationToken);
        await consumer.Inbox.WaitForAsync("before", Patience, cancellationToken);
        consumer.Proxy.Sever();

        // The connection is back and the consumer has four round trips of attaching ahead of it.
        await recoveries.NextAsync(Patience, cancellationToken);
        consumer.Proxy.Sever();
        await Broker.PublishAsync(consumer.Queue, "after", cancellationToken);

        Task received = consumer.Inbox.WaitForAsync("after", Patience, cancellationToken);
        await await Task.WhenAny(received, consumer.Consuming);
        Assert.False(consumer.Consuming.IsCompleted);
    }

    [Fact]
    public async Task TheWaitForAConnectionOutlastsTheReopeningOfItsChannels()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await Broker.SkipUnlessRunningAsync(cancellationToken);
        await using ConsumerUnderTest consumer = await ConsumerUnderTest.StartAsync<InboxProcessor>(Patience, 1, LinkLatency, cancellationToken);
        IRabbitMqChannelFactory channelFactory = consumer.ChannelFactory;

        List<IChannel> heldChannels = [];
        for (int held = 0; held < HeldChannelCount; held++)
            heldChannels.Add(await channelFactory.CreateChannelAsync(cancellationToken));

        consumer.Proxy.Sever();
        await UntilAsync(() => !channelFactory.IsConnectionOpen, cancellationToken);

        // Open again, with two round trips a held channel still ahead of the client.
        await UntilAsync(() => channelFactory.IsConnectionOpen, cancellationToken);
        await channelFactory.WaitForConnectionAsync(cancellationToken).WaitAsync(Patience, cancellationToken);

        Assert.All(heldChannels, heldChannel => Assert.True(heldChannel.IsOpen));

        foreach (IChannel heldChannel in heldChannels)
            await heldChannel.DisposeAsync();
    }

    [Fact]
    public async Task AMessageStillBeingProcessedWhenTheConnectionDropsIsDeliveredAgain()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await Broker.SkipUnlessRunningAsync(cancellationToken);
        await using ConsumerUnderTest consumer = await ConsumerUnderTest.StartAsync<HoldingProcessor>(Patience, cancellationToken);

        await Broker.PublishAsync(consumer.Queue, "held", cancellationToken);
        await consumer.Hold.WaitForEntryAsync(Patience, cancellationToken);
        consumer.Proxy.Sever();
        await UntilAsync(() => consumer.Logs.GetSnapshot().Any(record => record.Id.Id == ChannelShutDownEvent), cancellationToken);

        // The client starts to reconnect only once this delivery returns, and its acknowledgement then fails on the channel that is gone.
        consumer.Hold.Release();

        await consumer.Inbox.WaitForAsync("held", Patience, cancellationToken);
        Assert.Equal(2, consumer.Hold.EntryCount);
        Assert.False(consumer.Consuming.IsCompleted);
    }
}
