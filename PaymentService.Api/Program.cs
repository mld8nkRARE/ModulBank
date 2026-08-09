using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Channels;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using PaymentService.Api.Contracts;
using PaymentService.Application;
using PaymentService.Application.Metrics;
using PaymentService.Application.Operations;
using PaymentService.Domain.Operations;
using PaymentService.Infrastructure;
using PaymentService.Infrastructure.Outbox;
using PaymentService.Infrastructure.Persistence;
using PaymentService.Infrastructure.Telemetry;
using Polly;
using Polly.Retry;
using Serilog;
using Serilog.Context;
using Serilog.Formatting.Compact;

var builder = WebApplication.CreateBuilder(args);

// Serilog: JSON в stdout, обогащение контекстом (CorrelationId/OperationId).
builder.Host.UseSerilog((context, services, loggerConfiguration) => loggerConfiguration
    .ReadFrom.Configuration(context.Configuration)
    .Enrich.FromLogContext()
    .WriteTo.Console(new CompactJsonFormatter()));

string connectionString = builder.Configuration.GetConnectionString("Payments")
    ?? throw new InvalidOperationException("Connection string 'Payments' is not configured.");

builder.Services.AddPaymentPersistence(connectionString);
builder.Services.AddApplication();
builder.Services.AddPaymentProvider(builder.Configuration);

// Метрики (Промт 9): бизнес-счётчики выставляются через OpenTelemetry,
// экспортируются в Prometheus text format на эндпоинте /metrics (скрейп).
// Приватный эндпоинт: в README/контрактах не афишируется.
builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics
        .AddMeter(PaymentMetrics.MeterName)
        .AddPrometheusExporter());
builder.Services.AddSingleton<PaymentMetricsGauges>();

// Фоновый диспетчер outbox: быстрый путь (канал после submit) + recovery-скан.
// Конфигурация — секция OutboxDispatcher в appsettings.json.
builder.Services.AddOutboxDispatcher(builder.Configuration);

// Docker не должен убивать процесс SIGKILL'ом раньше, чем диспетчер корректно
// остановится: grace для начатых HTTP-вызовов 8 с + запас на дообработку
// очереди. 15 с > 8 с (ShutdownGracePeriod).
builder.Services.Configure<HostOptions>(options =>
    options.ShutdownTimeout = TimeSpan.FromSeconds(15));

// Строгая сериализация: неизвестные поля игнорируются (поведение по умолчанию
// System.Text.Json), лишние/неверные типы отклоняются 400 на этапе привязки.
builder.Services.ConfigureHttpJsonOptions(options =>
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);

// Тело запроса ограничено 64 КБ на всех эндпоинтах.
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 64 * 1024);

var app = builder.Build();

// Гейджи создаются лениво DI: активируем инструменты до первого скрейпа.
_ = app.Services.GetRequiredService<PaymentMetricsGauges>();

// Глобальный обработчик исключений: полная ошибка в лог, клиенту — нейтральное
// тело без стектрейсов и внутренних деталей. Битые тела запросов -> 400.
app.UseExceptionHandler(exceptionHandlerApp =>
{
    exceptionHandlerApp.Run(async httpContext =>
    {
        var exception = httpContext.Features.Get<IExceptionHandlerFeature>()?.Error;
        var logger = httpContext.RequestServices.GetRequiredService<ILoggerFactory>()
            .CreateLogger("GlobalExceptionHandler");

        switch (exception)
        {
            case BadHttpRequestException:
            case JsonException:
                logger.LogWarning("Request body could not be parsed: {ErrorType} {Message}",
                    exception.GetType().Name, exception.Message);
                httpContext.Response.StatusCode = StatusCodes.Status400BadRequest;
                await httpContext.Response.WriteAsJsonAsync(new { message = "Request body is invalid." });
                return;
            default:
                logger.LogError(exception, "Unhandled exception for request {SendTraceId} {HttpMethod} {Path}",
                    httpContext.TraceIdentifier, httpContext.Request.Method, httpContext.Request.Path);
                httpContext.Response.StatusCode = StatusCodes.Status500InternalServerError;
                await httpContext.Response.WriteAsJsonAsync(new { message = "Internal server error." });
                return;
        }
    });
});

// Корреляция: берём/генерируем CorrelationId, событийно помечаем OperationId
// из маршрута; обогащаем Serilog LogContext и отвечаем заголовком.
app.UseRouting();
app.Use(async (httpContext, next) =>
{
    string? correlationId = httpContext.Request.Headers["X-Correlation-ID"].FirstOrDefault();
    string? operationId = httpContext.Request.RouteValues["operationId"] as string;

    correlationId ??= operationId ?? Guid.NewGuid().ToString("N");
    httpContext.Response.Headers.TryAdd("X-Correlation-ID", correlationId);

    using (LogContext.PushProperty("CorrelationId", correlationId))
    using (operationId is null ? null : LogContext.PushProperty("OperationId", operationId))
    {
        await next(httpContext);
    }
});

