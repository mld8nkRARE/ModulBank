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
}