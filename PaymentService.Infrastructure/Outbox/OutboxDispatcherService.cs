using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using PaymentService.Application.Repositories;
using PaymentService.Domain.Events;
using PaymentService.Domain.Operations;
using PaymentService.Domain.Outbox;
using PaymentService.Infrastructure.ProviderPayment;

namespace PaymentService.Infrastructure.Outbox;

/// <summary>
/// Фоновый диспетчер transactional outbox. Два источника работы сливаются
/// в один конвейер, так что HTTP-вызов для одной записи выполняется не более
/// одного раза (защита — словарь <c>_inFlight</c> + FOR UPDATE SKIP LOCKED):
///
/// 1. Быстрый путь: <see cref="Channel{T}"/> operationId'ов — после успешного
///    commit'а submit-эндпоинт пишет идентификатор в канал, чтобы HTTP-вызов
///    к провайдеру стартовал сразу, не дожидаясь следующего тика
///    recovery-скана (низкая задержка в штатном пути обработки).
/// 2. Recovery-скан: периодический опрос (дефолт 3 с) PENDING и просроченных
///    FAILED_RETRYABLE записей из outbox_messages. Это и есть требование
///    «автоматически находит незавершённые операции PROCESSING и продолжает
///    отправку» — работает одинаково при обычной работе и сразу после старта
///    контейнера после падения.
///
/// Обработка одной строки разбита на ДВЕ КОРОТКИЕ транзакции с HTTP-вызовом
/// строго между ними (вне всяких транзакций и блокировок):
///  - Транзакция №1 (claim): FOR UPDATE SKIP LOCKED строки outbox +
///    FOR UPDATE строки операции, фиксирует параметры диспетчеризации
///    (amount, currency) и коммитится СРАЗУ — локальные блокировки
///    освобождаются ДО сетевого вызова.
///  - HTTP POST провайдера: без транзакции, без зафиксированных локов БД.
///  - Транзакция №2 (apply): повторный FOR UPDATE outbox-строки и операции,
///    re-check, что никто между фазами не изменил их согласованно (другой
///    прогон уже мог доставить: строка уже DISPATCHED или занята — тогда
///    результат не применяем и выходим), применение исхода (статусы,
///    attempt_count, ProviderAccepted-событие), commit.
///
/// Успех — outbox → Dispatched; Transient — attempt_count++ и повтор через
/// экспоненциальный backoff с джиттером, статус операции остаётся PROCESSING
/// (сетевой сбой не приводит к ложному отказу); успешный ответ с
/// providerPaymentId проставляется на операции с событием ProviderAccepted
/// (финальный статус определяет только callback провайдера).
///
/// Graceful shutdown: по сигналу остановки источники перестают брать новую
/// работу, а начатый HTTP-вызов получает окно
/// <see cref="OutboxDispatcherOptions.ShutdownGracePeriod"/> (дефолт 8 с),
/// после которого принудительно отменяется. Класс не бросает исключений из
/// фоновых циклов.
/// </summary>
public sealed class OutboxDispatcherService : BackgroundService
{
    private readonly Channel<string> _fastPath;
    private readonly Channel<PendingItem> _claims =
        Channel.CreateUnbounded<PendingItem>(new UnboundedChannelOptions { SingleReader = true });

    /// <summary>operationId, уже поставленные в очередь или в работе — защита от гонки двух источников.</summary>
    private readonly ConcurrentDictionary<string, byte> _inFlight = new();

    private readonly OutboxDispatcherOptions _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IProviderPaymentClient _provider;
    private readonly ILogger<OutboxDispatcherService> _logger;

