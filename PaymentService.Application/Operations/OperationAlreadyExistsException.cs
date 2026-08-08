namespace PaymentService.Application.Operations;

/// <summary>
/// Операция с таким operationId уже существует — создание конфликтует.
/// </summary>
public sealed class OperationAlreadyExistsException : Exception
{
    public OperationAlreadyExistsException(string operationId)
        : base($"Operation '{operationId}' already exists.")
    {
        OperationId = operationId;
    }

    public string OperationId { get; }
}