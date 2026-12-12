using System.Diagnostics;

namespace Sanyappc.Extensions.RabbitMq.Tests;

public sealed class SemanticConventionTests
{
    private const string ProcessDuration = "messaging.process.duration";
    private const string DestinationTag = "messaging.destination.name";
    private const string SchemaUrl = "https://opentelemetry.io/schemas/1.45.0";

    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);

    [Fact]
    public async Task AMeasurementNamesTheSystemAndTheRoutingKeyAsTheConventionsDo()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await Broker.SkipUnlessRunningAsync(cancellationToken);
        await using ConsumerUnderTest consumer = await ConsumerUnderTest.StartAsync<InboxProcessor>(Patience, cancellationToken);
        using Measurements processed = new(ProcessDuration, DestinationTag, consumer.Queue);

        await Broker.PublishAsync(consumer.Queue, "hello", cancellationToken);

        Measurement measurement = await processed.NextAsync(Patience, cancellationToken);
        Assert.Equal("rabbitmq", measurement.Tags["messaging.system.name"]);
        Assert.Equal(consumer.Queue, measurement.Tags["rabbitmq.destination.routing_key"]);
        Assert.DoesNotContain("messaging.system", measurement.Tags.Keys);
        Assert.DoesNotContain("messaging.rabbitmq.destination.routing_key", measurement.Tags.Keys);
        Assert.Equal(SchemaUrl, measurement.SchemaUrl);
    }

    [Fact]
    public async Task AProcessSpanNamesTheSystemTheRoutingKeyAndTheDeliveryTagAsTheConventionsDo()
    {
        CancellationToken cancellationToken = TestContext.Current.CancellationToken;
        await Broker.SkipUnlessRunningAsync(cancellationToken);
        await using ConsumerUnderTest consumer = await ConsumerUnderTest.StartAsync<InboxProcessor>(Patience, cancellationToken);
        TaskCompletionSource<Activity> processed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        using ActivityListener listener = new()
        {
            ShouldListenTo = activitySource => activitySource.Name == RabbitMqTelemetry.ActivitySourceName,
            Sample = (ref ActivityCreationOptions<ActivityContext> options) => ActivitySamplingResult.AllData,
            ActivityStopped = activity =>
            {
                if (Equals(activity.GetTagItem(DestinationTag), consumer.Queue))
                    processed.TrySetResult(activity);
            }
        };
        ActivitySource.AddActivityListener(listener);

        await Broker.PublishAsync(consumer.Queue, "hello", cancellationToken);

        Activity span = await processed.Task.WaitAsync(Patience, cancellationToken);
        Assert.Equal("rabbitmq", span.GetTagItem("messaging.system.name"));
        Assert.Equal(consumer.Queue, span.GetTagItem("rabbitmq.destination.routing_key"));
        Assert.Equal(1UL, span.GetTagItem("rabbitmq.message.delivery_tag"));
        Assert.Null(span.GetTagItem("messaging.system"));
        Assert.Null(span.GetTagItem("messaging.rabbitmq.destination.routing_key"));
        Assert.Null(span.GetTagItem("messaging.rabbitmq.message.delivery_tag"));
        Assert.Equal(SchemaUrl, span.Source.TelemetrySchemaUrl);
    }
}
