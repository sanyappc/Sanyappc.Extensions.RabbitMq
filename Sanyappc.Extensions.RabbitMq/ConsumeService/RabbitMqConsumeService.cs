using System.Diagnostics;

using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

using RabbitMQ.Client;
using RabbitMQ.Client.Events;

namespace Sanyappc.Extensions.RabbitMq;

file readonly record struct ChannelShutdown(ShutdownEventArgs Reason, bool ConnectionOpen);

internal partial class RabbitMqConsumeService(ILogger<RabbitMqConsumeService> logger, IRabbitMqChannelFactory rabbitMqChannelFactory, IServiceScopeFactory serviceScopeFactory, IOptions<RabbitMqOptions> rabbitMqOptions) : IRabbitMqConsumeService
{
    private readonly ILogger<RabbitMqConsumeService> logger = logger;
    private readonly IRabbitMqChannelFactory rabbitMqChannelFactory = rabbitMqChannelFactory;
    private readonly IServiceScopeFactory serviceScopeFactory = serviceScopeFactory;
    private readonly IOptions<RabbitMqOptions> rabbitMqOptions = rabbitMqOptions;

    [LoggerMessage(EventId = 40, Level = LogLevel.Debug, Message = "Received message from queue {messaging.destination.name}")]
    private static partial void LogMessageReceived(ILogger logger, [TagName("messaging.destination.name")] string queue);

    [LoggerMessage(EventId = 41, Level = LogLevel.Error, Message = "Error processing message from queue {messaging.destination.name}")]
    private static partial void LogMessageProcessingError(ILogger logger, [TagName("messaging.destination.name")] string queue, Exception exception);

    // Information: one line per consumer for a loss the connection already reported as a warning.
    [LoggerMessage(EventId = 42, Level = LogLevel.Information, Message = "Channel shut down unexpectedly: {sanyappc.rabbitmq.shutdown.reason}")]
    private static partial void LogChannelShutdown(ILogger logger, [TagName("sanyappc.rabbitmq.shutdown.reason")] string reason);

    [LoggerMessage(EventId = 43, Level = LogLevel.Error, Message = "RabbitMQ broker unavailable while consuming from queue {messaging.destination.name}")]
    private static partial void LogConsumeFailed(ILogger logger, [TagName("messaging.destination.name")] string queue, Exception exception);

    [LoggerMessage(EventId = 44, Level = LogLevel.Debug, Message = "Received RPC message from queue {messaging.destination.name}")]
    private static partial void LogRpcMessageReceived(ILogger logger, [TagName("messaging.destination.name")] string queue);

    [LoggerMessage(EventId = 45, Level = LogLevel.Error, Message = "Error processing RPC message from queue {messaging.destination.name}")]
    private static partial void LogRpcMessageProcessingError(ILogger logger, [TagName("messaging.destination.name")] string queue, Exception exception);

    [LoggerMessage(EventId = 46, Level = LogLevel.Error, Message = "RabbitMQ broker unavailable while consuming RPC from queue {messaging.destination.name}")]
    private static partial void LogRpcConsumeFailed(ILogger logger, [TagName("messaging.destination.name")] string queue, Exception exception);

    // Information: the connection's own recovery line comes before the consumers are back, so this is the one that says a queue is consumed again.
    [LoggerMessage(EventId = 47, Level = LogLevel.Information, Message = "Resumed consuming from queue {messaging.destination.name} after the connection recovered")]
    private static partial void LogConsumeResumed(ILogger logger, [TagName("messaging.destination.name")] string queue);

    private static RabbitMqUnavailableException ChannelShutDownUnexpectedly(string consuming, string queue, ShutdownEventArgs reason) =>
        new($"RabbitMQ channel shut down unexpectedly while {consuming} from queue '{queue}': {reason.ReplyText}");

