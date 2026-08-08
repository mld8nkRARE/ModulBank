using System.Net;
using System.Net.Http.Json;
using Npgsql;
using PaymentService.Api.Contracts;

namespace PaymentService.Api.Tests;

[Collection("api")]
public sealed class SubmitConcurrencyTests
{
    private readonly HttpClient _client;
    private readonly ApiFixture _fixture;

    public SubmitConcurrencyTests(ApiFixture fixture)
    {
        _fixture = fixture;
        _client = fixture.Factory.CreateClient();
    }

    [Fact]
    public async Task TwentyParallelSubmits_ProduceExactlyOneOutboxMessage()
    {
        var operationId = $"op-race-{Guid.NewGuid():N}";

        var createResponse = await _client.PostAsJsonAsync("/operations", new CreateOperationRequest
        {
            OperationId = operationId,
            Amount = "99.00",
            Currency = "RUB",
            Description = "Concurrency race"
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var tasks = Enumerable.Range(0, 20)
            .Select(_ => _client.PostAsync($"/operations/{operationId}/submit", content: null))
            .ToArray();

        var responses = await Task.WhenAll(tasks);

        Assert.All(responses, response => Assert.True(
            response.StatusCode is HttpStatusCode.OK or HttpStatusCode.Accepted,
            $"повторный submit не должен завершаться ошибкой, получен {response.StatusCode}"));

        long outboxCount = await CountOutboxMessagesAsync(operationId);
        Assert.Equal(1, outboxCount);

        var getResponse = await _client.GetAsync($"/operations/{operationId}");
        var operation = await getResponse.Content.ReadFromJsonAsync<OperationResponse>();
        Assert.NotNull(operation);
        Assert.Equal("PROCESSING", operation!.Status);
    }

    [Fact]
    public async Task Resubmit_AfterProcessing_Returns200_WithoutNewOutboxMessage()
    {
        var operationId = $"op-resubmit-{Guid.NewGuid():N}";

        var createResponse = await _client.PostAsJsonAsync("/operations", new CreateOperationRequest
        {
            OperationId = operationId,
            Amount = "10.00",
            Currency = "RUB"
        });
        Assert.Equal(HttpStatusCode.Created, createResponse.StatusCode);

        var first = await _client.PostAsync($"/operations/{operationId}/submit", content: null);
        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);

        var second = await _client.PostAsync($"/operations/{operationId}/submit", content: null);
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var operation = await second.Content.ReadFromJsonAsync<OperationResponse>();
        Assert.Equal("PROCESSING", operation!.Status);

        Assert.Equal(1, await CountOutboxMessagesAsync(operationId));
    }

    [Fact]
    public async Task Submit_UnknownOperation_Returns404()
    {
        var response = await _client.PostAsync("/operations/op-never-created/submit", content: null);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private async Task<long> CountOutboxMessagesAsync(string operationId)
    {
        await using var connection = new NpgsqlConnection(_fixture.ConnectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "SELECT COUNT(*) FROM outbox_messages WHERE operation_id = @operationId",
            connection);
        command.Parameters.AddWithValue("operationId", operationId);

        var result = await command.ExecuteScalarAsync();
        return Convert.ToInt64(result);
    }
}