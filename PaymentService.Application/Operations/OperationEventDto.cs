using PaymentService.Domain.Events;
using PaymentService.Domain.Operations;

namespace PaymentService.Application.Operations;

/// <summary>
/// DTO события операции для аудита.
/// </summary>
public sealed record OperationEventDto(
    long EventId,
    EventType Type,
    OperationStatus? FromStatus,
    OperationStatus? ToStatus,
    string? Message,
    DateTimeOffset OccurredAt);