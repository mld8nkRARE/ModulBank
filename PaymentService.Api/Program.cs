using Microsoft.EntityFrameworkCore;
using PaymentService.Infrastructure.Persistence;

var builder = WebApplication.CreateBuilder(args);

string connectionString = builder.Configuration.GetConnectionString("Payments")
    ?? throw new InvalidOperationException("Connection string 'Payments' is not configured.");

builder.Services.AddPaymentPersistence(connectionString);

var app = builder.Build();

// Схема версионируется миграциями; Database.Migrate() накатывает её
// одинаково в контейнере и локально (EnsureCreated не используется).
using (var scope = app.Services.CreateScope())
{
    var dbContext = scope.ServiceProvider.GetRequiredService<PaymentDbContext>();
    await dbContext.Database.MigrateAsync();
}

app.MapGet("/", () => "PaymentService is running.");

app.Run();