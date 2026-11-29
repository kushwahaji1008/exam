using ExamPlatform.BuildingBlocks.Abstractions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace ExamPlatform.BuildingBlocks.Messaging;

public sealed class InProcessEventBus : IEventPublisher
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<InProcessEventBus> _logger;

    public InProcessEventBus(IServiceProvider serviceProvider, ILogger<InProcessEventBus> logger)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
    }

    public async Task PublishAsync<TEvent>(TEvent integrationEvent, CancellationToken cancellationToken = default)
        where TEvent : IIntegrationEvent
    {
        ArgumentNullException.ThrowIfNull(integrationEvent);

        var handlers = _serviceProvider.GetServices<IIntegrationEventHandler<TEvent>>().ToArray();
        if (handlers.Length == 0)
        {
            _logger.LogDebug("No in-process handlers registered for integration event {EventType} ({EventId}).",
                integrationEvent.EventType, integrationEvent.EventId);
            return;
        }

        foreach (var handler in handlers)
        {
            await handler.HandleAsync(integrationEvent, cancellationToken);
        }
    }
}
