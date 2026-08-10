using System.Text.Json.Serialization;
using PaymentService.Application.Operations;
using PaymentService.Domain.Events;
using PaymentService.Domain.Operations;

namespace PaymentService.Api.Contracts;

/// <summary>
/// JSON-контракт события операции (GET /operations/{id}/events).
/// Формат enum-имён — UPPER_SNAKE_CASE, как в БД и контракте.
/// </summary>
public sealed record OperationEventResponse
{
    [JsonPropertyName("eventId")]
    public long EventId { get; init; }

    [JsonPropertyName("type")]
    public string Type { get; init; } = null!;

    [JsonPropertyName("fromStatus")]
    public string? FromStatus { get; init; }

    [JsonPropertyName("toStatus")]
    public string? ToStatus { get; init; }

    [JsonPropertyName("message")]
    public string? Message { get; init; }

    [JsonPropertyName("occurredAt")]
    public DateTimeOffset OccurredAt { get; init; }

    public static OperationEventResponse FromDomain(OperationEvent e)
    {
        return From((e.EventId, e.Type, e.FromStatus, e.ToStatus, e.Message, e.OccurredAt));
    }

    public static OperationEventResponse FromDomain(OperationEventDto e)
    {
        return From((e.EventId, e.Type, e.FromStatus, e.ToStatus, e.Message, e.OccurredAt));
    }

    private static OperationEventResponse From(
        (long EventId, EventType Type, OperationStatus? FromStatus, OperationStatus? ToStatus, string? Message, DateTimeOffset OccurredAt) e)
    {
        return new OperationEventResponse
        {
            EventId = e.EventId,
            Type = EnumName.ToSnapshot(e.Type),
            FromStatus = e.FromStatus is null ? null : EnumName.ToSnapshot(e.FromStatus.Value),
            ToStatus = e.ToStatus is null ? null : EnumName.ToSnapshot(e.ToStatus.Value),
            Message = e.Message,
            OccurredAt = e.OccurredAt.ToUniversalTime()
        };
    }
}