using System.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using PaymentService.Domain.Events;
using PaymentService.Domain.Operations;
using PaymentService.Domain.Outbox;
using PaymentService.Infrastructure.Outbox;
using PaymentService.Infrastructure.Persistence;
using WireMock;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using WireMock.Types;
using WireMock.Util;

namespace PaymentService.Infrastructure.Tests;

/// <summary>
/// Integration-тесты фонового диспетчера outbox поверх реального PostgreSQL
/// и WireMock-провайдера:
///  - restart recovery: PENDING-запись, вставленная «вручную» (процесс упал
///    сразу после commit), доставляется поллингом ровно один раз без API submit;
///  - идемпотентность повторов: все HTTP-попытки несут одинаковые
///    Idempotency-Key и тело;
///  - graceful shutdown: StopAsync во время медленного провайдера укладывается
///    в ShutdownTimeout без необработанных исключений.
/// </summary>
public sealed class OutboxDispatcherTests : IClassFixture<PostgresContainerFixture>, IAsyncDisposable
{
    private const string SeedPayload = """{"type":"submit","source":"test-seed"}""";

    private readonly PostgresContainerFixture _fixture;
    private readonly WireMockServer _provider = WireMockServer.Start();
    private readonly List<IHost> _hosts = new();

    private readonly ManualResetEventSlim _overlapSecondArrived = new();
    private readonly ManualResetEventSlim _overlapRelease = new();
    private int _overlapArrivals;

    public OutboxDispatcherTests(PostgresContainerFixture fixture)
    {
        _fixture = fixture;
    }

    public async ValueTask DisposeAsync()
    {
        foreach (IHost host in _hosts)
        {
            try
            {
                await host.StopAsync(TimeSpan.FromSeconds(5));
            }
            catch
            {
                // Останавливаем все хосты, даже если какой-то уже упал.
            }

            host.Dispose();
        }

        _provider.Stop();
        _provider.Dispose();
    }

    [Fact]
    public async Task RestartRecovery_PicksPendingRowWithoutApiSubmit_AndCallsProviderExactlyOnce()
    {
        await CleanupOutboxRowsAsync();

        string operationId = $"op-recovery-{Guid.NewGuid():N}"[..40];
        await SeedProcessingOperationWithOutboxRowAsync(operationId, 99.99m);

        // «Процесс упал сразу после commit»: PENDING-запись ждёт в БД, канал
        // быстрого пути пуст (submit через API не вызывался).
        _provider.Given(Request.Create().WithPath("/payments").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithBody("""{"providerPaymentId":"pp-recovery-1"}"""));

        using var host = await StartDispatcherHostAsync();

        await WaitUntilAsync(async () =>
        {
            await using var context = _fixture.CreateContext();
            var row = await context.OutboxMessages.SingleOrDefaultAsync(m => m.OperationId == operationId);
            return row?.Status == OutboxStatus.Dispatched;
        }, TimeSpan.FromSeconds(15), "диспетчер доставил PENDING-запись через recovery-скан");

        // Ровно один HTTP-вызов к провайдеру.
        Assert.Single(ProviderRequests());

        await using var checkContext = _fixture.CreateContext();
        var operation = await checkContext.Operations.SingleAsync(o => o.OperationId == operationId);
        Assert.Equal(OperationStatus.Processing, operation.Status);
        Assert.Equal("pp-recovery-1", operation.ProviderPaymentId);

        var events = await checkContext.Events
            .Where(e => e.OperationId == operationId)
            .OrderBy(e => e.EventId)
            .ToListAsync();
        Assert.Contains(events, e => e.Type.ToString() == "ProviderAccepted");
    }

