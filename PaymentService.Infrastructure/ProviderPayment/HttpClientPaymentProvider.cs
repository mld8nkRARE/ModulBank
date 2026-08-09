using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using PaymentService.Application.Metrics;
using PaymentService.Infrastructure.Outbox;
using Polly;
using Polly.Retry;

namespace PaymentService.Infrastructure.ProviderPayment;

/// <summary>
/// Реализация провайдера поверх HttpClient: POST /payments с заголовками
/// Idempotency-Key и X-Correlation-ID (оба равны operationId) и телом
/// { operationId, amount, currency }.
///
/// Политика ретраев (Polly, напрямую):
///  - ретраятся ТОЛЬКО HttpRequestException, таймауты и HTTP 503;
///    4xx и прочие ответы возвращаются как Fatal без ретраев;
///  - максимум 4 попытки, экспоненциальный backoff (200 мс, множитель 2)
///    с полным jitter (случайный множитель 0.5–1.5);
///  - таймаут одного HTTP-вызова — 5 с;
///  - после исчерпания попыток возвращается Transient с причиной (не бросаем
///    исключение), чтобы диспетчер перевёл outbox в FAILED_RETRYABLE.
///
/// Тело сериализуется один раз и переиспользуется каждой попыткой, поэтому
/// под одним Idempotency-Key в разные попытки не могут уйти разные данные.
/// Каждая попытка логируется структурно (OperationId, Attempt, DurationMs,
/// Outcome).
/// </summary>
public sealed class HttpClientPaymentClient : IProviderPaymentClient
{
    private const string SubmitRelativePath = "payments";
    private const int MaxAttempts = 4;
    private static readonly TimeSpan AttemptTimeout = TimeSpan.FromSeconds(5);
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly HttpClient _httpClient;
    private readonly ILogger<HttpClientPaymentClient> _logger;
    private readonly PaymentMetrics? _metrics;
    private readonly ResiliencePipeline<ProviderSubmitResult> _pipeline;

    public HttpClientPaymentClient(
        HttpClient httpClient,
        ILogger<HttpClientPaymentClient> logger,
        PaymentMetrics? metrics = null)
    {
        _httpClient = httpClient;
        _logger = logger;
        _metrics = metrics;

        _pipeline = new ResiliencePipelineBuilder<ProviderSubmitResult>()
            .AddRetry(new RetryStrategyOptions<ProviderSubmitResult>
            {
                MaxRetryAttempts = MaxAttempts - 1,
                DelayGenerator = static args => new ValueTask<TimeSpan?>(FullJitterBackoff(args.AttemptNumber)),
                ShouldHandle = static args => new ValueTask<bool>(ShouldRetry(args.Outcome)),
                OnRetry = args =>
                {
                    _metrics?.ProviderRetryScheduled();
                    _logger.LogInformation(
                        "Provider submit retry scheduled: attempt={NextAttempt} delayMs={DelayMs:F0}",
                        args.AttemptNumber + 2,
                        args.RetryDelay.TotalMilliseconds);
                    return ValueTask.CompletedTask;
                }
            })
            .Build();
    }

    public async Task<ProviderSubmitResult> SubmitPaymentAsync(
        string operationId,
        decimal amount,
        string currency,
        CancellationToken cancellationToken = default)
    {
        // Сериализация строго один раз: контракт на провайдера неизменен
        // между попытками, чтобы под одним Idempotency-Key не уехали разные тела.
        // amount передаётся строкой с фиксированной точностью 2 знака (0.00):
        // provider-simulator отклоняет JSON-числа для amount — строгий тип string.
        string payload = JsonSerializer.Serialize(
            new ProviderSubmitContract(
                operationId,
                amount.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture),
                currency),
            JsonOptions);

        int attempts = 0;
        var result = await _pipeline.ExecuteAsync(
            async context =>
            {
                int attemptNumber = Interlocked.Increment(ref attempts);
                return await SubmitSingleAttemptAsync(
                    operationId, payload, attemptNumber, cancellationToken);
            },
            cancellationToken);

