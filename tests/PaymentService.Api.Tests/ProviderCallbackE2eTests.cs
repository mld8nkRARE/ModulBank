using System.Net;
using System.Net.Http.Json;
using PaymentService.Api.Contracts;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;

namespace PaymentService.Api.Tests;

/// <summary>
/// End-to-end: реальный WireMock-провайдер, полный путь операции
/// create -> submit -> provider 202 -> callback. Никаких внутренних
/// репозиториев — только HTTP API. События проверяются строго:
/// типы в точном порядке, eventId монотонно возрастает, occurredAt
/// в ISO-8601 UTC и не убывает.
/// </summary>
[Collection("e2e")]
public sealed class ProviderCallbackE2eTests
{
    private readonly HttpClient _client;
    private readonly WireMockServer _provider;

    public ProviderCallbackE2eTests(E2EFixture fixture)
    {
        _client = fixture.Factory.CreateClient();
        _provider = fixture.Provider;
    }

    [Fact]
    public async Task FullPath_CreateSubmitProvider202CallbackCompleted_ExactEventSequence()
    {
        string operationId = $"op-e2e-{Guid.NewGuid():N}";
        const string providerPaymentId = "pp-e2e-full-1";

        StubPayments(providerPaymentId, delay: TimeSpan.Zero);

        var create = await _client.PostAsJsonAsync("/operations", new CreateOperationRequest
        {
            OperationId = operationId,
            Amount = "250.00",
            Currency = "RUB",
            Description = "E2E full path"
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var submit = await _client.PostAsync($"/operations/{operationId}/submit", content: null);
        Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);

        // Диспетчер асинхронно зовёт провайдера; дожидаемся PROVIDER_ACCEPTED.
        await WaitUntilAsync(
            operationId,
            events => events.Any(e => e.Type == "PROVIDER_ACCEPTED"),
            timeout: TimeSpan.FromSeconds(20));

        var callback = await PostReceiptAsync(operationId, providerPaymentId, "COMPLETED");
        Assert.Equal(HttpStatusCode.NoContent, callback.StatusCode);

        await WaitUntilAsync(
            operationId,
            events => events.Length == 4 && events[^1].Type == "COMPLETED",
            timeout: TimeSpan.FromSeconds(10));

        var events = await GetEventsAsync(operationId);
        Assert.Collection(
            events,
            e => Assert.Equal("CREATED", e.Type),
            e => Assert.Equal("SUBMIT_REQUESTED", e.Type),
            e => Assert.Equal("PROVIDER_ACCEPTED", e.Type),
            e => Assert.Equal("COMPLETED", e.Type));
        AssertEventIdMonotonicIncreasing(events);
        AssertOccurredAtUtcNonDecreasing(events);

        var operation = await GetOperationAsync(operationId);
        Assert.Equal("COMPLETED", operation!.Status);
        Assert.Equal(providerPaymentId, operation.ProviderPaymentId);
    }

    [Fact]
    public async Task EarlyCallback_BeforeDelayedProvider202_NoExtraEvents_StatusStaysCompleted()
    {
        string operationId = $"op-e2e-{Guid.NewGuid():N}";
        const string providerPaymentId = "pp-e2e-early-1";

        // Ответ провайдера задерживаем на 2 секунды: callback приходит
        // раньше, чем HTTP-ответ от провайдера.
        StubPayments(providerPaymentId, delay: TimeSpan.FromSeconds(2));

        var create = await _client.PostAsJsonAsync("/operations", new CreateOperationRequest
        {
            OperationId = operationId,
            Amount = "777.00",
            Currency = "RUB"
        });
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);

        var submit = await _client.PostAsync($"/operations/{operationId}/submit", content: null);
        Assert.Equal(HttpStatusCode.Accepted, submit.StatusCode);

        // Callback с тем же providerPaymentId до истечения задержки.
        var callback = await PostReceiptAsync(operationId, providerPaymentId, "COMPLETED");
        Assert.Equal(HttpStatusCode.NoContent, callback.StatusCode);

        // Финализация произошла по callback'у.
        var operation = await GetOperationAsync(operationId);
        Assert.Equal("COMPLETED", operation!.Status);
        Assert.Equal(providerPaymentId, operation.ProviderPaymentId);

        var eventsAfterCallback = await GetEventsAsync(operationId);
        Assert.Equal("COMPLETED", eventsAfterCallback[^1].Type);

        // Даём диспетчеру время обработать запоздавший 202: новых событий
        // появляться не должно, статус не должен вернуться в PROCESSING.
        await Task.Delay(TimeSpan.FromSeconds(4));

        var eventsAfterProviderAnswered = await GetEventsAsync(operationId);
        Assert.Equal(
            eventsAfterCallback.Select(e => e.Type),
            eventsAfterProviderAnswered.Select(e => e.Type));

        var operationFinally = await GetOperationAsync(operationId);
        Assert.Equal("COMPLETED", operationFinally!.Status);
        Assert.Equal(providerPaymentId, operationFinally.ProviderPaymentId);

        AssertEventIdMonotonicIncreasing(eventsAfterProviderAnswered);
        AssertOccurredAtUtcNonDecreasing(eventsAfterProviderAnswered);
    }

