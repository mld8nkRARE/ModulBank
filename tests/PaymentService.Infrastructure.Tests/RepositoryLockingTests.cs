using PaymentService.Application.Repositories;
using PaymentService.Domain.Operations;
using PaymentService.Domain.Outbox;
using PaymentService.Infrastructure.Persistence;
using PaymentService.Infrastructure.Persistence.Repositories;

namespace PaymentService.Infrastructure.Tests;

/// <summary>
/// Репозитории: FOR UPDATE сериализует конкурентный доступ к строке операции,
/// FOR UPDATE SKIP LOCKED не даёт параллельным воркерам забрать одну и ту же
/// outbox-запись. Требование явной транзакции защиты от случайного вызова вне.
/// </summary>
public sealed class RepositoryLockingTests : IClassFixture<PostgresContainerFixture>
{
    private readonly PostgresContainerFixture _fixture;

    public RepositoryLockingTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task GetForUpdateAsync_WithoutTransaction_Throws()
    {
        await using var context = _fixture.CreateContext();
        var repository = new OperationRepository(context);

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => repository.GetForUpdateAsync(Guid.NewGuid().ToString("N"), CancellationToken.None));
    }

    [Fact]
    public async Task GetForUpdateAsync_InsideTransaction_LocksRowUntilCommit()
    {
        string operationId = Guid.NewGuid().ToString("N");
        await using (var seedContext = _fixture.CreateContext())
        {
            seedContext.Operations.Add(Operation.Create(operationId, 10m, "RUB", null, DateTimeOffset.UtcNow));
            await seedContext.SaveChangesAsync();
        }

        await using var firstContext = _fixture.CreateContext();
        var firstUow = new UnitOfWork(firstContext);
        await using var firstTransaction = await firstUow.BeginTransactionAsync();

        var firstRepo = new OperationRepository(firstContext);
        var operation = await firstRepo.GetForUpdateAsync(operationId, CancellationToken.None);
        Assert.NotNull(operation);

        // Первая транзакция держит строку — второй читатель FOR UPDATE должен ждать.
        using var secondContext = _fixture.CreateContext();
        var secondRepo = new OperationRepository(secondContext);
        await using var secondTransaction = await new UnitOfWork(secondContext).BeginTransactionAsync();

        var blockedRead = secondRepo.GetForUpdateAsync(operationId, CancellationToken.None);
        var firstCompleted = await Task.WhenAny(blockedRead, Task.Delay(100));

        Assert.NotEqual(blockedRead, firstCompleted);

        await firstTransaction.CommitAsync();
        var secondOperation = await blockedRead.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.NotNull(secondOperation);
        await secondTransaction.RollbackAsync();
    }

    [Fact]
    public async Task GetDueForDispatch_SkipLocked_DoesNotTakeRowTwiceInParallel()
    {
        string operationId = Guid.NewGuid().ToString("N");
        await using var seedContext = _fixture.CreateContext();
        seedContext.Operations.Add(Operation.Create(operationId, 10m, "RUB", null, DateTimeOffset.UtcNow));
        await seedContext.SaveChangesAsync();

        var now = DateTimeOffset.UtcNow;
        var message = new OutboxMessage(operationId, operationId, """{"amount":10}""", now);
        var uow = new UnitOfWork(seedContext);
        await using var seedTransaction = await uow.BeginTransactionAsync();
        var outbox = new OutboxRepository(seedContext);
        await outbox.AddAsync(message, CancellationToken.None);
        await uow.SaveChangesAsync(CancellationToken.None);
        await seedTransaction.CommitAsync();

        // Первый воркер берёт строку (FOR UPDATE SKIP LOCKED).
        await using var firstContext = _fixture.CreateContext();
        await using var firstTransaction = await new UnitOfWork(firstContext).BeginTransactionAsync();
        var firstBatch = await new OutboxRepository(firstContext).GetDueForDispatchAsync(10, now, CancellationToken.None);
        Assert.Single(firstBatch);

        // Второй воркер не забирает ту же запись, пока первая транзакция жива.
        using var secondContext = _fixture.CreateContext();
        await using var secondTransaction = await new UnitOfWork(secondContext).BeginTransactionAsync();
        var secondBatch = await new OutboxRepository(secondContext).GetDueForDispatchAsync(10, now, CancellationToken.None);
        Assert.Empty(secondBatch);

        // После коммита первого воркера запись снова доступна.
        await firstTransaction.CommitAsync();
        await using var thirdContext = _fixture.CreateContext();
        await using var thirdTransaction = await new UnitOfWork(thirdContext).BeginTransactionAsync();
        var thirdBatch = await new OutboxRepository(thirdContext).GetDueForDispatchAsync(10, now, CancellationToken.None);
        Assert.Single(thirdBatch);

        await secondTransaction.RollbackAsync();
        await thirdTransaction.CommitAsync();
    }
}