    public OutboxDispatcherService(
        Channel<string> fastPath,
        IOptions<OutboxDispatcherOptions> options,
        IServiceScopeFactory scopeFactory,
        IProviderPaymentClient provider,
        ILogger<OutboxDispatcherService> logger)
    {
        _fastPath = fastPath;
        _options = options.Value;
        _scopeFactory = scopeFactory;
        _provider = provider;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation(
            "Outbox dispatcher started: pollInterval={PollInterval} batchSize={BatchSize} gracePeriod={GracePeriod}",
            _options.PollInterval, _options.BatchSize, _options.ShutdownGracePeriod);

        Task forwarding = ForwardFastPathAsync(stoppingToken);
        Task polling = PollLoopAsync(stoppingToken);
        // Потребитель очереди работает параллельно источникам: claim'ы
        // обрабатываются по мере появления. По сигналу остановки источники
        // перестают порождать работу, а начатый HTTP-вызов получает grace-окно.
        Task draining = DrainClaimsAsync(stoppingToken);

        await Task.WhenAll(forwarding, polling);
        _claims.Writer.TryComplete();

        // Дожидаемся, пока уже взятые claim'ы будут обработаны (или прерваны
        // по grace-таймауту), после чего освобождаем не успевшие обработаться.
        await draining;

        // Claim'ы, не попавшие в обработку до остановки, освобождаем:
        // их строки остались PENDING и будут подхвачены recovery-сканом
        // после следующего старта (Т1 уже закоммичена — без активных локов).
        while (_claims.Reader.TryRead(out PendingItem? leftover))
        {
            _inFlight.TryRemove(leftover.OperationId, out _);
            await leftover.DisposeAsync();
        }

        _logger.LogInformation("Outbox dispatcher stopped gracefully");
    }

