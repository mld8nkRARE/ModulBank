using System.Text.Json;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using PaymentService.Api.Endpoints;
using PaymentService.Application;
using PaymentService.Application.Metrics;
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

// Метрики: бизнес-счётчики выставляются через OpenTelemetry и экспортируются
// в Prometheus text format на эндпоинте /metrics (скрейп). Эндпоинт публичный,
// без какой-либо авторизации (задание не требует auth) — это эндпоинт,
// не входящий в обязательный контракт API, поэтому в README/контрактах он описан как вспомогательный.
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
app.Use(
async (
    HttpContext httpContext,
    RequestDelegate next) =>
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

// Маршруты. Каждая группа выносит свои эндпоинты, валидаторы и контракты.
app.MapHealthEndpoints();
app.MapOperationsEndpoints();
app.MapReceiptsEndpoints();

// Эндпоинт скрейпа метрик в Prometheus text format (см. регистрацию
// AddOpenTelemetry выше). GET /metrics не ограничен Kestrel body-limit
// (у него нет тела запроса).
app.MapPrometheusScrapingEndpoint("/metrics");

app.Run();

public partial class Program;