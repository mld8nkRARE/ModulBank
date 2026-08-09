using System.Net;
using System.Text;
using System.Text.Json;

namespace PaymentService.EndToEndTests;

/// <summary>
/// Сквозные сценарии против ПОЛНОГО docker-compose стека: candidate-service +
/// реальный provider-simulator (v0.2.0) + postgres. Поднимаются один раз на
/// весь набор (ComposeStackFixture, up --build --wait).
///
/// Отдельный проект, потому что требует Docker: `dotnet test
/// PaymentService.EndToEndTests` при поднятом Docker.
///
/// Примечания о симуляторе (в составе v0.2.0):
///  - результат платежа не управляется извне (amount/description не влияют;
///    description отклоняется симулятором с 400) — в текущем режиме всегда
///    COMPLETED. Поэтому базовый тест толерантен к исходу: утверждается
///    «COMPLETED или REJECTED, но не PROCESSING/CREATED». Детерминированное
///    покрытие обеих веток дают WireMock-тесты (PaymentService.Api.Tests).
///  - публичного эндпоинта аудита/статистики у образа нет; «ровно один платёж»
///    проверяется по лог-строкам симулятора ("payment accepted" ... replay=) и
///    идемпотентным replay-запросом с тем же Idempotency-Key.
/// </summary>
[Collection(nameof(ComposeStackCollection))]
public sealed class EndToEndScenarios
{
    private const int FinalStatusTimeoutSeconds = 60;
    private const int HealthTimeoutSeconds = 30;

    private readonly HttpClient _client = new()
    {
        BaseAddress = new Uri(ComposeStackFixture.CandidateBaseUrl),
        Timeout = TimeSpan.FromSeconds(10)
    };

    /// <summary>
    /// API отдаёт camelCase-имена полей (operationId, providerPaymentId);
    /// дефолтный JsonSerializer case-sensitive, поэтому без Web-опций
    /// десериализация молча возвращает пустые модели. Починено здесь:
    /// <see cref="JsonSerializerDefaults.Web"/> включает camelCase + case-insensitive.
    /// </summary>
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    [Fact]
    public async Task BaseFlow_ReachesFinalState_WithSingleProviderPaymentAndFullEvents()
    {
        string operationId = $"e2e-base-{Guid.NewGuid():N}";

        int createCode = await CreateOperationAsync(operationId, "1000.00");
        Assert.Equal(201, createCode);

        int submitCode = await SubmitAsync(operationId);
        Assert.Equal(202, submitCode);

        var operation = await WaitForFinalStatusAsync(operationId, FinalStatusTimeoutSeconds);
        Assert.NotNull(operation);
        Assert.NotNull(operation.ProviderPaymentId);

        // Квитанции провайдера достаточно events на финале.
        var events = await GetEventsAsync(operationId);
        Assert.NotEmpty(events);
        Assert.Contains(events, e => e.Type is "COMPLETED" or "REJECTED");

        // Ровно один платёж провайдера по ключу операции.
        int accepted = await ComposeStackFixture.CountProviderAcceptedAsync(operationId);
        Assert.Equal(1, accepted);
    }

    [Fact]
    public async Task ConcurrentSubmits_ExactlyOnePayment_AndIdempotentReplay()
    {
        string operationId = $"op-conc-{Guid.NewGuid():N}";
        Assert.Equal(201, await CreateOperationAsync(operationId, "5.00"));

        var tasks = Enumerable.Range(0, 10)
            .Select(_ => Task.Run(() => SubmitAsync(operationId)))
            .ToArray();
        var codes = await Task.WhenAll(tasks);

        // 202 (первый) или 200 (повторный) — никаких 409/5xx.
        Assert.All(codes, code => Assert.True(code is 200 or 202,
            $"неожиданный код submit: {code}"));
        Assert.Contains(codes, code => code == 202);

        var operation = await WaitForFinalStatusAsync(operationId, FinalStatusTimeoutSeconds);
        Assert.NotNull(operation);

        // ровно один payment accepted у провайдера
        Assert.Equal(1, await ComposeStackFixture.CountProviderAcceptedAsync(operationId));

        // replay провайдера: тот же Idempotency-Key + то же тело -> тот же providerPaymentId.
        // Провайдер отклоняет 409 idempotency_conflict, если под тем же ключом
        // уходит ДРУГОЕ тело, поэтому replay обязан воспроизвести в точности
        // контракт диспетчера (amount операции + currency + X-Correlation-ID).
        string? replayId = await ReplayProviderPaymentAsync(operationId, "5.00", "RUB");
        Assert.Equal(operation.ProviderPaymentId, replayId);
    }

