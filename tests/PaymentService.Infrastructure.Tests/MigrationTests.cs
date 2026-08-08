using Microsoft.EntityFrameworkCore;
using PaymentService.Infrastructure.Persistence;

namespace PaymentService.Infrastructure.Tests;

/// <summary>
/// Миграция InitialCreate накатывается на чистую БД без ошибок
/// (в фикстуре выполняется Database.MigrateAsync), а схема соответствует
/// ТЗ: таблицы, CHECK-ограничение outbox и частичный уникальный индекс.
/// </summary>
public sealed class MigrationTests : IClassFixture<PostgresContainerFixture>
{
    private readonly PostgresContainerFixture _fixture;

    public MigrationTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    [Fact]
    public async Task Migration_AppliesOnCleanDatabase_AndCreatesAllTables()
    {
        await using var context = _fixture.CreateContext();
        var connection = context.Database.GetDbConnection();

        await context.Database.OpenConnectionAsync();
        var tables = new List<string>();
        await using (var command = connection.CreateCommand())
        {
            command.CommandText = """
                SELECT table_name
                FROM information_schema.tables
                WHERE table_schema = 'public'
                ORDER BY table_name
                """;
            await using var reader = await command.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                tables.Add(reader.GetString(0));
            }
        }

        Assert.Equal(
            new[] { "__EFMigrationsHistory", "events", "operations", "outbox_messages" },
            tables.OrderBy(t => t).ToArray());
    }

    [Fact]
    public async Task Migration_CreatesPendingStatusCheckConstraint()
    {
        await using var context = _fixture.CreateContext();
        var connection = context.Database.GetDbConnection();
        await context.Database.OpenConnectionAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT pg_get_constraintdef(oid)
            FROM pg_constraint
            WHERE conrelid = 'outbox_messages'::regclass
              AND contype = 'c'
            """;
        var definition = await command.ExecuteScalarAsync();

        Assert.Contains("PENDING", definition?.ToString());
        Assert.Contains("FAILED_RETRYABLE", definition?.ToString());
    }

    [Fact]
    public async Task Migration_CreatesPartialUniqueIndexOnProviderPaymentId()
    {
        await using var context = _fixture.CreateContext();
        var connection = context.Database.GetDbConnection();
        await context.Database.OpenConnectionAsync();

        await using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT i.indisunique, pg_get_expr(i.indpred, i.indrelid)
            FROM pg_index i
            JOIN pg_class c ON c.oid = i.indrelid
            JOIN pg_class ic ON ic.oid = i.indexrelid
            WHERE ic.relname = 'ix_operations_provider_payment_id'
            """;
        string? predicate = null;
        bool isUnique = false;
        await using (var reader = await command.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
            {
                isUnique = reader.GetBoolean(0);
                predicate = reader.IsDBNull(1) ? null : reader.GetString(1);
            }
        }

        Assert.True(isUnique);
        Assert.Contains("provider_payment_id IS NOT NULL", predicate);
    }
}