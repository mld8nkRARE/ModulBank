using PaymentService.Domain.Operations;

namespace PaymentService.Domain.Outbox;

/// <summary>
/// Сообщение transactional outbox: намерение доставить платёж провайдеру.
/// Пишется в той же транзакции, что и переход операции в Processing.
/// </summary>
public sealed class OutboxMessage
{
    private OutboxMessage()
    {
    }

    public OutboxMessage(string operationId, string idempotencyKey, string payload, DateTimeOffset createdAt)
    {
        OperationId = operationId;
        IdempotencyKey = idempotencyKey;
        Payload = payload;
        Status = OutboxStatus.Pending;
        AttemptCount = 0;
        NextAttemptAt = createdAt;
        CreatedAt = createdAt;
    }

    public long Id { get; private set; }

    public string OperationId { get; private set; } = null!;

    public Operation Operation { get; private set; } = null!;

    public string IdempotencyKey { get; private set; } = null!;

    /// <summary>
    /// Контрактный снимок параметров диспетчеризации (JSON: amount, currency),
    /// записываемый в той же транзакции, что и переход в Processing.
    ///
    /// Диспетчер платёжную сумму НЕ пересобирает из него: источником данных для
    /// HTTP-вызова служит строка операции, прочитанная под тем же FOR UPDATE,
    /// что и outbox-строка в короткой фазе claim (см. OutboxDispatcherService):
    /// это исключает рассинхронизацию с кассовыми данными операции и не требует
    /// десериализации на каждую попытку. Payload остаётся аудиторским
    /// дубликатом намерения: фиксирует параметры на момент submit, что
    /// позволяет впоследствии сверить «доставлено ровно то, что планировалось»
    /// без обращения к истории изменений операции.
    /// </summary>
    public string Payload { get; private set; } = null!;

    public OutboxStatus Status { get; private set; }

    public int AttemptCount { get; private set; }

    public DateTimeOffset? NextAttemptAt { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

    public DateTimeOffset? DispatchedAt { get; private set; }

    /// <summary>Увеличивает счётчик попыток очередного прогона диспетчера.</summary>
    public void RegisterAttempt() => AttemptCount++;

    /// <summary>Помечает сообщение доставленным.</summary>
    public void MarkDispatched(DateTimeOffset at)
    {
        Status = OutboxStatus.Dispatched;
        DispatchedAt = at;
        NextAttemptAt = null;
    }

    /// <summary>Помечает сообщение как требующее повторной попытки после паузы.</summary>
    public void MarkFailedRetryable(DateTimeOffset nextAttemptAt)
    {
        Status = OutboxStatus.FailedRetryable;
        NextAttemptAt = nextAttemptAt;
    }
}