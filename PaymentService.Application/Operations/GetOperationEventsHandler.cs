using PaymentService.Application.Repositories;

namespace PaymentService.Application.Operations;

/// <summary>
/// Чтение событий операции в хронологическом порядке (occurred_at, event_id).
/// Возвращает null, если операция не найдена.
/// </summary>
public sealed class GetOperationEventsHandler
{
    private readonly IOperationRepository _operations;
    private readonly IEventRepository _events;

    public GetOperationEventsHandler(IOperationRepository operations, IEventRepository events)
    {
        _operations = operations;
        _events = events;
    }

    public async Task<IReadOnlyList<OperationEventDto>?> HandleAsync(string operationId, CancellationToken cancellationToken = default)
    {
        var operation = await _operations.GetByIdAsync(operationId, cancellationToken);
        if (operation is null)
        {
            return null;
        }

        var operationEvents = await _events.GetByOperationIdAsync(operationId, cancellationToken);
        return operationEvents
            .Select(e => new OperationEventDto(
                e.EventId,
                e.Type,
                e.FromStatus,
                e.ToStatus,
                e.Message,
                e.OccurredAt))
            .ToArray();
    }
}