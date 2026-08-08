namespace PaymentService.Domain.Operations;

/// <summary>
/// Агрегат платежа операции. Вся бизнес-логика переходов состояний живёт здесь,
/// чтобы её можно было юнит-тестировать без БД и HTTP.
///
/// Строка операции является точкой сериализации конкурентных изменений:
/// любой переход выполняется под строковой блокировкой SELECT ... FOR UPDATE.
/// </summary>
public sealed class Operation
{
    private Operation()
    {
    }

    private Operation(string operationId, decimal amount, string currency, string? description, DateTimeOffset createdAt)
    {
        OperationId = operationId;
        Amount = amount;
        Currency = currency;
        Description = description;
        Status = OperationStatus.Created;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public string OperationId { get; private set; } = null!;

    public decimal Amount { get; private set; }

    public string Currency { get; private set; } = null!;

    public string? Description { get; private set; }

    public OperationStatus Status { get; private set; }

    public string? ProviderPaymentId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset UpdatedAt { get; private set; }

    public static Operation Create(string operationId, decimal amount, string currency, string? description, DateTimeOffset createdAt)
    {
        return new Operation(operationId, amount, currency, description, createdAt);
    }

    /// <summary>
    /// Переводит операцию из Created в Processing — фиксирует намерение
    /// отправить платёж провайдеру. Возвращает false, если операция уже
    /// не в статусе Created (состояние не меняется).
    /// </summary>
    public bool TryStartSubmission()
    {
        if (Status != OperationStatus.Created)
        {
            return false;
        }

        Status = OperationStatus.Processing;
        Touch();
        return true;
    }

    /// <summary>
    /// Назначает providerPaymentId, полученный от провайдера. Если идентификатор
    /// уже назначен и совпадает — false (ничего не менялось); если уже назначен
    /// другой — доменное исключение <see cref="ProviderPaymentIdConflictException"/>.
    /// </summary>
    public bool TrySetProviderPaymentId(string providerPaymentId)
    {
        if (ProviderPaymentId is not null)
        {
            if (string.Equals(ProviderPaymentId, providerPaymentId, StringComparison.Ordinal))
            {
                return false;
            }

            throw new ProviderPaymentIdConflictException(OperationId, ProviderPaymentId, providerPaymentId);
        }

        ProviderPaymentId = providerPaymentId;
        Touch();
        return true;
    }

    /// <summary>
    /// Применяет квитанцию провайдера. Обрабатывает все штатные случаи:
    /// раннюю квитанцию (providerPaymentId ещё не задан), дубликат, постоянно
    /// конфликтующую квитанцию, несовпадение providerPaymentId, обычный переход.
    /// </summary>
    public ReceiptApplicationOutcome TryApplyReceipt(string providerPaymentId, ReceiptResult result)
    {
        if (ProviderPaymentId is not null && !string.Equals(ProviderPaymentId, providerPaymentId, StringComparison.Ordinal))
        {
            return ReceiptApplicationOutcome.ProviderIdConflict;
        }

        if (ProviderPaymentId is null)
        {
            // Ранняя квитанция пришла раньше HTTP-ответа провайдера — штатный случай.
            ProviderPaymentId = providerPaymentId;
        }

        if (Status is OperationStatus.Completed or OperationStatus.Rejected)
        {
            bool sameResult = result == ReceiptResult.Success
                ? Status == OperationStatus.Completed
                : Status == OperationStatus.Rejected;

            return sameResult
                ? ReceiptApplicationOutcome.DuplicateIgnored
                : ReceiptApplicationOutcome.LateConflictIgnored;
        }

        Status = result == ReceiptResult.Success
            ? OperationStatus.Completed
            : OperationStatus.Rejected;
        Touch();
        return ReceiptApplicationOutcome.Applied;
    }

    private void Touch()
    {
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}