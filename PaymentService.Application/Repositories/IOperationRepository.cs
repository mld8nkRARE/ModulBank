using PaymentService.Domain.Operations;

namespace PaymentService.Application.Repositories;

/// <summary>
/// Репозиторий операций. Чтение строки с пессимистичной блокировкой
/// совершается только внутри явно открытой транзакции (ответственность
/// use-case слоя), иначе метод бросает <see cref="InvalidOperationException"/>.
/// </summary>
public interface IOperationRepository
{
    /// <summary>Добавляет новую операцию (в рамках текущей транзакции).</summary>
    Task AddAsync(Operation operation, CancellationToken cancellationToken = default);

    /// <summary>Читает операцию без блокировки (для GET-эндпоинтов).</summary>
    Task<Operation?> GetByIdAsync(string operationId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Достаёт операцию с SELECT ... FOR UPDATE для сериализации конкурентных
    /// переходов. Требует, чтобы DbContext уже находился в открытой транзакции.
    /// </summary>
    Task<Operation?> GetForUpdateAsync(string operationId, CancellationToken cancellationToken = default);
}