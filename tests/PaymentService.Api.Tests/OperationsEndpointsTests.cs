using System.Net;
using System.Net.Http.Json;
using PaymentService.Api.Contracts;

namespace PaymentService.Api.Tests;

[CollectionDefinition("api")]
public sealed class ApiCollection : ICollectionFixture<ApiFixture>
{
}

[Collection("api")]
public sealed class OperationsEndpointsTests
{
    private readonly HttpClient _client;

    public OperationsEndpointsTests(ApiFixture fixture)
    {
        _client = fixture.Factory.CreateClient();
    }

    [Fact]
    public async Task HealthCheck_Returns200_WhenDbIsReachable()
    {
        var response = await _client.GetAsync("/health");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await response.Content.ReadFromJsonAsync<HealthResponse>();
        Assert.NotNull(body);
        Assert.Equal("healthy", body!.Status);
    }

    [Fact]
    public async Task CreateOperation_Returns201_WithContractBody_AndCorrelationHeader()
    {
        var response = await _client.PostAsJsonAsync("/operations", new CreateOperationRequest
        {
            OperationId = "op-create-201",
            Amount = "100.00",
            Currency = "RUB",
            Description = "Payment for the order"
        });

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.NotNull(response.Content.Headers.ContentType);
        Assert.True(response.Headers.Contains("X-Correlation-ID"),
            "Ответ должен содержать заголовок X-Correlation-ID");

        var operation = await response.Content.ReadFromJsonAsync<OperationResponse>();
        Assert.NotNull(operation);
        Assert.Equal("op-create-201", operation!.OperationId);
        Assert.Equal("100.00", operation.Amount);
        Assert.Equal("RUB", operation.Currency);
        Assert.Equal("Payment for the order", operation.Description);
        Assert.Equal("CREATED", operation.Status);
        Assert.Null(operation.ProviderPaymentId);
    }

    [Fact]
    public async Task CreateOperation_Duplicate_Returns409()
    {
        var request = new CreateOperationRequest
        {
            OperationId = "op-duplicate-409",
            Amount = "55.50",
            Currency = "RUB"
        };

        var first = await _client.PostAsJsonAsync("/operations", request);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);

        var duplicate = await _client.PostAsJsonAsync("/operations", request);
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);
    }

    [Theory]
    [InlineData("12.345")] // больше двух знаков после запятой
    [InlineData("abc")]
    [InlineData("-10.00")]
    [InlineData("")]
    public async Task CreateOperation_InvalidAmount_Returns400(string amount)
    {
        var response = await _client.PostAsJsonAsync("/operations", new CreateOperationRequest
        {
            OperationId = "op-invalid-amount",
            Amount = amount,
            Currency = "RUB"
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateOperation_InvalidCurrency_Returns400()
    {
        var response = await _client.PostAsJsonAsync("/operations", new CreateOperationRequest
        {
            OperationId = "op-invalid-currency",
            Amount = "10.00",
            Currency = "USD"
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task CreateOperation_MissingOperationId_Returns400()
    {
        var response = await _client.PostAsJsonAsync("/operations", new CreateOperationRequest
        {
            OperationId = null,
            Amount = "10.00",
            Currency = "RUB"
        });

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Fact]
    public async Task GetOperation_Existing_Returns200_WithContractBody()
    {
        var operationId = "op-get-existing";
        await _client.PostAsJsonAsync("/operations", new CreateOperationRequest
        {
            OperationId = operationId,
            Amount = "42.10",
            Currency = "RUB",
            Description = "Read me"
        });

        var response = await _client.GetAsync($"/operations/{operationId}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var operation = await response.Content.ReadFromJsonAsync<OperationResponse>();
        Assert.NotNull(operation);
        Assert.Equal(operationId, operation!.OperationId);
        Assert.Equal("42.10", operation.Amount);
        Assert.Equal("CREATED", operation.Status);
    }

    [Fact]
    public async Task GetOperation_NotExisting_Returns404()
    {
        var response = await _client.GetAsync("/operations/op-never-created");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task GetOperationEvents_JustCreated_ReturnsSingleCreatedEvent()
    {
        var operationId = "op-events-created";
        var createResponse = await _client.PostAsJsonAsync("/operations", new CreateOperationRequest
        {
            OperationId = operationId,
            Amount = "7.77",
            Currency = "RUB"
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var response = await _client.GetAsync($"/operations/{operationId}/events");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var events = await response.Content.ReadFromJsonAsync<OperationEventResponse[]>();
        Assert.NotNull(events);
        var operationEvent = Assert.Single(events!);
        Assert.Equal("CREATED", operationEvent.Type);
        Assert.Null(operationEvent.FromStatus);
        Assert.Equal("CREATED", operationEvent.ToStatus);
        Assert.True(operationEvent.OccurredAt.Offset == TimeSpan.Zero,
            "occurredAt должен быть в UTC (ISO-8601)");
        Assert.IsType<long>(operationEvent.EventId);
    }

    [Fact]
    public async Task GetOperationEvents_OperationNotFound_Returns404()
    {
        var response = await _client.GetAsync("/operations/op-missing-events/events");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private sealed record HealthResponse(string Status);
}