    [Fact]
    public async Task RestartDuringProcessing_RecoversAndCompletes_WithExactlyOnePayment()
    {
        string operationId = $"op-restart-{Guid.NewGuid():N}";

        // 1. Провайдер недоступен -> отправка не может завершиться.
        await ComposeStackFixture.StopProviderAsync();
        try
        {
            Assert.Equal(201, await CreateOperationAsync(operationId, "777.00"));
            Assert.Equal(202, await SubmitAsync(operationId));

            // Операция надёжно в PROCESSING (намерение сохранено в outbox).
            Assert.True(await WaitForStateAsync(operationId, "PROCESSING", FinalStatusTimeoutSeconds));

            // 2. Перезапуск кандидата «во время обработки».
            await ComposeStackFixture.RestartCandidateAsync();
            await WaitForHealthAsync();

            // Намерение пережило рестарт: всё ещё PROCESSING (провайдер недоступен).
            Assert.Equal("PROCESSING", (await GetOperationAsync(operationId))?.Status);

            // 3. Провайдер возвращается -> outbox-ретраи доставляют отправку.
            await ComposeStackFixture.StartProviderAsync();
        }
        finally
        {
            // Страховка: итог чинится независимо от исхода теста.
            await ComposeStackFixture.StartProviderAsync();
        }

        var operation = await WaitForFinalStatusAsync(operationId, FinalStatusTimeoutSeconds);
        Assert.NotNull(operation);

        // Ни одного лишнего платежа: ровно одна accept-строка у провайдера.
        Assert.Equal(1, await ComposeStackFixture.CountProviderAcceptedAsync(operationId));
    }

    [Fact]
    public async Task LateAndConflictingReceipts_DoNotChangeFinalState()
    {
        string operationId = $"op-receipt-{Guid.NewGuid():N}";
        Assert.Equal(201, await CreateOperationAsync(operationId, "42.00"));
        Assert.Equal(202, await SubmitAsync(operationId));

        var operation = await WaitForFinalStatusAsync(operationId, FinalStatusTimeoutSeconds);
        Assert.NotNull(operation);
        string finalStatus = operation.Status;
        string finalProviderId = operation.ProviderPaymentId!;

        var eventsBefore = await GetEventsAsync(operationId);
        Assert.Contains(eventsBefore, e => e.Type == finalStatus);

        // Противоположный результат после финала: принимается (204), статус не меняется.
        var late = new { providerPaymentId = finalProviderId, operationId, result = OpposingResult(finalStatus), message = "late conflicting", occurredAt = DateTimeOffset.UtcNow };
        Assert.Equal(204, await PostReceiptAsync(late));

        // Повтор той же квитанции: 204, без нового события.
        var duplicate = new { providerPaymentId = finalProviderId, operationId, result = finalStatus == "COMPLETED" ? "COMPLETED" : "REJECTED", message = "duplicate", occurredAt = DateTimeOffset.UtcNow };
        Assert.Equal(204, await PostReceiptAsync(duplicate));

        // Несовпадающий providerPaymentId после установления связи: 409.
        var mismatch = new { providerPaymentId = Guid.NewGuid().ToString(), operationId, result = "COMPLETED", message = "mismatch", occurredAt = DateTimeOffset.UtcNow };
        Assert.Equal(409, await PostReceiptAsync(mismatch));

        Assert.Equal(finalStatus, (await GetOperationAsync(operationId))?.Status);
        var eventsAfter = await GetEventsAsync(operationId);
        // Противоположная поздняя квитанция штатно фиксируется ровно одним
        // RECEIPT_IGNORED (системный промпт, п.4 ApplyReceiptHandler):
        // duplicate (та же квитанция) и mismatch (409) событий не создают.
        Assert.Equal(eventsBefore.Count + 1, eventsAfter.Count);
        Assert.Contains(eventsAfter, e =>
            e.Type == "RECEIPT_IGNORED" && e.FromStatus == finalStatus && e.ToStatus == finalStatus);
        Assert.Equal(eventsBefore.Count, eventsAfter.Count(e => e.Type != "RECEIPT_IGNORED"));
    }

