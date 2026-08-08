namespace PaymentService.Domain.Operations;

/// <summary>
/// Жизненный цикл операции: Created -> Processing -> Completed | Rejected.
/// Финальный статус определяет только callback провайдера (/receipts).
/// </summary>
public enum OperationStatus
{
    Created,
    Processing,
    Completed,
    Rejected
}