using System.Globalization;
using System.Text.Json.Serialization;
using PaymentService.Application.Operations;
using PaymentService.Domain.Operations;

namespace PaymentService.Api.Contracts;

/// <summary>
/// JSON-контракт POST /operations (вход).
/// </summary>
public sealed record CreateOperationRequest
{
    [JsonPropertyName("operationId")]
    public string? OperationId { get; init; }

    [JsonPropertyName("amount")]
    public string? Amount { get; init; }

    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }
}

/// <summary>
/// JSON-контракт ответа операции: создание (201) и чтение (200).
/// Поля зафиксированы контрактом задания.
/// </summary>
public sealed record OperationResponse
{
    [JsonPropertyName("operationId")]
    public string OperationId { get; init; } = null!;

    [JsonPropertyName("amount")]
    public string Amount { get; init; } = null!;

    [JsonPropertyName("currency")]
    public string Currency { get; init; } = null!;

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("status")]
    public string Status { get; init; } = null!;

    [JsonPropertyName("providerPaymentId")]
    public string? ProviderPaymentId { get; init; }

    public static OperationResponse FromDomain(Operation operation)
    {
        return new OperationResponse
        {
            OperationId = operation.OperationId,
            Amount = operation.Amount.ToString("0.00", CultureInfo.InvariantCulture),
            Currency = operation.Currency,
            Description = operation.Description,
            Status = EnumName.ToSnapshot(operation.Status),
            ProviderPaymentId = operation.ProviderPaymentId
        };
    }

    public static OperationResponse FromDto(OperationDto dto)
    {
        return new OperationResponse
        {
            OperationId = dto.OperationId,
            Amount = dto.Amount.ToString("0.00", CultureInfo.InvariantCulture),
            Currency = dto.Currency,
            Description = dto.Description,
            Status = EnumName.ToSnapshot(dto.Status),
            ProviderPaymentId = dto.ProviderPaymentId
        };
    }
}