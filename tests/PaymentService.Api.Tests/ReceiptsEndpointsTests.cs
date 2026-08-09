using System.Net;
using System.Net.Http.Json;
using PaymentService.Api.Contracts;

namespace PaymentService.Api.Tests;

[Collection("api")]
public sealed class ReceiptsEndpointsTests
{
    private readonly HttpClient _client;

    public ReceiptsEndpointsTests(ApiFixture fixture)
    {
        _client = fixture.Factory.CreateClient();
    }

    [Fact]
    public async Task Receipt_EarlyCompleted_OnCreatedOperation_SetsPaymentIdAndCompletes()
    {
        string operationId = await CreateOperationAsync();

        var response = await PostReceiptAsync(operationId, "pp-early-1", "COMPLETED");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var operation = await GetOperationAsync(operationId);
        Assert.Equal("COMPLETED", operation!.Status);
        Assert.Equal("pp-early-1", operation.ProviderPaymentId);

        var events = await GetEventsAsync(operationId);
        Assert.Contains(events, e => e.Type == "COMPLETED" && e.FromStatus == "CREATED" && e.ToStatus == "COMPLETED");
    }

    [Fact]
    public async Task Receipt_EarlyRejected_OnCreatedOperation_SetsPaymentIdAndRejects()
    {
        string operationId = await CreateOperationAsync();

        var response = await PostReceiptAsync(operationId, "pp-early-rej", "REJECTED");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);

        var operation = await GetOperationAsync(operationId);
        Assert.Equal("REJECTED", operation!.Status);
        Assert.Equal("pp-early-rej", operation.ProviderPaymentId);

