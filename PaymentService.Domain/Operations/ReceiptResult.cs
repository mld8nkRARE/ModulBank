namespace PaymentService.Domain.Operations;

/// <summary>
/// Результат квитанции провайдера: успешная оплата или отказ.
/// </summary>
public enum ReceiptResult
{
    Success,
    Rejected
}