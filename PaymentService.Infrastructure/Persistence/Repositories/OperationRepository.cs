using Microsoft.EntityFrameworkCore;
using PaymentService.Application.Repositories;
using PaymentService.Domain.Operations;

namespace PaymentService.Infrastructure.Persistence.Repositories;

public sealed class OperationRepository : IOperationRepository
{
    private readonly PaymentDbContext _dbContext;

    public OperationRepository(PaymentDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    public Task AddAsync(Operation operation, CancellationToken cancellationToken = default)
    {
        _dbContext.Operations.Add(operation);
        return Task.CompletedTask;
    }

    public async Task<Operation?> GetByIdAsync(string operationId, CancellationToken cancellationToken = default)
    {
        return await _dbContext.Operations
            .FirstOrDefaultAsync(o => o.OperationId == operationId, cancellationToken);
    }

    public async Task<Operation?> GetForUpdateAsync(string operationId, CancellationToken cancellationToken = default)
    {
        if (_dbContext.Database.CurrentTransaction is null)
        {
            throw new InvalidOperationException(
                "OperationRepository.GetForUpdateAsync requires an already-open transaction " +
                "so that the row stays locked until the use case completes. " +
                "Open a transaction via IUnitOfWork.BeginTransactionAsync first.");
        }

        return await _dbContext.Operations
            .FromSqlInterpolated($"SELECT * FROM operations WHERE operation_id = {operationId} FOR UPDATE")
            .FirstOrDefaultAsync(cancellationToken);
    }
}