        if (result.Status == ProviderSubmitStatus.Transient)
        {
            _logger.LogWarning(
                "Provider submit attempts exhausted: operationId={OperationId} attempts={Attempts} reason={Reason}",
                operationId, MaxAttempts, result.Reason);
        }

        return result;
    }

    private async Task<ProviderSubmitResult> SubmitSingleAttemptAsync(
        string operationId, string payload, int attemptNumber, CancellationToken cancellationToken)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, SubmitRelativePath)
        {
            Content = new StringContent(payload, Encoding.UTF8, "application/json")
        };
        request.Headers.Add("Idempotency-Key", operationId);
        request.Headers.Add("X-Correlation-ID", operationId);

        // Таймаут на один HTTP-вызов — 5 с; связан с отменой запроса.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(AttemptTimeout);

        var stopwatch = Stopwatch.StartNew();
        ProviderSubmitResult result;
        string outcome;

        try
        {
            using var response = await _httpClient.SendAsync(request, timeoutCts.Token);
            string responseBody = await response.Content.ReadAsStringAsync(timeoutCts.Token);

            if (response.IsSuccessStatusCode)
            {
                string? providerPaymentId = TryReadProviderPaymentId(responseBody);
                if (providerPaymentId is null)
                {
                    result = ProviderSubmitResult.Fatal(
                        $"Accepted response without providerPaymentId: {responseBody}");
                    outcome = "Fatal-NoProviderPaymentId";
                }
                else
                {
                    result = ProviderSubmitResult.Accepted(providerPaymentId);
                    outcome = "Accepted";
                }
            }
            else if (response.StatusCode == HttpStatusCode.ServiceUnavailable)
            {
                result = ProviderSubmitResult.Transient("HTTP 503 Service Unavailable");
                outcome = "Http503";
            }
            else
            {
                result = ProviderSubmitResult.Fatal(
                    $"HTTP {(int)response.StatusCode}: {Truncate(responseBody, 200)}");
                outcome = $"Http{(int)response.StatusCode}";
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException ex)
        {
            result = ProviderSubmitResult.Transient(
                $"Timeout after {AttemptTimeout.TotalSeconds:F0}s: {ex.Message}");
            outcome = "Timeout";
        }
        catch (HttpRequestException ex)
        {
            result = ProviderSubmitResult.Transient($"HttpRequestException: {ex.Message}");
            outcome = "ConnectionError";
        }
        catch (Exception ex)
        {
            result = ProviderSubmitResult.Fatal($"{ex.GetType().Name}: {ex.Message}");
            outcome = "Fatal";
        }

        _logger.LogInformation(
            "Provider submit attempt: operationId={OperationId} providerPaymentId={ProviderPaymentId} attempt={Attempt} durationMs={DurationMs:F0} outcome={Outcome}",
            operationId, result.ProviderPaymentId, attemptNumber, stopwatch.Elapsed.TotalMilliseconds, outcome);

        _metrics?.ProviderCallAttempt(outcome == "Accepted" ? "success" : "transient_failure");

        return result;
    }

    private static bool ShouldRetry(Outcome<ProviderSubmitResult> outcome)
    {
        if (outcome.Exception is not null)
        {
            return outcome.Exception is HttpRequestException;
        }

        // Transient — единственный результат, который имеет смысл повторить.
        return outcome.Result?.Status == ProviderSubmitStatus.Transient;
    }

    private static TimeSpan FullJitterBackoff(int attemptsSoFar)
    {
        // Экспоненциальный backoff с полным разрешенным jitter 0.5–1.5
        // к рассчитанной задержке, чтобы избежать thundering herd.
        // Тот же алгоритм, что диспетчер outbox применяет между прогонами.
        return OutboxBackoff.ForAttempt(attemptsSoFar + 1);
    }

    private static string? TryReadProviderPaymentId(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            return document.RootElement.TryGetProperty("providerPaymentId", out var property)
                ? property.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Truncate(string value, int maxLength)
        => value.Length <= maxLength ? value : value[..maxLength];

    /// <summary>Контракт тела запроса к провайдеру (строгий набор полей; amount — строка).</summary>
    private sealed record ProviderSubmitContract(string OperationId, string Amount, string Currency);
}