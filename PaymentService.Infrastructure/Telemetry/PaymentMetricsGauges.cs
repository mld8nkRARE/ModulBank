using System.Diagnostics.Metrics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using PaymentService.Application.Metrics;
using PaymentService.Infrastructure.Persistence;

namespace PaymentService.Infrastructure.Telemetry;

/// <summary>
/// ObservableGauge-инструменты: три метрики текущего состояния outbox,
/// читаемые из БД в момент каждого скрейпа. Gauge (в отличие от Counter)
/// корректен для величин, которые могут и расти, и падать (backlog, age).
/// Чтобы не ходить в PostgreSQL на каждый запрос /metrics, снапшот
/// кэшируется на <see cref="CacheDuration"/> (5 с) — при штатном скрейпе
/// каждые 3.5–15 с запрос к базе выполняется не чаще раза в 5 секунд.
///
/// Ошибки БД не роняют скрейп: при сбое возвращается последний успешный
/// снапшот (или нулевые значения при первом сбое).
/// </summary>
public sealed class PaymentMetricsGauges
{
    private static readonly TimeSpan CacheInterval = TimeSpan.FromSeconds(5);

    private readonly IServiceScopeFactory _scopeFactory;
    private readonly object _gate = new();
    private GaugesSnapshot _snapshot = new(0, 0, 0);
    private DateTimeOffset _snapshotAt = DateTimeOffset.MinValue;

    public PaymentMetricsGauges(IServiceScopeFactory scopeFactory)
    {
        _scopeFactory = scopeFactory;

        var meter = new Meter(PaymentMetrics.MeterName);
        meter.CreateObservableGauge("operations_in_processing_current", () => Snapshot().OperationsInProcessing);
        meter.CreateObservableGauge("outbox_backlog_size", () => Snapshot().OutboxBacklogSize);
        meter.CreateObservableGauge("outbox_oldest_pending_age_seconds", () => Snapshot().OldestPendingAgeSeconds);
    }

    private GaugesSnapshot Snapshot()
    {
        lock (_gate)
        {
            if (_snapshotAt == DateTimeOffset.MinValue ||
                DateTimeOffset.UtcNow - _snapshotAt >= CacheInterval)
            {
                _snapshot = ReadSnapshot();
                _snapshotAt = DateTimeOffset.UtcNow;
            }

            return _snapshot;
        }
    }

    private GaugesSnapshot ReadSnapshot()
    {
        try
        {
            using var scope = _scopeFactory.CreateScope();
            var dbContext = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();

            long inProcessing = QueryLong(dbContext,
                "SELECT COUNT(*) FROM \"operations\" WHERE \"status\" = 'PROCESSING'");
            long backlog = QueryLong(dbContext,
                "SELECT COUNT(*) FROM \"outbox_messages\" WHERE \"status\" IN ('PENDING', 'FAILED_RETRYABLE')");
            double oldestAge = QueryDouble(dbContext,
                """
                SELECT COALESCE(MAX(EXTRACT(EPOCH FROM (now() - "created_at"))), 0)
                FROM "outbox_messages"
                WHERE "status" IN ('PENDING', 'FAILED_RETRYABLE')
                """);

            return new GaugesSnapshot(inProcessing, backlog, oldestAge);
        }
        catch (Exception)
        {
            // Скрейп не должен падать из-за недоступности БД: габлвый снимок
            // остаётся последним успешным (или нулями при старте).
            return _snapshot;
        }
    }

    private static long QueryLong(PaymentDbContext dbContext, string sql)
    {
        var connection = dbContext.Database.GetDbConnection();
        var wasClosed = connection.State != System.Data.ConnectionState.Open;
        if (wasClosed)
        {
            connection.Open();
        }

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToInt64(command.ExecuteScalar());
        }
        finally
        {
            if (wasClosed)
            {
                connection.Close();
            }
        }
    }

    private static double QueryDouble(PaymentDbContext dbContext, string sql)
    {
        var connection = dbContext.Database.GetDbConnection();
        var wasClosed = connection.State != System.Data.ConnectionState.Open;
        if (wasClosed)
        {
            connection.Open();
        }

        try
        {
            using var command = connection.CreateCommand();
            command.CommandText = sql;
            return Convert.ToDouble(command.ExecuteScalar());
        }
        finally
        {
            if (wasClosed)
            {
                connection.Close();
            }
        }
    }

    private readonly record struct GaugesSnapshot(
        long OperationsInProcessing,
        long OutboxBacklogSize,
        double OldestPendingAgeSeconds);
}