// Миграции накатываются при старте одинаково в контейнере и локально.
// Retry (Polly): Postgres может быть "healthy" по pg_isready, но ещё не
// принимать новые подключения/таблицы. Фиксированная пауза 2с, до 10 попыток —
// compose поднимается детерминированно даже без хард-ожидания готовности схемы.
using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
    var migrationPipeline = new ResiliencePipelineBuilder()
        .AddRetry(new RetryStrategyOptions
        {
            MaxRetryAttempts = 9,
            Delay = TimeSpan.FromSeconds(2),
            ShouldHandle = new PredicateBuilder().Handle<Exception>()
        })
        .Build();
    await migrationPipeline.ExecuteAsync(async token => await dbContext.Database.MigrateAsync(token));
}

app.MapGet("/health", async (PaymentDbContext dbContext, CancellationToken requestAborted) =>
{
    using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(requestAborted);
    timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

    try
    {
        var connection = dbContext.Database.GetDbConnection();
        await connection.OpenAsync(timeoutCts.Token);
        await using var command = connection.CreateCommand();
        command.CommandText = "SELECT 1";
        await command.ExecuteScalarAsync(timeoutCts.Token);
        await connection.CloseAsync();
        return Results.Ok(new { status = "healthy" });
    }
    catch (OperationCanceledException)
    {
        return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
    }
});

// Эндпоинт скрейпа метрик в Prometheus text format (см. регистрацию
// AddOpenTelemetry выше). GET /metrics не ограничен Kestrel body-limit
// (у него нет тела запроса).
app.MapPrometheusScrapingEndpoint("/metrics");

app.MapPost("/operations", async (
    CreateOperationRequest request,
    CreateOperationHandler handler,
    CancellationToken cancellationToken) =>
{
    string? validationError = ValidateCreateRequest(request);
    if (validationError is not null)
    {
        return Results.BadRequest(new { message = validationError });
    }

    // /operations не имеет operationId в маршруте — он приходит в теле:
    // кладём его в LogContext до разбора (middleware берёт его только из route).
    using (LogContext.PushProperty("OperationId", request.OperationId!.Trim()))
    {
        try
        {
            var operationDto = await handler.HandleAsync(new CreateOperationCommand(
                request.OperationId!.Trim(),
                decimal.Parse(request.Amount!, System.Globalization.CultureInfo.InvariantCulture),
                request.Currency!.Trim(),
                string.IsNullOrWhiteSpace(request.Description) ? null : request.Description.Trim()),
                cancellationToken);

            var response = new OperationResponse
            {
                OperationId = operationDto.OperationId,
                Amount = operationDto.Amount,
                Currency = operationDto.Currency,
                Description = operationDto.Description,
                Status = EnumName.ToSnapshot(operationDto.Status),
                ProviderPaymentId = operationDto.ProviderPaymentId
            };
            return Results.Created($"/operations/{operationDto.OperationId}", response);
        }
        catch (OperationAlreadyExistsException ex)
        {
            return Results.Conflict(new { message = ex.Message });
        }
        catch (PaymentService.Domain.Operations.ProviderPaymentIdConflictException ex)
        {
            return Results.Conflict(new { message = ex.Message });
        }
    }
});

app.MapPost("/operations/{operationId}/submit", async (
    string operationId,
    SubmitOperationHandler handler,
    Channel<string> submitChannel,
    CancellationToken cancellationToken) =>
{
    var result = await handler.HandleAsync(operationId, cancellationToken);

    switch (result.Kind)
    {
        case SubmitOutcomeKind.NotFound:
            return Results.NotFound(new { message = $"Operation '{operationId}' was not found." });

        case SubmitOutcomeKind.AlreadyProcessed:
            return Results.Ok(OperationResponse.FromDto(result.Operation));

        case SubmitOutcomeKind.Submitted:
            // Уведомление диспетчера выполняется ПОСЛЕ commit (вне транзакции).
            // TryWrite не блокирует: при полном канале запись отбрасывается — 
            // recovery-скан (Промт 6) всё равно подберёт PENDING-запись из БД.
            submitChannel.Writer.TryWrite(operationId);
            return Results.Accepted(
                $"/operations/{operationId}",
                OperationResponse.FromDto(result.Operation));

        default:
            return Results.StatusCode(StatusCodes.Status500InternalServerError);
    }
});

