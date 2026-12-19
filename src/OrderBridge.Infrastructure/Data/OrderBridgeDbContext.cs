using Microsoft.EntityFrameworkCore;
using OrderBridge.Core.Domain;

namespace OrderBridge.Infrastructure.Data;

public sealed class OrderBridgeDbContext(DbContextOptions<OrderBridgeDbContext> options) : DbContext(options)
{
    public DbSet<Order> Orders => Set<Order>();
    public DbSet<OutboxMessage> OutboxMessages => Set<OutboxMessage>();
    public DbSet<SyncAttempt> SyncAttempts => Set<SyncAttempt>();
    public DbSet<DeadLetter> DeadLetters => Set<DeadLetter>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Order>(e =>
        {
            e.HasKey(o => o.Id);
            // Idempotency is enforced by the database, not only by the check in code.
            e.HasIndex(o => o.ShopOrderId).IsUnique();
            e.HasIndex(o => o.WebhookId).IsUnique();
            e.HasIndex(o => new { o.Status, o.UpdatedAt });
            e.Property(o => o.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(o => o.OrderName).HasMaxLength(64);
            e.Property(o => o.WebhookId).HasMaxLength(128);
            e.Property(o => o.CountryCode).HasMaxLength(2);
            e.Property(o => o.Currency).HasMaxLength(3);
            e.Property(o => o.ErpDocumentNumber).HasMaxLength(10);
            e.Property(o => o.CorrelationId).HasMaxLength(64);
            e.Property(o => o.TotalPrice).HasPrecision(18, 2);
            e.HasMany(o => o.Attempts).WithOne().HasForeignKey(a => a.OrderId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<OutboxMessage>(e =>
        {
            e.HasKey(m => m.Id);
            e.HasIndex(m => new { m.DispatchedAt, m.AvailableAt });
            e.HasOne<Order>().WithMany().HasForeignKey(m => m.OrderId).OnDelete(DeleteBehavior.Cascade);
        });

        model.Entity<SyncAttempt>(e =>
        {
            e.HasKey(a => a.Id);
            e.Property(a => a.Status).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(a => new { a.OrderId, a.AttemptNumber });
        });

        model.Entity<DeadLetter>(e =>
        {
            e.HasKey(d => d.Id);
            e.Property(d => d.Reason).HasConversion<string>().HasMaxLength(32);
            e.HasIndex(d => d.ReplayedAt);
            e.HasOne<Order>().WithMany().HasForeignKey(d => d.OrderId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}
