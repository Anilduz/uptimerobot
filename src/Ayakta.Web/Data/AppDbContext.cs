using Ayakta.Web.Data.Entities;
using Microsoft.AspNetCore.DataProtection.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Ayakta.Web.Data;

public abstract class AppDbContext(DbContextOptions options) : DbContext(options), IDataProtectionKeyContext
{
    public DbSet<User> Users => Set<User>();
    public DbSet<SiteMonitor> Monitors => Set<SiteMonitor>();
    public DbSet<CheckResult> CheckResults => Set<CheckResult>();
    public DbSet<CheckStat> CheckStats => Set<CheckStat>();
    public DbSet<Incident> Incidents => Set<Incident>();
    public DbSet<AlertContact> Contacts => Set<AlertContact>();
    public DbSet<MaintenanceWindow> MaintenanceWindows => Set<MaintenanceWindow>();
    public DbSet<StatusPage> StatusPages => Set<StatusPage>();
    public DbSet<OutboxMessage> Outbox => Set<OutboxMessage>();
    public DbSet<AppSetting> Settings => Set<AppSetting>();
    public DbSet<DataProtectionKey> DataProtectionKeys => Set<DataProtectionKey>();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        // Databases return DateTime without a kind; everything we store is UTC except *Local columns.
        builder.Properties<DateTime>().HaveConversion<UtcConverter>();
    }

    protected override void OnModelCreating(ModelBuilder b)
    {
        // Accounts are deleted explicitly in AccountService: SQL Server refuses several cascade paths to one table.
        b.Entity<User>(e =>
        {
            e.Property(x => x.Email).HasMaxLength(254);
            e.HasIndex(x => x.Email).IsUnique();
            e.Property(x => x.PasswordHash).HasMaxLength(200);
            e.Property(x => x.SecurityStamp).HasMaxLength(32);
            e.Property(x => x.Language).HasMaxLength(5);
            e.Property(x => x.TimeZoneId).HasMaxLength(64);
            e.Property(x => x.ApiKeyHash).HasMaxLength(64);
            e.HasIndex(x => x.ApiKeyHash).IsUnique();
        });
        b.Entity<SiteMonitor>(e =>
        {
            e.ToTable("Monitors");
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Target).HasMaxLength(2000);
            e.Property(x => x.Keyword).HasMaxLength(200);
            e.Property(x => x.HttpMethod).HasMaxLength(8);
            e.Property(x => x.ExpectedStatus).HasMaxLength(100);
            e.Property(x => x.HeartbeatToken).HasMaxLength(43);
            e.Property(x => x.LastError).HasMaxLength(40);
            e.HasIndex(x => x.HeartbeatToken).IsUnique();
            e.HasIndex(x => new { x.Status, x.NextCheckAtUtc });
            e.HasMany(x => x.Contacts).WithMany(x => x.Monitors).UsingEntity("MonitorContacts");
            e.HasMany(x => x.StatusPages).WithMany(x => x.Monitors).UsingEntity("StatusPageMonitors");
            e.HasMany(x => x.MaintenanceWindows).WithMany(x => x.Monitors).UsingEntity("MaintenanceMonitors");
        });
        b.Entity<CheckResult>(e =>
        {
            e.HasOne<SiteMonitor>().WithMany().HasForeignKey(x => x.MonitorId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Error).HasMaxLength(40);
            e.HasIndex(x => new { x.MonitorId, x.AtUtc });
            e.HasIndex(x => x.AtUtc);
        });
        b.Entity<CheckStat>(e =>
        {
            e.HasKey(x => new { x.MonitorId, x.Period, x.StartUtc });
            e.HasOne<SiteMonitor>().WithMany().HasForeignKey(x => x.MonitorId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Incident>(e =>
        {
            e.HasOne(x => x.Monitor).WithMany().HasForeignKey(x => x.MonitorId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.Error).HasMaxLength(40);
            e.HasIndex(x => new { x.MonitorId, x.StartedAtUtc });
            // The database itself guarantees at most one open incident per monitor.
            e.HasIndex(x => x.MonitorId).IsUnique().HasFilter("[ResolvedAtUtc] IS NULL").HasDatabaseName("UX_Incidents_Open");
        });
        b.Entity<AlertContact>(e =>
        {
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.Address).HasMaxLength(1000);
        });
        b.Entity<MaintenanceWindow>(e =>
        {
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.Name).HasMaxLength(100);
            e.Property(x => x.TimeZoneId).HasMaxLength(64);
            e.Property(x => x.StartsAtLocal).HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Unspecified));
        });
        b.Entity<StatusPage>(e =>
        {
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.Slug).HasMaxLength(60);
            e.HasIndex(x => x.Slug).IsUnique();
            e.Property(x => x.Title).HasMaxLength(100);
            e.Property(x => x.Description).HasMaxLength(500);
            e.Property(x => x.Language).HasMaxLength(5);
        });
        b.Entity<OutboxMessage>(e =>
        {
            e.ToTable("Outbox");
            e.Property(x => x.Address).HasMaxLength(1000);
            e.Property(x => x.Subject).HasMaxLength(300);
            e.Property(x => x.LastError).HasMaxLength(300);
            e.HasIndex(x => new { x.SentAtUtc, x.Failed, x.NextAttemptAtUtc });
        });
        b.Entity<AppSetting>(e =>
        {
            e.HasKey(x => x.Key);
            e.Property(x => x.Key).HasMaxLength(60);
        });
    }

    private sealed class UtcConverter() : ValueConverter<DateTime, DateTime>(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
}

// One context per provider, because each provider needs its own migrations.
public sealed class SqlServerDbContext(DbContextOptions<SqlServerDbContext> options) : AppDbContext(options);

public sealed class SqliteDbContext(DbContextOptions<SqliteDbContext> options) : AppDbContext(options);

public sealed class SqlServerDesignFactory : IDesignTimeDbContextFactory<SqlServerDbContext>
{
    public SqlServerDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SqlServerDbContext>().UseSqlServer("Server=design-time-only").Options);
}

public sealed class SqliteDesignFactory : IDesignTimeDbContextFactory<SqliteDbContext>
{
    public SqliteDbContext CreateDbContext(string[] args) =>
        new(new DbContextOptionsBuilder<SqliteDbContext>().UseSqlite("Data Source=design-time-only.db").Options);
}
