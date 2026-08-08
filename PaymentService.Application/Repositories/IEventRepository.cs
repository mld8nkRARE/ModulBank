using PaymentService.Domain.Events;

namespace PaymentService.Application.Repositories;

/// <summary>
/// Репозиторий событий операций (аудит переходов).
/// </summary>
public interface IEventRepository
{
    /// <summary>Добавляет событие в рамках текущей транзакции.</summary>
    Task AppendAsync(OperationEvent operationEvent, CancellationToken cancellationToken = default);
}