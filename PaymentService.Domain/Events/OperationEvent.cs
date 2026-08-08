using PaymentService.Domain.Operations;

namespace PaymentService.Domain.Events;

/// <summary>
/// Событие операции (аудит перехода). Пишется в той же транзакции,
/// что и сам переход состояния.
/// </summary>
public sealed class OperationEvent
{
    private OperationEvent()
    {
    }

    public OperationEvent(string operationId, EventType type, OperationStatus? fromStatus, OperationStatus? toStatus, string? message, DateTimeOffset occurredAt)
    {
        OperationId = operationId;
        Type = type;
        FromStatus = fromStatus;
        ToStatus = toStatus;
        Message = message;
        OccurredAt = occurredAt;
    }

    public long EventId { get; private set; }

    public string OperationId { get; private set; } = null!;

    public Operation Operation { get; private set; } = null!;

    public EventType Type { get; private set; }

    public OperationStatus? FromStatus { get; private set; }

    public OperationStatus? ToStatus { get; private set; }

    public string? Message { get; private set; }

    public DateTimeOffset OccurredAt { get; private set; }
}