    /// <summary>Источник 1: forward из канала submit-эндпоинта (быстрый путь после commit).</summary>
    private async Task ForwardFastPathAsync(CancellationToken cancellationToken)
    {
        try
        {
            while (await _fastPath.Reader.WaitToReadAsync(cancellationToken))
            {
                while (_fastPath.Reader.TryRead(out string? operationId))
                {
                    await ClaimAndEnqueueAsync(operationId, cancellationToken);
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    /// <summary>Источник 2: периодический recovery-скан due-строк outbox.</summary>
    private async Task PollLoopAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(_options.PollInterval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await PollOnceAsync(cancellationToken);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
        }
    }

    private async Task PollOnceAsync(CancellationToken cancellationToken)
    {
        IReadOnlyList<string> dueOperationIds;
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var outbox = scope.ServiceProvider.GetRequiredService<IOutboxRepository>();
            dueOperationIds = await outbox.GetDueOperationIdsAsync(
                _options.BatchSize, DateTimeOffset.UtcNow, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            // Сбой скана не роняет воркер: следующая итерация повторит опрос.
            _logger.LogError(ex, "Outbox recovery scan failed; next poll will retry");
            return;
        }

        foreach (string operationId in dueOperationIds)
        {
            await ClaimAndEnqueueAsync(operationId, cancellationToken);
        }
    }

    /// <summary>
    /// Claim строки outbox — фаза Т1 (короткая): сторожевой <c>_inFlight</c>
    /// обеспечивает один источник для записи, транзакция с FOR UPDATE
    /// SKIP LOCKED удерживает строку ровно на время чтения параметров
    /// диспетчеризации и СРАЗУ коммитится (все локки снимаются до HTTP).
    /// Родившийся claim передаётся в общую очередь обработки БЕЗ открытой
    /// транзакции.
    /// </summary>
    private async Task ClaimAndEnqueueAsync(string operationId, CancellationToken cancellationToken)
    {
        if (!_inFlight.TryAdd(operationId, 0))
        {
            // Запись уже в работе (по быстрому пути или скану) — второй
            // источник HTTP-вызов для неё не делает.
            _logger.LogDebug("Outbox row {OperationId} already claimed by another source; skipping", operationId);
            return;
        }

        AsyncServiceScope scope = _scopeFactory.CreateAsyncScope();
        bool transferred = false;
        try
        {
            var unitOfWork = scope.ServiceProvider.GetRequiredService<IUnitOfWork>();
            var transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);
            try
            {
                var outbox = scope.ServiceProvider.GetRequiredService<IOutboxRepository>();
                var row = await outbox.GetForUpdateByOperationIdAsync(
                    operationId, DateTimeOffset.UtcNow, cancellationToken);

                if (row is null)
                {
                    // Уже Dispatched другим прогоном или FAILED_RETRYABLE с
                    // будущей next_attempt_at — claim снимаем без побочек.
                    await transaction.RollbackAsync(CancellationToken.None);
                    return;
                }

                // Операцию читаем с FOR UPDATE в той же короткой Т1: фиксируем
                // параметры диспетчеризации, не открывая лок на время HTTP.
                // Источник значений — строка операции (не OutboxMessage.Payload):
                // канон исключает рассинхронизацию с данными операции (см.
                // комментарий к OutboxMessage.Payload).
                var operations = scope.ServiceProvider.GetRequiredService<IOperationRepository>();
                var operation = await operations.GetForUpdateAsync(operationId, cancellationToken);
                if (operation is null)
                {
                    // Строка ссылается на отсутствующую операцию: доставлять
                    // нечего, помечаем сразу (всё в короткой Т1) и выходим.
                    _logger.LogError(
                        "Outbox row {OperationId} references a missing operation; marking dispatched to stop retries",
                        operationId);
                    row.MarkDispatched(DateTimeOffset.UtcNow);
                    await unitOfWork.SaveChangesAsync(cancellationToken);
                    await transaction.CommitAsync(CancellationToken.None);
                    return;
                }

                var item = new PendingItem(
                    operationId, operation.Amount, operation.Currency, scope);

                // Фаза Т1 завершена: коммитим СРАЗУ — локки outbox-строки и
                // операции отпущены ДО сетевого вызова провайдера.
                await transaction.CommitAsync(CancellationToken.None);
                await _claims.Writer.WriteAsync(item, cancellationToken);
                transferred = true;
            }
            finally
            {
                if (!transferred)
                {
                    // Транзакция либо закрыта выше в null-ветках (уже
                    // rollback/commit), либо ни разу не коммитилась — dispose
                    // незакоммиченной транзакции EF сам откатывает.
                    await transaction.DisposeAsync();
                }
            }
        }
        catch (OperationCanceledException ex) when (cancellationToken.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "Claim cancelled during shutdown: operationId={OperationId}", operationId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to claim outbox row {OperationId}", operationId);
        }
        finally
        {
            if (!transferred)
            {
                await scope.DisposeAsync();
                _inFlight.TryRemove(operationId, out _);
            }
        }
    }

    /// <summary>
    /// Потребитель очереди claim'ов. По сигналу остановки новые claim'ы не
    /// принимаются, текущий HTTP-вызов получает grace-окно
    /// <see cref="OutboxDispatcherOptions.ShutdownGracePeriod"/>.
    /// </summary>
    private async Task DrainClaimsAsync(CancellationToken stoppingToken)
    {
        while (true)
        {
            bool hasItems;
            try
            {
                hasItems = await _claims.Reader.WaitToReadAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                return; // остановка: канал всё равно завершается выше.
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (!hasItems)
            {
                break; // канал завершён.
            }

            if (!_claims.Reader.TryRead(out PendingItem? item))
            {
                break;
            }

            using var itemCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            Task processing = ProcessItemAsync(item, itemCts.Token);

            if (stoppingToken.IsCancellationRequested)
            {
                // Уже остановка: начатая работа получает grace, после которого
                // принудительно прерывается.
                if (await Task.WhenAny(processing, Task.Delay(_options.ShutdownGracePeriod)) != processing)
                {
                    _logger.LogWarning(
                        "Shutdown grace expired for in-flight dispatch; cancelling operationId={OperationId}",
                        item.OperationId);
                    itemCts.Cancel();
                }
            }

            try
            {
                await processing;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                _logger.LogInformation(
                    "In-flight dispatch cancelled during shutdown: operationId={OperationId}", item.OperationId);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Outbox dispatch failed: operationId={OperationId}", item.OperationId);
            }
            finally
            {
                _inFlight.TryRemove(item.OperationId, out _);
                await item.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// Обработка одного claim'а: HTTP-вызов провайдера выполняется СТРОГО ВНЕ
    /// транзакций (Т1 уже закоммичена, locks освобождены), после чего фаза Т2
    /// снова блокирует outbox-строку и операцию (FOR UPDATE), перепроверяет,
    /// что состояние всё ещё согласованно (никто не доставил строку между
    /// фазами), и применяет результат.
    /// </summary>
    private async Task ProcessItemAsync(PendingItem item, CancellationToken cancellationToken)
    {
        // Вызов провайдера вне транзакции: параметры диспетчеризации
        // зафиксированы в короткой Т1; исключения клиент не бросает —
        // Transient возвращает исчерпание внутренних ретраев.
        var dispatchStopwatch = Stopwatch.StartNew();
        ProviderSubmitResult submit = await _provider.SubmitPaymentAsync(
            item.OperationId, item.Amount, item.Currency, cancellationToken);
        dispatchStopwatch.Stop();

        var services = item.Scope.ServiceProvider;
        var outbox = services.GetRequiredService<IOutboxRepository>();
        var operations = services.GetRequiredService<IOperationRepository>();
        var events = services.GetRequiredService<IEventRepository>();
        var unitOfWork = services.GetRequiredService<IUnitOfWork>();

        // Фаза Т2 (короткая): re-check + применение результата.
        ITransaction? transaction = null;
        bool applied = false;
        try
        {
            transaction = await unitOfWork.BeginTransactionAsync(cancellationToken);

            // Повторный claim FOR UPDATE SKIP LOCKED. Если между фазами другой
            // прогон уже доставил строку (DISPATCHED) или занял её — запрос
            // вернёт null, и мы НЕ применяем результат (HTTP уже отдан, но
            // эффект в нашей БД — нулевой; повторный HTTP идемпотентен для
            // провайдера через Idempotency-Key).
            var row = await outbox.GetForUpdateByOperationIdAsync(
                item.OperationId, DateTimeOffset.UtcNow, cancellationToken);

            if (row is not null)
            {
                // Свежее состояние операции после HTTP-вызова: ранний callback
                // провайдера мог успеть её финализировать (гонка «callback
                // раньше HTTP-ответа»).
                var operation = await operations.GetForUpdateAsync(item.OperationId, cancellationToken);
                if (operation is null)
                {
                    _logger.LogError(
                        "Outbox row {OperationId} references a missing operation; marking dispatched to stop retries",
                        item.OperationId);
                    row.MarkDispatched(DateTimeOffset.UtcNow);
                }
                else
                {
                    int dispatchAttempt = row.AttemptCount + 1;
                    switch (submit.Status)
                    {
                        case ProviderSubmitStatus.Accepted:
                            await ApplyProviderAcceptedAsync(
                                operation, submit.ProviderPaymentId!, events, cancellationToken);
                            row.MarkDispatched(DateTimeOffset.UtcNow);
                            _logger.LogInformation(
                                "Outbox row dispatched: operationId={OperationId} providerPaymentId={ProviderPaymentId} attempt={Attempt} outcome={Outcome} durationMs={DurationMs:F0}",
                                item.OperationId, submit.ProviderPaymentId, dispatchAttempt, "Accepted",
                                dispatchStopwatch.Elapsed.TotalMilliseconds);
                            break;

                        case ProviderSubmitStatus.Transient:
                            // Прямое требование: «сетевой сбой не приводит к ложному
                            // отказу» — операция остаётся PROCESSING, backoff решает,
                            // когда повторимся.
                            row.RegisterAttempt();
                            row.MarkFailedRetryable(
                                DateTimeOffset.UtcNow + OutboxBackoff.ForAttempt(row.AttemptCount));
                            _logger.LogWarning(
                                "Outbox row scheduled for retry: operationId={OperationId} providerPaymentId={ProviderPaymentId} attempt={Attempt} outcome={Outcome} durationMs={DurationMs:F0} nextAttemptAt={NextAttemptAt} reason={Reason}",
                                item.OperationId, submit.ProviderPaymentId, dispatchAttempt, "TransientFailure",
                                dispatchStopwatch.Elapsed.TotalMilliseconds, row.NextAttemptAt, submit.Reason);
                            break;

                        case ProviderSubmitStatus.Fatal:
                            // Осмысленный отказ провайдера: операция остаётся
                            // PROCESSING (финал — только за callback'ом), запись
                            // перечитывается позднее.
                            row.RegisterAttempt();
                            row.MarkFailedRetryable(DateTimeOffset.UtcNow + OutboxBackoff.FatalReexamineInterval);
                            _logger.LogError(
                                "Outbox row hit fatal provider result: operationId={OperationId} attempt={Attempt} outcome={Outcome} durationMs={DurationMs:F1} reason={Reason}",
                                item.OperationId, dispatchAttempt, "Fatal",
                                dispatchStopwatch.Elapsed.TotalMilliseconds, submit.Reason);
                            break;

                        default:
                            throw new InvalidOperationException($"Unknown provider submit status: {submit.Status}");
                    }
                }

                await unitOfWork.SaveChangesAsync(cancellationToken);
                await transaction.CommitAsync(CancellationToken.None);
                applied = true;
            }
            else
            {
                // Строка уже не принадлежит нам (DISPATCHED другим прогоном или
                // занята/не созрела) — коммитить нечего, выходим через пустой
                // rollback: изменения в БД не вносятся.
                _logger.LogDebug(
                    "Outbox row {OperationId} is no longer claimable in apply phase; skipping result application",
                    item.OperationId);
            }
        }
        finally
        {
            if (!applied && transaction is not null)
            {
                try
                {
                    await transaction.RollbackAsync(CancellationToken.None);
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "Apply-phase rollback failed for {OperationId}", item.OperationId);
                }
            }

            if (transaction is not null)
            {
                await transaction.DisposeAsync();
            }
        }
    }

    /// <summary>
    /// «Провайдер принял платёж»: проставляем providerPaymentId и событие
    /// ProviderAccepted. Если операция уже финализирована ранним callback'ом —
    /// статус не трогаем; providerPaymentId ставим, только если он ещё не
    /// занят (и не конфликтует). Финальный статус операции вне нашей
    /// компетенции.
    /// </summary>
    private async Task ApplyProviderAcceptedAsync(
        Operation operation, string providerPaymentId, IEventRepository events, CancellationToken cancellationToken)
    {
        if (operation.ProviderPaymentId is null)
        {
            operation.TrySetProviderPaymentId(providerPaymentId);
            await events.AppendAsync(new OperationEvent(
                operation.OperationId,
                EventType.ProviderAccepted,
                fromStatus: OperationStatus.Processing,
                toStatus: OperationStatus.Processing,
                message: $"Provider accepted payment; providerPaymentId = {providerPaymentId}",
                occurredAt: DateTimeOffset.UtcNow),
                cancellationToken);
            return;
        }

        if (string.Equals(operation.ProviderPaymentId, providerPaymentId, StringComparison.Ordinal))
        {
            // Ранний callback уже проставил тот же идентификатор — ничего не трогаем.
            _logger.LogInformation(
                "ProviderPaymentId already set: operationId={OperationId}", operation.OperationId);
            return;
        }

        // Конфликт идентификаторов: другой прогон провайдера уже отдал его.
        // Статус операции не трогаем — конфликт решит callback.
        _logger.LogWarning(
            "ProviderPaymentId mismatch ignored: operationId={OperationId} existing={Existing} received={Received}",
            operation.OperationId, operation.ProviderPaymentId, providerPaymentId);
    }

    /// <summary>
    /// Claim outbox-строки между фазой Т1 и применением результата (Т2):
    /// носит только параметры диспетчеризации, зафиксированные в Т1,
    /// и scope; открытой транзакции в руках у обработчика НЕТ.
    /// </summary>
    private sealed class PendingItem : IAsyncDisposable
    {
        public PendingItem(string operationId, decimal amount, string currency, AsyncServiceScope scope)
        {
            OperationId = operationId;
            Amount = amount;
            Currency = currency;
            Scope = scope;
        }

        public string OperationId { get; }

        public decimal Amount { get; }

        public string Currency { get; }

        public AsyncServiceScope Scope { get; }

        public ValueTask DisposeAsync() => Scope.DisposeAsync();
    }
}