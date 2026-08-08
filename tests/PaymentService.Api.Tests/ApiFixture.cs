using Microsoft.AspNetCore.Mvc.Testing;
using Testcontainers.PostgreSql;

namespace PaymentService.Api.Tests;

/// <summary>
/// Fixture: тестовый сервер приложения (WebApplicationFactory) поверх
/// реального PostgreSQL в контейнере. Миграции накатываются самим
/// приложением при старте (Database.MigrateAsync в Program.cs).
/// </summary>
public sealed class ApiFixture : IAsyncLifetime
{
    private readonly PostgreSqlContainer _container = new PostgreSqlBuilder()
        .WithImage("postgres:17")
        .WithDatabase("payments_api_test")
        .WithUsername("postgres")
        .WithPassword("postgres")
        .Build();

    public WebApplicationFactory<Program> Factory { get; private set; } = null!;

    public string ConnectionString => _container.GetConnectionString();

    public async Task InitializeAsync()
    {
        await _container.StartAsync();

        // Переменная окружения гарантированно перекрывает appsettings.json
        // в конфигурации test-host'а (см. Program.cs: GetConnectionString).
        Environment.SetEnvironmentVariable("ConnectionStrings__Payments", _container.GetConnectionString());

        Factory = new WebApplicationFactory<Program>();
    }

    public async Task DisposeAsync()
    {
        Factory?.Dispose();
        await _container.DisposeAsync();
    }
}