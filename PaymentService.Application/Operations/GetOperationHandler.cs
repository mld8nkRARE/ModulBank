using PaymentService.Application.Repositories;

namespace PaymentService.Application.Operations;

/// <summary>
/// Чтение операции по id. Возвращает null, если операция не найдена.
/// </summary>
public sealed class GetOperationHandler
{
    private readonly IOperationRepository _operations;

    public GetOperationHandler(IOperationRepository operations)
    {
        _operations = operations;
    }

    public async Task<OperationDto?> HandleAsync(string operationId, CancellationToken cancellationToken = default)
    {
        var operation = await _operations.GetByIdAsync(operationId, cancellationToken);
        if (operation is null)
        {
            return null;
        }

        return new OperationDto(
            operation.OperationId,
            operation.Amount,
            operation.Currency,
            operation.Description,
            operation.Status,
            operation.ProviderPaymentId,
            operation.CreatedAt,
            operation.UpdatedAt);
    }
}