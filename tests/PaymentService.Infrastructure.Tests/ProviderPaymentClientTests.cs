using System.Net;
using Microsoft.Extensions.Logging;
using PaymentService.Infrastructure.ProviderPayment;
using WireMock;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using WireMock.Types;
using WireMock.Util;
using Xunit.Abstractions;

namespace PaymentService.Infrastructure.Tests;

/// <summary>
/// Unit-тесты клиента провайдера поверх реального HTTP (WireMock).
/// Проверяются политика ретраев, стабильность Idempotency-Key и тела
/// между попытками, а также структурное логирование Attempt.
/// </summary>
public sealed class ProviderPaymentClientTests : IDisposable
{
    private const string ExpectedBody = "{\"operationId\":\"op-123\",\"amount\":\"123.45\",\"currency\":\"RUB\"}";

    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly ILoggerFactory _loggerFactory;
    private readonly List<string> _logLines = new();
    private readonly HttpClientPaymentClient _client;
    private readonly ITestOutputHelper _output;

    public ProviderPaymentClientTests(ITestOutputHelper output)
    {
        _output = output;
        _loggerFactory = LoggerFactory.Create(
            builder => builder.AddProvider(new CaptureLoggerProvider(_logLines)));
        _client = new HttpClientPaymentClient(
            new HttpClient { BaseAddress = new Uri(_server.Url) },
            _loggerFactory.CreateLogger<HttpClientPaymentClient>());
    }

    public void Dispose()
    {
        _server.Stop();
        _server.Dispose();
        _loggerFactory.Dispose();
    }

    [Fact]
    public async Task Submit_Http503ThenSuccess_ReturnsAccepted_WithStableHeadersAndBody()
    {
        int calls = 0;
        _server.Given(Request.Create().WithPath("/payments").UsingPost())
            .RespondWith(Response.Create().WithCallback(_ =>
            {
                int n = Interlocked.Increment(ref calls);
                return n <= 2
                    ? new ResponseMessage { StatusCode = 503 }
                    : new ResponseMessage
                    {
                        StatusCode = 200,
                        BodyData = new BodyData
                        {
                            DetectedBodyType = BodyType.String,
                            BodyAsString = """{"providerPaymentId":"pp-503-success"}"""
                        }
                    };
            }));

        var result = await _client.SubmitPaymentAsync("op-123", 123.45m, "RUB");

        Assert.Equal(ProviderSubmitStatus.Accepted, result.Status);
        Assert.Equal("pp-503-success", result.ProviderPaymentId);

        var entries = _server.LogEntries.ToArray();
        Assert.Equal(3, entries.Length);

        // Idempotency-Key, X-Correlation-ID и тело идентичны на всех попытках.
        foreach (var entry in entries)
        {
            Assert.Equal("op-123", entry.RequestMessage.Headers["Idempotency-Key"].ToString());
            Assert.Equal("op-123", entry.RequestMessage.Headers["X-Correlation-ID"].ToString());
            Assert.Equal(ExpectedBody, entry.RequestMessage.Body);
        }

        // Структурное логирование: каждая попытка помечена полем Attempt.
        Assert.Contains(_logLines, line => line.Contains("attempt=1"));
        Assert.Contains(_logLines, line => line.Contains("attempt=2"));
        Assert.Contains(_logLines, line => line.Contains("attempt=3"));
        Assert.Contains(_logLines, line => line.Contains("outcome=Http503"));
        Assert.Contains(_logLines, line => line.Contains("outcome=Accepted"));

        DumpLogs();
    }

    [Fact]
    public async Task Submit_Http400_ReturnsFatal_WithoutRetry()
    {
        _server.Given(Request.Create().WithPath("/payments").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(400).WithBody("invalid currency"));

        var result = await _client.SubmitPaymentAsync("op-400", 10m, "XXX");

        Assert.Equal(ProviderSubmitStatus.Fatal, result.Status);
        Assert.Single(_server.LogEntries);

        Assert.Contains(_logLines, line => line.Contains("attempt=1"));
        Assert.Contains(_logLines, line => line.Contains("outcome=Http400"));

        AssertLogs();
    }

    [Fact]
    public async Task Submit_ConnectionRefused_ReturnsTransient_AfterAllAttempts()
    {
        // Эмуляция сетевого обрыва: сервер закрыт, порт недоступен.
        _server.Stop();

        var result = await _client.SubmitPaymentAsync("op-net", 5m, "RUB");

        Assert.Equal(ProviderSubmitStatus.Transient, result.Status);
        Assert.Contains("HttpRequestException", result.Reason);

        // Были предприняты все 4 попытки, каждая залогирована с Attempt.
        Assert.Contains(_logLines, line => line.Contains("attempt=1"));
        Assert.Contains(_logLines, line => line.Contains("attempt=2"));
        Assert.Contains(_logLines, line => line.Contains("attempt=3"));
        Assert.Contains(_logLines, line => line.Contains("attempt=4"));
        Assert.Contains(_logLines, line => line.Contains("attempts exhausted"));

        AssertLogs();
    }

    [Fact]
    public async Task Submit_ProviderDelay_ReturnsTransient_AfterTimeout()
    {
        // Замедленный ответ провайдера: каждый HTTP-вызов упирается в таймаут
        // клиента (5 с) — Transient после исчерпания всех 4 попыток.
        _server.Given(Request.Create().WithPath("/payments").UsingPost())
            .RespondWith(Response.Create().WithDelay(TimeSpan.FromSeconds(10))
                .WithStatusCode(200).WithBodyAsJson(new { providerId = "late" }));

        var result = await _client.SubmitPaymentAsync("op-delay", 5m, "RUB");

        Assert.Equal(ProviderSubmitStatus.Transient, result.Status);
        Assert.Contains("Timeout", result.Reason);
        Assert.Equal(4, _logLines.Count(line => line.Contains("outcome=Timeout")));

        AssertLogs();
    }

    private void AssertLogs()
    {
        Assert.Contains(_logLines, line => line.Contains("operationId"));
        Assert.Contains(_logLines, line => line.Contains("durationMs"));
    }

    private void DumpLogs()
    {
        _output.WriteLine(string.Join(Environment.NewLine, _logLines));
    }

    private sealed class CaptureLoggerProvider : ILoggerProvider
    {
        private readonly List<string> _lines;

        public CaptureLoggerProvider(List<string> lines) => _lines = lines;

        public ILogger CreateLogger(string categoryName) => new CaptureLogger(_lines);

        public void Dispose() { }
    }

    private sealed class CaptureLogger : ILogger
    {
        private readonly List<string> _lines;

        public CaptureLogger(List<string> lines) => _lines = lines;

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            _lines.Add(formatter(state, exception));
        }
    }
}