using PaymentService.Domain.Events;

namespace PaymentService.Application.Repositories;

/// <summary>
/// Репозиторий событий операций (аудит переходов).
/// </summary>
public interface IEventRepository
{
    /// <summary>Добавляет событие в рамках текущей транзакции.</summary>
    Task AppendAsync(OperationEvent operationEvent, CancellationToken cancellationToken = default);

    /// <summary>Читает события операции в порядке occurred_at, затем event_id.</summary>
    Task<IReadOnlyList<OperationEvent>> GetByOperationIdAsync(string operationId, CancellationToken cancellationToken = default);
}