        var events = await GetEventsAsync(operationId);
        Assert.Contains(events, e => e.Type == "REJECTED" && e.FromStatus == "CREATED" && e.ToStatus == "REJECTED");
    }

    [Fact]
    public async Task Receipt_AfterSubmit_CompletesProcessingOperation()
    {
        string operationId = await CreateSubmitOperationAsync();

        var response = await PostReceiptAsync(operationId, "pp-full-ok", "COMPLETED");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var operation = await GetOperationAsync(operationId);
        Assert.Equal("COMPLETED", operation!.Status);
        Assert.Equal("pp-full-ok", operation.ProviderPaymentId);

        var events = await GetEventsAsync(operationId);
        Assert.Contains(events, e => e.Type == "COMPLETED" && e.FromStatus == "PROCESSING" && e.ToStatus == "COMPLETED");
    }

    [Fact]
    public async Task Receipt_AfterSubmit_RejectsProcessingOperation()
    {
        string operationId = await CreateSubmitOperationAsync();

        var response = await PostReceiptAsync(operationId, "pp-proc-fail", "REJECTED");

        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var operation = await GetOperationAsync(operationId);
        Assert.Equal("REJECTED", operation!.Status);
        Assert.Equal("pp-proc-fail", operation.ProviderPaymentId);

        var events = await GetEventsAsync(operationId);
        Assert.Contains(events, e => e.Type == "REJECTED" && e.FromStatus == "PROCESSING" && e.ToStatus == "REJECTED");
    }

    [Fact]
    public async Task Receipt_RepeatedIdentical_Returns204_WithoutNewFinalizationEvent()
    {
        string operationId = await CreateSubmitOperationAsync();

        var first = await PostReceiptAsync(operationId, "pp-dup", "COMPLETED");
        var second = await PostReceiptAsync(operationId, "pp-dup", "COMPLETED");

        Assert.Equal(HttpStatusCode.NoContent, first.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, second.StatusCode);

        var events = await GetEventsAsync(operationId);
        Assert.Equal(1, events.Count(e => e.Type == "COMPLETED"));
        Assert.DoesNotContain(events, e => e.Type == "RECEIPT_IGNORED");
    }

    [Fact]
    public async Task Receipt_LateOpposite_Returns204_RecordsReceiptIgnored_StatusUnchanged()
    {
        string operationId = await CreateSubmitOperationAsync();
        var completed = await PostReceiptAsync(operationId, "pp-late-1", "COMPLETED");
        Assert.Equal(HttpStatusCode.NoContent, completed.StatusCode);

        var lateRejected = await PostReceiptAsync(operationId, "pp-late-1", "REJECTED");

        Assert.Equal(HttpStatusCode.NoContent, lateRejected.StatusCode);

        var operation = await GetOperationAsync(operationId);
        Assert.Equal("COMPLETED", operation!.Status);

        var events = await GetEventsAsync(operationId);
        var ignored = Assert.Single(events, e => e.Type == "RECEIPT_IGNORED");
        Assert.Equal("COMPLETED", ignored.FromStatus);
        Assert.Equal("COMPLETED", ignored.ToStatus);
        Assert.Contains("current=COMPLETED", ignored.Message);
        Assert.Contains("received=REJECTED", ignored.Message);
        Assert.Equal(1, events.Count(e => e.Type == "COMPLETED"));
    }

    [Fact]
    public async Task Receipt_ProviderIdMismatch_Returns409_AndKeepsState()
    {
        string operationId = await CreateOperationAsync();
        await PostReceiptAsync(operationId, "pp-keep", "COMPLETED");

        var conflict = await PostReceiptAsync(operationId, "pp-other", "COMPLETED");

        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);

        var operation = await GetOperationAsync(operationId);
        Assert.Equal("COMPLETED", operation!.Status);
        Assert.Equal("pp-keep", operation.ProviderPaymentId);

        // Конфликтующая квитанция не порождает событий.
        var events = await GetEventsAsync(operationId);
        Assert.Equal(1, events.Count(e => e.Type == "COMPLETED"));
        Assert.DoesNotContain(events, e => e.Type == "RECEIPT_IGNORED");
    }

    [Fact]
    public async Task Receipt_UnknownOperation_Returns404()
    {
        var response = await PostReceiptAsync("op-receipt-unknown", "pp-ghost", "COMPLETED");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Theory]
    [InlineData(null, "pp-x", "COMPLETED")]
    [InlineData("op-x", null, "COMPLETED")]
    [InlineData("op-x", "pp-x", null)]
    [InlineData("op-x", "pp-x", "PENDING")]
    [InlineData("op-x", "pp-x", "completed")]
    [InlineData("op-x", "pp-x", "FAILED")]
    public async Task Receipt_InvalidBody_Returns400(string? operationId, string? providerPaymentId, string? result)
    {
        var response = await _client.PostAsJsonAsync("/receipts", new ReceiptRequest
        {
            OperationId = operationId,
            ProviderPaymentId = providerPaymentId,
            Result = result
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task Receipt_TenParallelIdenticalReceipts_ProduceExactlyOneFinalizationEvent()
    {
        string operationId = await CreateSubmitOperationAsync();

        var tasks = Enumerable.Range(0, 10)
            .Select(_ => PostReceiptAsync(operationId, "pp-race", "COMPLETED"))
            .ToArray();

        var responses = await Task.WhenAll(tasks);

        Assert.All(responses, response => Assert.Equal(
            HttpStatusCode.NoContent,
            response.StatusCode));

        var events = await GetEventsAsync(operationId);
        Assert.Equal(1, events.Count(e => e.Type == "COMPLETED"));
        Assert.Equal(0, events.Count(e => e.Type == "REJECTED"));
        Assert.Equal(0, events.Count(e => e.Type == "RECEIPT_IGNORED"));

        var operation = await GetOperationAsync(operationId);
        Assert.Equal("COMPLETED", operation!.Status);
        Assert.Equal("pp-race", operation.ProviderPaymentId);
    }

    private async Task<string> CreateOperationAsync()
    {
        string operationId = $"op-receipt-{Guid.NewGuid():N}";
        var createResponse = await _client.PostAsJsonAsync("/operations", new CreateOperationRequest
        {
            OperationId = operationId,
            Amount = "100.00",
            Currency = "RUB"
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);
        return operationId;
    }

    private async Task<string> CreateSubmitOperationAsync()
    {
        string operationId = await CreateOperationAsync();
        var response = await _client.PostAsync($"/operations/{operationId}/submit", content: null);
        Assert.True(
            response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted,
            $"submit должен успешно завершиться, получен {response.StatusCode}");
        return operationId;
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
}