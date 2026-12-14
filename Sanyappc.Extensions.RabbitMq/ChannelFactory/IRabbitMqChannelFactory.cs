using RabbitMQ.Client;

namespace Sanyappc.Extensions.RabbitMq;

public interface IRabbitMqChannelFactory
{
    string ServerAddress { get; }

    int ServerPort { get; }

    bool IsConnectionOpen { get; }

    Task CheckAsync(CancellationToken cancellationToken = default);

    Task<IChannel> CreateChannelAsync(CancellationToken cancellationToken = default);

    Task WaitForConnectionAsync(CancellationToken cancellationToken = default);
}
