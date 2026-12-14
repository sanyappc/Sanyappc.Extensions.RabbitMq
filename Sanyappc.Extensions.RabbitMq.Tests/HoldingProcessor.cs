namespace Sanyappc.Extensions.RabbitMq.Tests;

internal sealed class HoldingProcessor(Inbox inbox, Hold hold) : IRabbitMqMessageProcessingService
{
    public async Task ProcessMessageAsync(RabbitMqMessage message, CancellationToken cancellationToken = default)
    {
        await hold.EnterAsync(cancellationToken);
        await message.AckAsync(cancellationToken);
        inbox.Deliver(message.GetBody<string>());
    }
}
