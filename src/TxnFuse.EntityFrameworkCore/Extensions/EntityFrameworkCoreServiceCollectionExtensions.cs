using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace TxnFuse.EntityFrameworkCore;

/// <summary>Registers the optional EF Core transaction adapter.</summary>
public static class EntityFrameworkCoreServiceCollectionExtensions
{
    /// <summary>Registers a scoped helper for enlisting consumer-owned DbContext instances.</summary>
    public static IServiceCollection AddTxnFuseEntityFrameworkCore(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddScoped<ITransactionDbContextEnlister, TransactionDbContextEnlister>();
        return services;
    }
}
