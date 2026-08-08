using PaymentService.Domain.Operations;

namespace PaymentService.Application.Repositories;

/// <summary>
/// Репозиторий операций. Чтение строки с пессимистичной блокировкой
/// совершается только внутри явно открытой транзакции (ответственность
/// use-case слоя), иначе метод бросает <see cref="InvalidOperationException"/>.
/// </summary>
public interface IOperationRepository
{
    /// <summary>
    /// Достаёт операцию с SELECT ... FOR UPDATE для сериализации конкурентных
    /// переходов. Требует, чтобы DbContext уже находился в открытой транзакции.
    /// </summary>
    Task<Operation?> GetForUpdateAsync(string operationId, CancellationToken cancellationToken = default);
}