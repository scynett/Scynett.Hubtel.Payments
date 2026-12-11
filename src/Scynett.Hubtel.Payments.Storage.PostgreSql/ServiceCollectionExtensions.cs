using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

using Scynett.Hubtel.Payments.Infrastructure.Storage;

namespace Scynett.Hubtel.Payments.Storage.PostgreSql;

/// <summary>
/// Extension methods for registering PostgreSQL storage for the Hubtel payments SDK.
/// </summary>
public static class ServiceCollectionExtensions
{
    /// <summary>
    /// Replaces the default in-memory stores with durable PostgreSQL implementations: the pending
    /// transactions store and the callback audit (idempotency) store.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configure">Optional action to configure PostgreSQL storage options.</param>
    /// <returns>The service collection for chaining.</returns>
    /// <remarks>
    /// May be called before or after <c>AddHubtelPayments()</c>.
    /// <para>
    /// <b>Behaviour change:</b> this used to replace only the pending transactions store, leaving
    /// callback idempotency in process memory — lost on every restart and not shared between instances.
    /// It now also registers <see cref="PostgreSqlCallbackAuditStore"/>, which creates one more table
    /// (<c>callback_audit</c> by default) in the configured schema.
    /// </para>
    /// Example:
    /// <code>
    /// services.AddHubtelPostgreSqlStorage(options =>
    /// {
    ///     options.ConnectionString = "Host=localhost;Database=hubtel;Username=user;Password=pass";
    /// });
    /// services.AddHubtelPayments();
    /// </code>
    /// </remarks>
    public static IServiceCollection AddHubtelPostgreSqlStorage(
        this IServiceCollection services,
        Action<PostgreSqlStorageOptions>? configure = null)
    {
        services.AddOptions<PostgreSqlStorageOptions>();

        if (configure is not null)
        {
            services.Configure(configure);
        }

        return services.ReplaceStores();
    }

    /// <summary>
    /// Adds PostgreSQL-backed storage using a connection string.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="connectionString">PostgreSQL connection string.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHubtelPostgreSqlStorage(
        this IServiceCollection services,
        string connectionString)
    {
        return services.AddHubtelPostgreSqlStorage(options =>
        {
            options.ConnectionString = connectionString;
        });
    }

    /// <summary>
    /// Adds PostgreSQL-backed storage, binding its options from configuration.
    /// </summary>
    /// <param name="services">The service collection.</param>
    /// <param name="configuration">The configuration root to bind from.</param>
    /// <returns>The service collection for chaining.</returns>
    public static IServiceCollection AddHubtelPostgreSqlStorage(
        this IServiceCollection services,
        Microsoft.Extensions.Configuration.IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<PostgreSqlStorageOptions>()
            .Bind(configuration.GetSection(PostgreSqlStorageOptions.SectionName));

        return services.ReplaceStores();
    }

    private static IServiceCollection ReplaceStores(this IServiceCollection services)
    {
        // Singletons: each store owns a pooled data source.
        services.RemoveAll<IPendingTransactionsStore>();
        services.AddSingleton<IPendingTransactionsStore, PostgreSqlPendingTransactionsStore>();

        services.RemoveAll<ICallbackAuditStore>();
        services.AddSingleton<ICallbackAuditStore, PostgreSqlCallbackAuditStore>();

        return services;
    }
}