    private async Task<IChannel> AttachAsync(string queue, Func<IChannel, IAsyncBasicConsumer> createConsumer, CancellationToken cancellationToken)
    {
        IChannel channel = await rabbitMqChannelFactory.CreateChannelAsync(cancellationToken)
            .ConfigureAwait(false);

        try
        {
            await channel.QueueDeclareAsync(queue, true, false, false, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            await channel.BasicConsumeAsync(queue, false, createConsumer(channel), cancellationToken)
               .ConfigureAwait(false);

            return channel;
        }
        catch
        {
            await channel.DisposeAsync()
                .ConfigureAwait(false);

            throw;
        }
    }

    private async Task<IChannel> ReattachAsync(string queue, string consuming, Func<IChannel, IAsyncBasicConsumer> createConsumer, ShutdownEventArgs connectionLoss, CancellationToken cancellationToken)
    {
        TimeSpan recoveryTimeout = rabbitMqOptions.Value.RecoveryTimeout;

        using CancellationTokenSource recoveryDeadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        recoveryDeadline.CancelAfter(recoveryTimeout);

        try
        {
            while (true)
            {
                await rabbitMqChannelFactory.WaitForConnectionAsync(recoveryDeadline.Token)
                    .ConfigureAwait(false);

                try
                {
                    return await AttachAsync(queue, createConsumer, recoveryDeadline.Token)
                        .ConfigureAwait(false);
                }
                // Lost again before this consumer was back: the next recovery falls under the same deadline.
                catch (Exception) when (!recoveryDeadline.IsCancellationRequested && !rabbitMqChannelFactory.IsConnectionOpen)
                {
                }
            }
        }
        catch (OperationCanceledException) when (recoveryDeadline.IsCancellationRequested && !cancellationToken.IsCancellationRequested)
        {
            throw new RabbitMqUnavailableException(
                $"RabbitMQ connection was not recovered within {recoveryTimeout} after the channel shut down while {consuming} from queue '{queue}': {connectionLoss.ReplyText}");
        }
    }

    private async Task ConsumeUntilClosedAsync(string queue, string consuming, Func<IChannel, IAsyncBasicConsumer> createConsumer, CancellationToken cancellationToken)
    {
        async Task<ChannelShutdown> WaitForShutdownAsync(IChannel attached)
        {
            TaskCompletionSource<ChannelShutdown> shutdown = new(TaskCreationOptions.RunContinuationsAsynchronously);

            Task OnShutdownAsync(object? sender, ShutdownEventArgs reason)
            {
                // Read now: by the time the loop sees this shutdown, the recovery may already have reopened the connection.
                shutdown.TrySetResult(new ChannelShutdown(reason, rabbitMqChannelFactory.IsConnectionOpen));
                return Task.CompletedTask;
            }

            attached.ChannelShutdownAsync += OnShutdownAsync;

            try
            {
                return await shutdown.Task.WaitAsync(cancellationToken)
                    .ConfigureAwait(false);
            }
            finally
            {
                attached.ChannelShutdownAsync -= OnShutdownAsync;
            }
        }

        IChannel channel = await AttachAsync(queue, createConsumer, cancellationToken)
            .ConfigureAwait(false);

        try
        {
            while (true)
            {
                ChannelShutdown shutdown = await WaitForShutdownAsync(channel)
                    .ConfigureAwait(false);

                if (shutdown.Reason.Initiator == ShutdownInitiator.Application)
                    return;

                LogChannelShutdown(logger, shutdown.Reason.ReplyText);

                // A channel the broker closed on its own answers something this consumer did, which a new channel would only repeat.
                if (shutdown.ConnectionOpen)
                    throw ChannelShutDownUnexpectedly(consuming, queue, shutdown.Reason);

                // Before the client reconnects: it reopens every channel it still holds, one at a time.
                await channel.DisposeAsync()
                    .ConfigureAwait(false);

                channel = await ReattachAsync(queue, consuming, createConsumer, shutdown.Reason, cancellationToken)
                    .ConfigureAwait(false);

                LogConsumeResumed(logger, queue);
            }
        }
        finally
        {
            await channel.DisposeAsync()
                .ConfigureAwait(false);
        }
    }

    public async Task ConsumeAsync<T>(string queue, CancellationToken cancellationToken = default)
        where T : class, IRabbitMqMessageProcessingService
    {
        string serverAddress = rabbitMqChannelFactory.ServerAddress;
        int serverPort = rabbitMqChannelFactory.ServerPort;

        AsyncEventingBasicConsumer CreateConsumer(IChannel channel)
        {
            AsyncEventingBasicConsumer consumer = new(channel);
            consumer.ReceivedAsync += async (_, @event) =>
            {
                using Activity? activity = @event.StartProcessActivity(queue, serverAddress, serverPort);
                using IDisposable? loggerScope = logger.BeginScope(new MessageLogScope(queue, @event.BasicProperties.MessageId, @event.DeliveryTag));

                LogMessageReceived(logger, queue);

                RabbitMqTelemetry.IncrementConsumed(queue, serverAddress, serverPort);

                long startTimestamp = Stopwatch.GetTimestamp();
                string? errorType = null;

                try
                {
                    await using AsyncServiceScope serviceScope = serviceScopeFactory.CreateAsyncScope();
                    T scopedMessageProcessingService = serviceScope.ServiceProvider.GetRequiredService<T>();

                    await scopedMessageProcessingService.ProcessMessageAsync(new RabbitMqMessage(channel, @event), cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errorType = RabbitMqTelemetry.GetErrorType(ex);
                    activity.SetError(ex, errorType);
                    LogMessageProcessingError(logger, queue, ex);

                    throw;
                }
                finally
                {
                    RabbitMqTelemetry.RecordProcessDuration(queue, serverAddress, serverPort, startTimestamp, errorType);
                }
            };

            return consumer;
        }

        try
        {
            await ConsumeUntilClosedAsync(queue, "consuming", CreateConsumer, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RabbitMqException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogConsumeFailed(logger, queue, ex);
            throw new RabbitMqUnavailableException(
                $"RabbitMQ broker is unavailable while consuming from queue '{queue}'.", ex);
        }
    }

    public async Task ConsumeRpcAsync<T>(string queue, CancellationToken cancellationToken = default)
        where T : class, IRabbitMqRpcMessageProcessingService
    {
        string serverAddress = rabbitMqChannelFactory.ServerAddress;
        int serverPort = rabbitMqChannelFactory.ServerPort;

        AsyncEventingBasicConsumer CreateConsumer(IChannel channel)
        {
            AsyncEventingBasicConsumer consumer = new(channel);
            consumer.ReceivedAsync += async (_, @event) =>
            {
                using Activity? activity = @event.StartProcessActivity(queue, serverAddress, serverPort);
                using IDisposable? loggerScope = logger.BeginScope(new MessageLogScope(queue, @event.BasicProperties.MessageId, @event.DeliveryTag));

                LogRpcMessageReceived(logger, queue);

                RabbitMqTelemetry.IncrementConsumed(queue, serverAddress, serverPort);

                RabbitMqRpcMessage rpcMessage = new(channel, @event);
                long startTimestamp = Stopwatch.GetTimestamp();
                string? errorType = null;

                try
                {
                    await using AsyncServiceScope serviceScope = serviceScopeFactory.CreateAsyncScope();
                    T scopedMessageProcessingService = serviceScope.ServiceProvider.GetRequiredService<T>();

                    await scopedMessageProcessingService.ProcessMessageAsync(rpcMessage, cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    errorType = RabbitMqTelemetry.GetErrorType(ex);
                    activity.SetError(ex, errorType);
                    LogRpcMessageProcessingError(logger, queue, ex);

                    if (!rpcMessage.Acknowledged)
                    {
                        try
                        {
                            await rpcMessage.ReplyErrorAsync(ex.Message, cancellationToken).ConfigureAwait(false);
                        }
                        catch
                        {
                            // best effort — original exception is the one that matters
                        }
                    }

                    throw;
                }
                finally
                {
                    RabbitMqTelemetry.RecordProcessDuration(queue, serverAddress, serverPort, startTimestamp, errorType);
                }
            };

            return consumer;
        }

        try
        {
            await ConsumeUntilClosedAsync(queue, "consuming RPC", CreateConsumer, cancellationToken)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (RabbitMqException)
        {
            throw;
        }
        catch (Exception ex)
        {
            LogRpcConsumeFailed(logger, queue, ex);
            throw new RabbitMqUnavailableException(
                $"RabbitMQ broker is unavailable while consuming RPC from queue '{queue}'.", ex);
        }
    }
}