app.MapGet("/operations/{operationId}", async (
    string operationId,
    GetOperationHandler handler,
    CancellationToken cancellationToken) =>
{
    var operation = await handler.HandleAsync(operationId, cancellationToken);
    if (operation is null)
    {
        return Results.NotFound(new { message = $"Operation '{operationId}' was not found." });
    }

    return Results.Json(new OperationResponse
    {
        OperationId = operation.OperationId,
        Amount = operation.Amount,
        Currency = operation.Currency,
        Description = operation.Description,
        Status = EnumName.ToSnapshot(operation.Status),
        ProviderPaymentId = operation.ProviderPaymentId
    });
});

app.MapGet("/operations/{operationId}/events", async (
    string operationId,
    GetOperationEventsHandler handler,
    CancellationToken cancellationToken) =>
{
    var events = await handler.HandleAsync(operationId, cancellationToken);
    return events is null
        ? Results.NotFound(new { message = $"Operation '{operationId}' was not found." })
        : Results.Json(events.Select(OperationEventResponse.FromDomain));
});

app.MapPost("/receipts", async (
    ReceiptRequest request,
    ApplyReceiptHandler handler,
    ILoggerFactory loggerFactory,
    CancellationToken cancellationToken) =>
{
    string? validationError = ValidateReceiptRequest(request);
    if (validationError is not null)
    {
        return Results.BadRequest(new { message = validationError });
    }

    var result = request.Result switch
    {
        "COMPLETED" => ReceiptResult.Success,
        _ => ReceiptResult.Rejected
    };

    // /receipts также без operationId в маршруте: помещаем в LogContext,
    // чтобы логи обработки квитанции несли идентификатор операции.
    using (LogContext.PushProperty("OperationId", request.OperationId!.Trim()))
    {
        var outcome = await handler.HandleAsync(
            request.OperationId!.Trim(),
            request.ProviderPaymentId!.Trim(),
            result,
            cancellationToken);

        switch (outcome.Kind)
        {
            case ApplyReceiptOutcomeKind.NotFound:
                // Неизвестная операция: провайдер не должен слать по ней квитанции.
                // Логируем warning с полным телом квитанции для расследования.
                loggerFactory.CreateLogger("ReceiptsEndpoint").LogWarning(
                    "Receipt for unknown operation ignored: {ReceiptBody}",
                    JsonSerializer.Serialize(request));
                return Results.NotFound(new { message = $"Operation '{request.OperationId}' was not found." });

            case ApplyReceiptOutcomeKind.ProviderIdConflict:
                // Рассинхронизация с провайдером: сигнальный error в лог.
                loggerFactory.CreateLogger("ReceiptsEndpoint").LogError(
                    "Receipt providerPaymentId mismatch: operationId={OperationId} existing={Existing} received={Received}",
                    request.OperationId, outcome.Operation.ProviderPaymentId, request.ProviderPaymentId);
                return Results.Conflict(new
                {
                    message = $"Receipt providerPaymentId '{request.ProviderPaymentId}' does not match operation '{request.OperationId}'."
                });

            case ApplyReceiptOutcomeKind.Applied:
            case ApplyReceiptOutcomeKind.DuplicateIgnored:
            case ApplyReceiptOutcomeKind.LateConflictIgnored:
                return Results.NoContent();

            default:
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
        }
    }
});

app.Run();

static string? ValidateCreateRequest(CreateOperationRequest request)
{
    if (string.IsNullOrWhiteSpace(request.OperationId))
    {
        return "operationId is required and must be a non-empty string.";
    }

    if (string.IsNullOrWhiteSpace(request.Amount) ||
        !System.Text.RegularExpressions.Regex.IsMatch(request.Amount, @"^\d+(\.\d{1,2})?$"))
    {
        return "amount must be a decimal string in the format ^\\d+(\\.\\d{1,2})?$.";
    }

    if (!decimal.TryParse(request.Amount, System.Globalization.CultureInfo.InvariantCulture, out decimal amount) ||
        amount <= 0)
    {
        return "amount must be greater than zero.";
    }

    if (!string.Equals(request.Currency, "RUB", StringComparison.Ordinal))
    {
        return "currency must be exactly 'RUB'.";
    }

    return null;
}

static string? ValidateReceiptRequest(ReceiptRequest request)
{
    if (string.IsNullOrWhiteSpace(request.ProviderPaymentId))
    {
        return "providerPaymentId is required and must be a non-empty string.";
    }

    if (string.IsNullOrWhiteSpace(request.OperationId))
    {
        return "operationId is required and must be a non-empty string.";
    }

    if (!string.Equals(request.Result, "COMPLETED", StringComparison.Ordinal) &&
        !string.Equals(request.Result, "REJECTED", StringComparison.Ordinal))
    {
        return "result must be either 'COMPLETED' or 'REJECTED'.";
    }

    return null;
}

public partial class Program;