    [Fact]
    public async Task TransientFailure_RetriesWithSameIdempotencyKeyAndBody_UntilDispatched()
    {
        await CleanupOutboxRowsAsync();

        string operationId = $"op-retry-{Guid.NewGuid():N}"[..40];
        await SeedProcessingOperationWithOutboxRowAsync(operationId, 33.33m);

        string expectedBody = $$"""{"operationId":"{{operationId}}","amount":"33.33","currency":"RUB"}""";

        // Первая попытка обрывается 503-м, диспетчер (внутри клиента) делает
        // вторую — уже успешную. Все попытки должны нести одинаковый
        // Idempotency-Key = operationId и одинаковое тело.
        int calls = 0;
        _provider.Given(Request.Create().WithPath("/payments").UsingPost())
            .RespondWith(Response.Create().WithCallback(_ =>
            {
                int n = Interlocked.Increment(ref calls);
                return n == 1
                    ? new ResponseMessage { StatusCode = 503 }
                    : new ResponseMessage
                    {
                        StatusCode = 200,
                        BodyData = new BodyData
                        {
                            DetectedBodyType = BodyType.String,
                            BodyAsString = """{"providerPaymentId":"pp-retry-1"}"""
                        }
                    };
            }));

        using var host = await StartDispatcherHostAsync();

        await WaitUntilAsync(async () =>
        {
            await using var context = _fixture.CreateContext();
            var row = await context.OutboxMessages.SingleOrDefaultAsync(m => m.OperationId == operationId);
            return row?.Status == OutboxStatus.Dispatched;
        }, TimeSpan.FromSeconds(15), "диспетчер доставил запись после повтора");

        var entries = ProviderRequests();
        Assert.True(entries.Length >= 2, $"ожидались минимум две HTTP-попытки (503 -> 200), получено {entries.Length}");

        foreach (var entry in entries)
        {
            Assert.Equal(operationId, entry.RequestMessage.Headers["Idempotency-Key"].ToString());
            Assert.Equal(operationId, entry.RequestMessage.Headers["X-Correlation-ID"].ToString());
            Assert.Equal(expectedBody, entry.RequestMessage.Body);
        }

        await using var checkContext = _fixture.CreateContext();
        var rowAfter = await checkContext.OutboxMessages.SingleAsync(m => m.OperationId == operationId);
        Assert.Equal(OutboxStatus.Dispatched, rowAfter.Status);
        Assert.Equal(0, rowAfter.AttemptCount); // повторы внутри клиента не считаются прогонами диспетчера

        var operation = await checkContext.Operations.SingleAsync(o => o.OperationId == operationId);
        Assert.Equal("pp-retry-1", operation.ProviderPaymentId);
        Assert.Equal(OperationStatus.Processing, operation.Status);
    }

[Fact]
    public async Task StopAsync_DuringSlowProviderCall_FinishesWithinShutdownTimeout_Cleanly()
    {
        await CleanupOutboxRowsAsync();

        string operationId = $"op-slow-{Guid.NewGuid():N}"[..40];
        await SeedProcessingOperationWithOutboxRowAsync(operationId, 5m);

        // Провайдер отвечает намного дольше ShutdownTimeout: HTTP-вызов обязан
        // быть прерван диспетчером по grace-таймауту, а не убит хостом.
        _provider.Given(Request.Create().WithPath("/payments").UsingPost())
            .RespondWith(Response.Create().WithDelay(TimeSpan.FromMinutes(2))
                .WithStatusCode(200).WithBody("""{"providerPaymentId":"pp-slow"}"""));

        using var host = await StartDispatcherHostAsync(
            pollInterval: TimeSpan.FromMilliseconds(200));

        // Даём диспетчеру 2 секунды, чтобы успеть отсканировать строку и уйти
        // в медленный HTTP-вызов; WireMock логирует запись только после
        // завершения ответа, поэтому проверять её по логам нельзя.
        await Task.Delay(TimeSpan.FromSeconds(2));

        var stopwatch = Stopwatch.StartNew();
        await host.StopAsync();
        stopwatch.Stop();

        Assert.True(
            stopwatch.Elapsed <= TimeSpan.FromSeconds(13),
            $"остановка хоста заняла {stopwatch.Elapsed.TotalSeconds:F1} с (ShutdownTimeout = 15 с)");

        // Операция не тронута: осталась PROCESSING, outbox не в DISPATCHED.
        await using var checkContext = _fixture.CreateContext();
        var operation = await checkContext.Operations.SingleAsync(o => o.OperationId == operationId);
        Assert.Equal(OperationStatus.Processing, operation.Status);
        Assert.Null(operation.ProviderPaymentId);

        var row = await checkContext.OutboxMessages.SingleAsync(m => m.OperationId == operationId);
        Assert.NotEqual(OutboxStatus.Dispatched, row.Status);
    }