    private void StubPayments(string providerPaymentId, TimeSpan delay)
    {
        _provider.Reset();
        var response = Response.Create()
            .WithStatusCode(202)
            .WithHeader("Content-Type", "application/json")
            .WithBody($"{{\"providerPaymentId\":\"{providerPaymentId}\"}}");
        if (delay > TimeSpan.Zero)
        {
            response = response.WithDelay(delay);
        }

        _provider.Given(Request.Create().WithPath("/payments").UsingPost())
            .RespondWith(response);
    }

    private Task<HttpResponseMessage> PostReceiptAsync(
        string operationId, string providerPaymentId, string result)
    {
        return _client.PostAsJsonAsync("/receipts", new ReceiptRequest
        {
            OperationId = operationId,
            ProviderPaymentId = providerPaymentId,
            Result = result
        });
    }

    private async Task<OperationResponse?> GetOperationAsync(string operationId)
    {
        var response = await _client.GetAsync($"/operations/{operationId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return await response.Content.ReadFromJsonAsync<OperationResponse>();
    }

    private async Task<OperationEventResponse[]> GetEventsAsync(string operationId)
    {
        var response = await _client.GetAsync($"/operations/{operationId}/events");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<OperationEventResponse[]>())!;
    }

    private async Task WaitUntilAsync(
        string operationId,
        Func<OperationEventResponse[], bool> condition,
        TimeSpan timeout)
    {
        DateTimeOffset deadline = DateTimeOffset.UtcNow + timeout;
        while (true)
        {
            var events = await GetEventsAsync(operationId);
            if (condition(events))
            {
                return;
            }

            if (DateTimeOffset.UtcNow > deadline)
            {
                Assert.Fail($"Condition was not satisfied within {timeout}.");
            }

            await Task.Delay(100);
        }
    }

    private static void AssertEventIdMonotonicIncreasing(OperationEventResponse[] events)
    {
        for (int i = 1; i < events.Length; i++)
        {
            Assert.True(
                events[i].EventId > events[i - 1].EventId,
                $"eventId должен монотонно возрастать: {events[i - 1].EventId} -> {events[i].EventId}");
        }
    }

    private static void AssertOccurredAtUtcNonDecreasing(OperationEventResponse[] events)
    {
        for (int i = 0; i < events.Length; i++)
        {
            Assert.True(
                events[i].OccurredAt.Offset == TimeSpan.Zero,
                $"occurredAt должен быть UTC (offset 0), получено: {events[i].OccurredAt}");
        }

        for (int i = 1; i < events.Length; i++)
        {
            Assert.True(
                events[i].OccurredAt >= events[i - 1].OccurredAt,
                $"occurredAt не должен убывать: {events[i - 1].OccurredAt} -> {events[i].OccurredAt}");
        }
    }
}