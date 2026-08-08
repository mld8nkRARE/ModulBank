namespace PaymentService.Application.Repositories;

/// <summary>
/// Единица работы: явное управление транзакцией БД. Транзакцию открывает
/// use-case, а не репозиторий — блокировка FOR UPDATE держится ровно
/// на время нужной операции.
/// </summary>
public interface IUnitOfWork
{
    Task<ITransaction> BeginTransactionAsync(CancellationToken cancellationToken = default);

    Task<int> SaveChangesAsync(CancellationToken cancellationToken = default);
}