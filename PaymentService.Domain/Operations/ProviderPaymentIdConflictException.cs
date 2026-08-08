namespace PaymentService.Domain.Operations;

/// <summary>
/// Конфликт при назначении providerPaymentId: у операции уже есть другой
/// идентификатор платежа провайдера.
/// </summary>
public sealed class ProviderPaymentIdConflictException : Exception
{
    public ProviderPaymentIdConflictException(string operationId, string existingProviderPaymentId, string incomingProviderPaymentId)
        : base($"Operation '{operationId}' already has provider payment id '{existingProviderPaymentId}', got '{incomingProviderPaymentId}'.")
    {
        OperationId = operationId;
        ExistingProviderPaymentId = existingProviderPaymentId;
        IncomingProviderPaymentId = incomingProviderPaymentId;
    }

    public string OperationId { get; }

    public string ExistingProviderPaymentId { get; }

    public string IncomingProviderPaymentId { get; }
}