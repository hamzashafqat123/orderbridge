using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using OrderBridge.Core.Mapping;
using OrderBridge.Core.Ports;
using OrderBridge.Core.Sync;
using OrderBridge.Infrastructure.Data;
using OrderBridge.Infrastructure.Demo;
using OrderBridge.Infrastructure.Erp;
using OrderBridge.Infrastructure.Queue;
using OrderBridge.Infrastructure.Services;

namespace OrderBridge.Infrastructure;

public static class DependencyInjection
{
    public static IServiceCollection AddOrderBridgeInfrastructure(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddOptions<SyncOptions>()
            .Bind(configuration.GetSection(SyncOptions.Section))
            .Validate(o => o.MaxAttempts >= 1 && o.BaseDelaySeconds >= 0 && o.Consumers >= 1, "Invalid Sync settings.")
            .ValidateOnStart();
        services.AddOptions<MappingOptions>().Bind(configuration.GetSection(MappingOptions.Section));
        services.AddOptions<ErpOptions>()
            .Bind(configuration.GetSection(ErpOptions.Section))
            .Validate(o => Uri.TryCreate(o.BaseUrl, UriKind.Absolute, out _), "Erp:BaseUrl must be an absolute URL.")
            .ValidateOnStart();

        services.AddSingleton(TimeProvider.System);

        // Resolved lazily so test hosts can override the connection string.
        services.AddDbContext<OrderBridgeDbContext>((sp, options) =>
        {
            var config = sp.GetRequiredService<IConfiguration>();
            var provider = config["Database:Provider"] ?? "Sqlite";
            var connectionString = config.GetConnectionString("OrderBridge") ?? "Data Source=orderbridge.db";
            if (provider.Equals("Postgres", StringComparison.OrdinalIgnoreCase))
                options.UseNpgsql(connectionString);
            else
                options.UseSqlite(connectionString);
        });

        services.AddSingleton<IMessageQueue, InMemoryMessageQueue>();
        services.AddScoped<ISalesOrderMapper>(sp =>
            new SalesOrderMapper(sp.GetRequiredService<IOptionsSnapshot<MappingOptions>>().Value));
        services.AddScoped<OrderIngestionService>();
        services.AddScoped<OrderSyncProcessor>();
        services.AddScoped<DeadLetterService>();
        services.AddErpClient();

        services.AddHostedService<OutboxDispatcher>();
        services.AddHostedService<SyncWorker>();
        return services;
    }

    /// <summary>Creates the schema and, when asked, seeds demo history.</summary>
    public static async Task InitializeDatabaseAsync(this IServiceProvider services, bool seed, CancellationToken ct = default)
    {
        using var scope = services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<OrderBridgeDbContext>();
        var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("OrderBridge.Database");

        await db.Database.EnsureCreatedAsync(ct);
        if (db.Database.IsSqlite())
        {
            // WAL lets the dashboard read while the workers write.
            await db.Database.ExecuteSqlRawAsync("PRAGMA journal_mode=WAL;", ct);
        }

        if (seed)
        {
            var mapper = scope.ServiceProvider.GetRequiredService<ISalesOrderMapper>();
            var clock = scope.ServiceProvider.GetRequiredService<TimeProvider>();
            var seeded = await DemoSeeder.SeedAsync(db, mapper, clock, ct);
            if (seeded > 0) logger.LogInformation("Seeded {Count} demo orders", seeded);
        }
    }

    /// <summary>Releases pooled SQLite connections (lets tests delete their database files).</summary>
    public static void ClearSqlitePools() => SqliteConnection.ClearAllPools();
}
