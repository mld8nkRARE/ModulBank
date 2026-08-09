using System.Text.Json.Serialization;

namespace PaymentService.Api.Contracts;

/// <summary>
/// JSON-контракт POST /receipts (вход). Квитанция провайдера о результате
/// обработки платежа: providerPaymentId и operationId обязательны,
/// result ∈ { COMPLETED, REJECTED }.
/// </summary>
public sealed record ReceiptRequest
{
    [JsonPropertyName("providerPaymentId")]
    public string? ProviderPaymentId { get; init; }

    [JsonPropertyName("operationId")]
    public string? OperationId { get; init; }

    [JsonPropertyName("result")]
    public string? Result { get; init; }
}