    [Fact]
    public async Task Restart_RedeployesVolumeState_EventsHistorySurvives()
    {
        string operationId = $"op-data-{Guid.NewGuid():N}";
        Assert.Equal(201, await CreateOperationAsync(operationId, "13.37"));
        Assert.Equal(202, await SubmitAsync(operationId));

        var operation = await WaitForFinalStatusAsync(operationId, FinalStatusTimeoutSeconds);
        Assert.NotNull(operation);
        var eventsBefore = await GetEventsAsync(operationId);
        Assert.Equal(4, eventsBefore.Count); // Created, Submit, ProviderAccepted, Receipt

        // Перезапуск volume-контейнера (не удаляется): данные обязаны сохраниться.
        await ComposeStackFixture.RestartCandidateAsync();
        await WaitForHealthAsync();

        var operationAfter = await GetOperationAsync(operationId);
        Assert.NotNull(operationAfter);
        Assert.Equal(operation.Status, operationAfter.Status);
        Assert.Equal(operation.ProviderPaymentId, operationAfter.ProviderPaymentId);

        var eventsAfter = await GetEventsAsync(operationId);
        Assert.Equal(eventsBefore, eventsAfter);
    }

    // ------------------------- helpers -------------------------

    private async Task<int> CreateOperationAsync(string operationId, string amount)
    {
        var payload = JsonSerializer.Serialize(new
        {
            operationId,
            amount,
            currency = "RUB",
            description = "e2e test"
        });
        using var response = await _client.PostAsync(
            "/operations",
            new StringContent(payload, Encoding.UTF8, "application/json"));
        return (int)response.StatusCode;
    }

    private async Task<int> SubmitAsync(string operationId)
    {
        using var response = await _client.PostAsync($"/operations/{operationId}/submit", null);
        return (int)response.StatusCode;
    }

    private async Task<int> PostReceiptAsync(object receipt)
    {
        var body = JsonSerializer.Serialize(receipt);
        using var response = await _client.PostAsync(
            "/receipts",
            new StringContent(body, Encoding.UTF8, "application/json"));
        return (int)response.StatusCode;
    }

    private async Task<Operation?> GetOperationAsync(string operationId)
    {
        using var response = await _client.GetAsync($"/operations/{operationId}");
        if (response.StatusCode != HttpStatusCode.OK)
        {
            return null;
        }

        string json = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<Operation>(json, JsonOptions);
    }

    private async Task<Operation?> WaitForFinalStatusAsync(string operationId, int timeoutSeconds)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var operation = await GetOperationAsync(operationId);
            if (operation is not null && operation.Status is "COMPLETED" or "REJECTED")
            {
                return operation;
            }

            await Task.Delay(500);
        }

        return null;
    }

    private async Task<bool> WaitForStateAsync(string operationId, string expectedStatus, int timeoutSeconds)
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(timeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            var operation = await GetOperationAsync(operationId);
            if (operation?.Status == expectedStatus)
            {
                return true;
            }

            await Task.Delay(500);
        }

        return false;
    }

    private async Task<bool> WaitForHealthAsync()
    {
        var deadline = DateTimeOffset.UtcNow.AddSeconds(HealthTimeoutSeconds);
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                using var response = await _client.GetAsync("/health");
                if (response.StatusCode == HttpStatusCode.OK)
                {
                    return true;
                }
            }
            catch
            {
                // контейнер ещё поднимается
            }

            await Task.Delay(500);
        }

        throw new InvalidOperationException("candidate-service /health не стал 200 после перезапуска");
    }

    private async Task<string?> ReplayProviderPaymentAsync(string operationId, string amount, string currency)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, $"{ComposeStackFixture.ProviderBaseUrl}/payments")
        {
            Content = new StringContent(
                JsonSerializer.Serialize(new { operationId, amount, currency }),
                Encoding.UTF8,
                "application/json")
        };
        request.Headers.Add("Idempotency-Key", operationId);
        request.Headers.Add("X-Correlation-ID", operationId);

        using var response = await _client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Accepted, response.StatusCode);
        string json = await response.Content.ReadAsStringAsync();
        using var document = JsonDocument.Parse(json);
        return document.RootElement.TryGetProperty("providerPaymentId", out var id) ? id.GetString() : null;
    }

    private static string OpposingResult(string finalStatus)
        => finalStatus == "COMPLETED" ? "REJECTED" : "COMPLETED";

    private async Task<List<OperationEvent>> GetEventsAsync(string operationId)
    {
        using var response = await _client.GetAsync($"/operations/{operationId}/events");
        response.EnsureSuccessStatusCode();
        string json = await response.Content.ReadAsStringAsync();
        return JsonSerializer.Deserialize<List<OperationEvent>>(json, JsonOptions) ?? [];
    }

    public sealed record Operation
    {
        public string OperationId { get; init; } = "";
        public string Status { get; init; } = "";
        public string? ProviderPaymentId { get; init; }
    }

    public sealed record OperationEvent
    {
        public long EventId { get; init; }
        public string Type { get; init; } = "";
        public string? FromStatus { get; init; }
        public string ToStatus { get; init; } = "";
    }
}