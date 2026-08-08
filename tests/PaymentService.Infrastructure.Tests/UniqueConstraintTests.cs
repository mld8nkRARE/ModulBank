using Microsoft.EntityFrameworkCore;
using PaymentService.Domain.Operations;

namespace PaymentService.Infrastructure.Tests;

/// <summary>
/// Проверка database-level инвариантов: уникальность operation_id и
/// частичный уникальный индекс на provider_payment_id.
/// </summary>
public sealed class UniqueConstraintTests : IClassFixture<PostgresContainerFixture>
{
    private readonly PostgresContainerFixture _fixture;

    public UniqueConstraintTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task DuplicateOperationId_IsRejected()
    {
        await using (var context = _fixture.CreateContext())
        {
            var operation = Operation.Create("op-unique-1", 100m, "RUB", null, DateTimeOffset.UtcNow);
            context.Operations.Add(operation);
            await context.SaveChangesAsync();
        }

        await using var duplicateContext = _fixture.CreateContext();
        var duplicate = Operation.Create("op-unique-1", 200m, "RUB", null, DateTimeOffset.UtcNow);
        duplicateContext.Operations.Add(duplicate);

        await Assert.ThrowsAsync<DbUpdateException>(() => duplicateContext.SaveChangesAsync());
    }

    [Fact]
    public async Task TwoOperations_WithSameProviderPaymentId_IsRejected()
    {
        await using var context = _fixture.CreateContext();

        var first = Operation.Create("op-provider-1", 100m, "RUB", null, DateTimeOffset.UtcNow);
        first.TrySetProviderPaymentId("provider-shared-id");
        context.Operations.Add(first);
        await context.SaveChangesAsync();

        var second = Operation.Create("op-provider-2", 100m, "RUB", null, DateTimeOffset.UtcNow);
        second.TrySetProviderPaymentId("provider-shared-id");
        context.Operations.Add(second);

        await Assert.ThrowsAsync<DbUpdateException>(() => context.SaveChangesAsync());
    }
}