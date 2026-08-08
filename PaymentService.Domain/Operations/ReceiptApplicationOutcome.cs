namespace PaymentService.Domain.Operations;

/// <summary>
/// Исход применения квитанции к операции.
/// </summary>
public enum ReceiptApplicationOutcome
{
    /// <summary>Квитанция применена: операция переведена в COMPLETED или REJECTED.</summary>
    Applied,

    /// <summary>Дубликат квитанции: результат совпадает с уже зафиксированным финальным статусом.</summary>
    DuplicateIgnored,

    /// <summary>Поздняя конфликтующая квитанция: финальный статус уже противоположный, состояние не меняется.</summary>
    LateConflictIgnored,

    /// <summary>Квитанция относится к другому providerPaymentId — конфликт.</summary>
    ProviderIdConflict
}