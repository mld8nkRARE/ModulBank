using PaymentService.Domain.Outbox;

namespace PaymentService.Application.Repositories;

/// <summary>
/// Репозиторий сообщений transactional outbox.
/// </summary>
public interface IOutboxRepository
{
    /// <summary>Добавляет сообщение (в рамках текущей транзакции).</summary>
    Task AddAsync(OutboxMessage message, CancellationToken cancellationToken = default);

    /// <summary>
    /// Выбирает до <paramref name="limit"/> сообщений, готовых к отправке:
    /// PENDING или FAILED_RETRYABLE с истёкшим next_attempt_at. Использует
    /// FOR UPDATE SKIP LOCKED, чтобы параллельные воркеры не брали одну
    /// и ту же строку дважды. Должен вызываться в открытой транзакции.
    /// </summary>
    Task<IReadOnlyList<OutboxMessage>> GetDueForDispatchAsync(int limit, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Возвращает только operation_id due-строк (PENDING/просроченные
    /// FAILED_RETRYABLE), без блокировок — для recovery-скана диспетчера.
    /// Сама строка затем блокируется <see cref="GetForUpdateByOperationIdAsync"/>.
    /// </summary>
    Task<IReadOnlyList<string>> GetDueOperationIdsAsync(int limit, DateTimeOffset now, CancellationToken cancellationToken = default);

    /// <summary>
    /// Поодиночный claim строки outbox: FOR UPDATE SKIP LOCKED c тем же due-условием.
    /// Возвращает null, если строка уже занята другим прогоном, доставлена или
    /// ещё не «созрела». Требует уже открытую транзакцию.
    /// </summary>
    Task<OutboxMessage?> GetForUpdateByOperationIdAsync(string operationId, DateTimeOffset now, CancellationToken cancellationToken = default);
}