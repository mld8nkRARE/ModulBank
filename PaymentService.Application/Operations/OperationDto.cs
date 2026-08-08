using PaymentService.Domain.Operations;

namespace PaymentService.Application.Operations;

/// <summary>
/// DTO операции для сценариев чтения и создания (без инфраструктурных типов).
/// </summary>
public sealed record OperationDto(
    string OperationId,
    decimal Amount,
    string Currency,
    string? Description,
    OperationStatus Status,
    string? ProviderPaymentId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);