using System.Globalization;
using System.Net;
using System.Net.Http.Json;
using PaymentService.Api.Contracts;

namespace PaymentService.Api.Tests;

/// <summary>
/// Тесты эндпоинта метрик /metrics (Prometheus text format): присутствие всех
/// объявленных семейств метрик (список — в <see cref="ExpectedFamilies"/>) и
/// рост счётчиков на жизненном цикле операции.
///
/// Счётчики кумулятивные и общие на фикстуру, поэтому проверки — только
/// дельта-сравнения (>= before + 1); скрейп кэшируется экспортёром (~300 мс),
/// поэтому поллингуем /metrics до появления нужного значения.
/// </summary>
[Collection("api")]
public sealed class MetricsEndpointTests
{
    private static readonly string[] ExpectedFamilies =
    {
        "operations_created_total",
        "operations_finalized_total",
        "provider_call_attempts_total",
        "provider_retries_total",
        "receipts_processed_total",
        "operations_in_processing_current",
        "outbox_backlog_size",
        "outbox_oldest_pending_age_seconds"
    };

    private readonly HttpClient _client;

    public MetricsEndpointTests(ApiFixture fixture)
    {
        _client = fixture.Factory.CreateClient();
    }

    [Fact]
    public async Task MetricsEndpoint_ExposesAllExpectedFamilies()
    {
        // Полный жизненный цикл: create -> submit -> receipt. Так появляются
        // все семейства счётчиков (обработанные квитанции и финализации),
        // а диспетчер outbox гарантированно делает попытку провайдера.
        string operationId = $"op-metrics-{Guid.NewGuid():N}";
        await CreateOperationAsync(operationId);
        var submit = await _client.PostAsync($"/operations/{operationId}/submit", content: null);
        Assert.True(
            submit.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted,
            $"submit должен успешно завершиться, получен {submit.StatusCode}");

        var receipt = await _client.PostAsJsonAsync("/receipts", new ReceiptRequest
        {
            OperationId = operationId,
            ProviderPaymentId = $"pp-metrics-{Guid.NewGuid():N}",
            Result = "COMPLETED"
        });
        Assert.Equal(HttpStatusCode.NoContent, receipt.StatusCode);

        // Каждое семейство проверяем отдельным скрейпом-поллингом: отдельный
        // скрейп может не содержать только что появившихся данных.
        foreach (string family in ExpectedFamilies)
        {
            string body = await ScrapeUntilAsync(m => m.Contains(family, StringComparison.Ordinal));
            Assert.Contains(family, body);
        }
    }

    [Fact]
    public async Task Counters_ReflectCreateAndReceiptLifecycle()
    {
        string beforeBody = await ScrapeBaseAsync();
        double createdBefore = MetricValue(beforeBody, "operations_created_total");
        double finalizedBefore = MetricValue(beforeBody, "operations_finalized_total", "result=\"completed\"");
        double receiptsBefore = MetricValue(beforeBody, "receipts_processed_total", "outcome=\"applied\"");

        string operationId = $"op-metrics-life-{Guid.NewGuid():N}";
        await CreateOperationAsync(operationId);

        string afterCreateBody = await ScrapeUntilAsync(
            body => MetricValue(body, "operations_created_total") >= createdBefore + 1);
        Assert.True(
            MetricValue(afterCreateBody, "operations_created_total") >= createdBefore + 1,
            "operations_created_total должен вырасти после создания операции");

        var receipt = await _client.PostAsJsonAsync("/receipts", new ReceiptRequest
        {
            OperationId = operationId,
            ProviderPaymentId = $"pp-metrics-{Guid.NewGuid():N}",
            Result = "COMPLETED"
        });
        Assert.Equal(HttpStatusCode.NoContent, receipt.StatusCode);

        string afterReceiptBody = await ScrapeUntilAsync(
            body => MetricValue(body, "operations_finalized_total", "result=\"completed\"") >= finalizedBefore + 1);

        Assert.True(
            MetricValue(afterReceiptBody, "operations_finalized_total", "result=\"completed\"") >= finalizedBefore + 1,
            "operations_finalized_total{result=completed} должен вырасти после квитанции");
        Assert.True(
            MetricValue(afterReceiptBody, "receipts_processed_total", "outcome=\"applied\"") >= receiptsBefore + 1,
            "receipts_processed_total{outcome=applied} должен вырасти после квитанции");
    }

    private async Task CreateOperationAsync(string operationId)
    {
        var createResponse = await _client.PostAsJsonAsync("/operations", new CreateOperationRequest
        {
            OperationId = operationId,
            Amount = "100.00",
            Currency = "RUB"
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
    }

    private async Task<string> ScrapeBaseAsync()
    {
        var response = await _client.GetAsync("/metrics");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadAsStringAsync();
    }

    private async Task<string> ScrapeUntilAsync(Func<string, bool> predicate)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(20);
        do
        {
            string body = await ScrapeBaseAsync();
            if (predicate(body))
            {
                return body;
            }

            await Task.Delay(300);
        }
        while (DateTimeOffset.UtcNow < deadline);

        throw new Xunit.Sdk.XunitException("Таймаут ожидания метрики на /metrics.");
    }

    /// <summary>
    /// Сумма значений всех label-set'ов семейства (для семейства с одним
    /// тегом и одним дата-поинтом — его значение). Метрика отсутствует — 0.
    /// </summary>
    private static double MetricValue(string body, string family, params string[] requiredLabelFragments)
    {
        double sum = 0;
        bool found = false;
        foreach (string rawLine in body.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line[0] == '#')
            {
                continue;
            }

            int brace = line.IndexOf('{');
            string namePart = brace >= 0 ? line[..brace] : line;
            if (!string.Equals(namePart, family, StringComparison.Ordinal))
            {
                continue;
            }

            string? labelPart = brace >= 0 ? line[brace..] : null;
            if (requiredLabelFragments.Length > 0)
            {
                if (labelPart is null)
                {
                    continue;
                }

                if (!requiredLabelFragments.All(f => labelPart.Contains(f, StringComparison.Ordinal)))
                {
                    continue;
                }
            }

            string valueToken = labelPart is null
                ? line[(namePart.Length + 1)..]
                : line[(line.IndexOf('}', StringComparison.Ordinal) + 2)..];

            if (double.TryParse(valueToken.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double value))
            {
                sum += value;
                found = true;
            }
        }

        return found ? sum : 0;
    }
}