    /// <summary>
    /// Тест lock-window в двухфазном диспетчере: во время HTTP-вызова к
    /// провайдеру строка outbox НЕ находится под FOR UPDATE. Пробник из
    /// отдельного сеанса Postgres пытается взять строку под lock прямо ВНУТРИ
    /// обработчика WireMock'а (т.е. пока диспетчер ждёт ответа) — при старом
    /// дизайне (транзакция держится на время HTTP) пробник блокировался бы
    /// до таймаута и тест падал.
    /// </summary>
    [Fact]
    public async Task DispatchDoesNotHoldRowLock_DuringProviderHttpCall()
    {
        await CleanupOutboxRowsAsync();

        string operationId = $"op-probe-{Guid.NewGuid():N}"[..40];
        await SeedProcessingOperationWithOutboxRowAsync(operationId, 123.45m);

        var probe = new LockProbeResult();
        _provider.Given(Request.Create().WithPath("/payments").UsingPost())
            .RespondWith(Response.Create().WithCallback(_ =>
            {
                probe = TryAcquireOutboxRowLock(operationId, TimeSpan.FromSeconds(2));
                return new ResponseMessage
                {
                    StatusCode = 200,
                    BodyData = new BodyData
                    {
                        DetectedBodyType = BodyType.String,
                        BodyAsString = """{"providerPaymentId":"pp-probe-1"}"""
                    }
                };
            }));

        using var host = await StartDispatcherHostAsync(
            pollInterval: TimeSpan.FromMilliseconds(200));

        await WaitUntilAsync(async () =>
        {
            await using var context = _fixture.CreateContext();
            var row = await context.OutboxMessages.SingleOrDefaultAsync(m => m.OperationId == operationId);
            return row?.Status == OutboxStatus.Dispatched;
        }, TimeSpan.FromSeconds(15), "диспетчер доставил travel через двухфазный сценарий");

        Assert.True(
            probe.Acquired,
            $"во время HTTP-вызова строку outbox не удалось залочить: {probe.Error}");
        Assert.Single(ProviderRequests());
    }

    /// <summary>
    /// Тест реальной конкурентности двух воркеров (два инстанса диспетчера)
    /// на одной outbox-строке с перекрывающимися HTTP-окнами. Оба воркера
    /// входят в окно (T1 закоммичена, локов нет — это и есть новое поведение),
    /// но фаза Т2 применить результат может только одна: второй воркер видит
    /// строку уже DISPATCHED (или занятой) и пропускает application —
    /// ровно один ProviderAccepted-эффект.
    /// </summary>
    [Fact]
    public async Task TwoWorkers_OverlappingHttpWindows_ExactlyOneApplyEffect()
    {
        await CleanupOutboxRowsAsync();

        string operationId = $"op-overlap-{Guid.NewGuid():N}"[..40];
        await SeedProcessingOperationWithOutboxRowAsync(operationId, 555m);

        _overlapArrivals = 0;
        _overlapSecondArrived.Reset();
        _overlapRelease.Reset();

        // Оба POST входят в handler; первый ждёт, пока появится второй.
        // Важно: суммарное ожидание должно укладываться в 5-секундный таймаут
        // одного HTTP-вызова HttpClientPaymentClient — иначе клиент оборвёт
        // заблокированный вызов и начнёт повторный с новым подвижным окном.
        _provider.Given(Request.Create().WithPath("/payments").UsingPost())
            .RespondWith(Response.Create().WithCallback(_ =>
            {
                int arrival = Interlocked.Increment(ref _overlapArrivals);
                if (arrival == 1)
                {
                    if (!_overlapSecondArrived.Wait(TimeSpan.FromMilliseconds(3000)))
                    {
                        _overlapRelease.Set();
                        return new ResponseMessage
                        {
                            StatusCode = 200,
                            BodyData = new BodyData
                            {
                                DetectedBodyType = BodyType.String,
                                BodyAsString = """{"providerPaymentId":"pp-overlap"}"""
                            }
                        };
                    }
                }
                else
                {
                    _overlapSecondArrived.Set();
                }

                _overlapRelease.Wait(TimeSpan.FromMilliseconds(300));
                return new ResponseMessage
                {
                    StatusCode = 200,
                    BodyData = new BodyData
                    {
                        DetectedBodyType = BodyType.String,
                        BodyAsString = """{"providerPaymentId":"pp-overlap"}"""
                    }
                };
            }));

        using var host1 = await StartDispatcherHostAsync(pollInterval: TimeSpan.FromMilliseconds(200));

        // Первый воркер успел заclaim'ить и уйти в HTTP-ожидание второго.
        await Task.Delay(TimeSpan.FromSeconds(1));

        using var host2 = await StartDispatcherHostAsync(pollInterval: TimeSpan.FromMilliseconds(200));

        await WaitUntilAsync(async () =>
        {
            await using var context = _fixture.CreateContext();
            var row = await context.OutboxMessages.SingleOrDefaultAsync(m => m.OperationId == operationId);
            return row?.Status == OutboxStatus.Dispatched;
        }, TimeSpan.FromSeconds(20), "строка доставлена одним из воркеров");

        Assert.True(
            _overlapArrivals >= 2,
            $"ожидалось перекрытие двух HTTP-окон, пришло {_overlapArrivals} вызов(ов)");

        await using var checkContext = _fixture.CreateContext();
        var operation = await checkContext.Operations.SingleAsync(o => o.OperationId == operationId);
        Assert.Equal(OperationStatus.Processing, operation.Status);
        Assert.Equal("pp-overlap", operation.ProviderPaymentId);

        // Ровно один ProviderAccepted: второй воркер в фазе Т2 увидел
        // устаревшее состояние и не применил результат.
        var appliedEvents = await checkContext.Events
            .CountAsync(e => e.OperationId == operationId && e.Type == EventType.ProviderAccepted);
        Assert.Equal(1, appliedEvents);
    }

