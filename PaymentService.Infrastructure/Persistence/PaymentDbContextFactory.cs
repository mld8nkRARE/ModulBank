using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace PaymentService.Infrastructure.Persistence;

/// <summary>
/// Только для инструментов дизайна (dotnet ef migrations). В рантайме
/// контекст регистрируется через AddPaymentPersistence с строкой подключения
/// из конфигурации приложения.
/// </summary>
public sealed class PaymentDbContextFactory : IDesignTimeDbContextFactory<PaymentDbContext>
{
    public PaymentDbContext CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<PaymentDbContext>()
            .UseNpgsql("Host=localhost;Port=5432;Database=payments;Username=postgres;Password=postgres")
            .Options;

        return new PaymentDbContext(options);
    }
}