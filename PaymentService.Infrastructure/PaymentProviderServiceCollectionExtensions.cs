using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using PaymentService.Infrastructure.ProviderPayment;

namespace PaymentService.Infrastructure;

/// <summary>
/// Регистрация клиента платёжного провайдера. Базовый адрес берётся из
/// переменной окружения PROVIDER_URL; HttpClient создаётся и управляется
/// IHttpClientFactory (typing client).
/// </summary>
public static class PaymentProviderServiceCollectionExtensions
{
    public static IServiceCollection AddPaymentProvider(this IServiceCollection services, IConfiguration configuration)
    {
        string providerUrl = configuration["PROVIDER_URL"]
            ?? throw new InvalidOperationException(
                "Переменная окружения PROVIDER_URL не задана: укажите базовый адрес платёжного провайдера.");

        services.AddHttpClient<IProviderPaymentClient, HttpClientPaymentClient>(httpClient =>
        {
            httpClient.BaseAddress = new Uri(providerUrl, UriKind.Absolute);
            // Таймаутом вызова управляет политика Polly (5 с на попытку):
            // отключаем дефолтный таймаут HttpClient, чтобы не путать исключения.
            httpClient.Timeout = Timeout.InfiniteTimeSpan;
        });

        return services;
    }
}