    private async Task CleanupOutboxRowsAsync()
    {
        // Класс использует общий с другими тестами контейнер — удаляем всё,
        // что могло остаться после незавершённых прогонов, чтобы сканы
        // следующего теста не подхватывали чужие строки.
        await using var context = _fixture.CreateContext();
        await context.Database.ExecuteSqlRawAsync(
            "DELETE FROM outbox_messages WHERE operation_id LIKE 'op-%'");
        await context.Database.ExecuteSqlRawAsync(
            "DELETE FROM events WHERE operation_id LIKE 'op-%';");
        await context.Database.ExecuteSqlRawAsync(
            "DELETE FROM operations WHERE operation_id LIKE 'op-%';");
    }

    private async Task SeedProcessingOperationWithOutboxRowAsync(string operationId, decimal amount)
    {
        // Эмуляция состояния после commit'а submit-хендлера, до обработки
        // диспетчером: операция в PROCESSING, outbox-запись PENDING.
        await using var context = _fixture.CreateContext();
        var operation = Operation.Create(operationId, amount, "RUB", null, DateTimeOffset.UtcNow);
        Assert.True(operation.TryStartSubmission(), "seed: операция должна перейти в PROCESSING");

        context.Operations.Add(operation);
        context.OutboxMessages.Add(new OutboxMessage(
            operationId,
            idempotencyKey: operationId,
            SeedPayload,
            DateTimeOffset.UtcNow));

        await context.SaveChangesAsync();
    }

    private async Task<IHost> StartDispatcherHostAsync(TimeSpan? pollInterval = null)
    {
        Environment.SetEnvironmentVariable("PROVIDER_URL", _provider.Url);

        var config = new Dictionary<string, string?>
        {
            ["OutboxDispatcher:PollInterval"] = (pollInterval ?? TimeSpan.FromSeconds(1)).ToString()
        };

        var builder = Host.CreateDefaultBuilder(Array.Empty<string>())
            .ConfigureHostConfiguration(configuration => configuration.AddInMemoryCollection(config))
            .ConfigureServices((context, services) =>
            {
                services.AddPaymentPersistence(_fixture.ConnectionString);
                services.AddPaymentProvider(context.Configuration);
                services.AddOutboxDispatcher(context.Configuration);
                services.Configure<HostOptions>(options =>
                    options.ShutdownTimeout = TimeSpan.FromSeconds(15));
            });

        var host = builder.Build();
        await host.StartAsync();
        _hosts.Add(host);
        return host;
    }

    /// <summary>
    /// From an independent Postgres session, tries to take the outbox row under
    /// FOR UPDATE. Success before the timeout = the row is NOT locked by the
    /// dispatcher (no transaction is held across the provider HTTP call).
    /// Failure = another session (the dispatcher) holds the lock on the row.
    /// </summary>
    private LockProbeResult TryAcquireOutboxRowLock(string operationId, TimeSpan timeout)
    {
        var result = new LockProbeResult();
        try
        {
            using var probeContext = _fixture.CreateContext();
            var connection = probeContext.Database.GetDbConnection();
            connection.Open();
            using var command = connection.CreateCommand();
            command.CommandTimeout = (int)timeout.TotalSeconds;
            command.CommandText = "SELECT 1 FROM outbox_messages WHERE operation_id = @p FOR UPDATE";
            var parameter = command.CreateParameter();
            parameter.ParameterName = "p";
            parameter.Value = operationId;
            command.Parameters.Add(parameter);

            object? scalar = command.ExecuteScalar();
            result.Acquired = scalar is not null;
        }
        catch (Exception ex)
        {
            result.Acquired = false;
            result.Error = ex.Message;
        }

        return result;
    }

    private sealed class LockProbeResult
    {
        public bool Acquired { get; set; }

        public string Error { get; set; } = "";
    }

    private WireMock.Logging.ILogEntry[] ProviderRequests()
        => _provider.LogEntries
            .Where(e => e.RequestMessage.Method == "POST")
            .ToArray();

    private static async Task WaitUntilAsync(
        Func<Task<bool>> predicate, TimeSpan timeout, string description)
    {
        var stopwatch = Stopwatch.StartNew();
        while (stopwatch.Elapsed < timeout)
        {
            if (await predicate())
            {
                return;
            }

            await Task.Delay(100);
        }

        Assert.Fail($"Таймаут ожидания: {description}");
    }
}
