using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.Hosting;
using Testcontainers.PostgreSql;
using WireMock.Server;

namespace PaymentService.Api.Tests;

/// <summary>
/// Коллекция e2e-тестов полного пути с реальным провайдером (WireMock).
/// Собственный сервер приложения и собственная БД: конфигурация задаётся
/// через UseSetting (in-memory), что перекрывает глобальные env-переменные
/// коллекции "api" (PROVIDER_URL = мёртвый адрес).
/// </summary>
[CollectionDefinition("e2e")]
public sealed class E2ECollection : ICollectionFixture<E2EFixture>
{
}

/// <summary>
/// Fixture e2e: Postgres в контейнере + WireMock в роли провайдера,
/// WebApplicationFactory с PROVIDER_URL = WireMock. Клиент провайдера
/// ходит строго на POST {url}/payments; из тела 202 клиент читает
/// providerPaymentId (TryReadProviderPaymentId).
/// </summary>
public sealed class E2EFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:17")
        .WithDatabase("payments_e2e_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public WireMockServer Provider { get; private set; } = null!;

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        Provider = WireMockServer.Start();

        Factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseSetting("ConnectionStrings:Payments", _container.GetConnectionString());
            builder.UseSetting("PROVIDER_URL", Provider!.Url);
        });
    }

    public async Task DisposeAsync()
    {
        Factory?.Dispose();
        Provider?.Stop();
        await _container.DisposeAsync();
    }
}