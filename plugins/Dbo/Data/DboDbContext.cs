using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NetPress.Data;

namespace NetPress.Plugins.Dbo.Data;

/// <summary>NP-DBO 极简数据上下文（2 张表，全部显式排除公开输出版本跟踪）。</summary>
internal sealed class DboDbContext(DbContextOptions<DboDbContext> options) : PluginDbContext(options)
{
    public DbSet<CleanupRunRow> CleanupRuns => Set<CleanupRunRow>();
    public DbSet<SavedQueryRow> SavedQueries => Set<SavedQueryRow>();

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder)
    {
        base.ConfigureConventions(configurationBuilder);
        configurationBuilder.Properties<DateTime>().HaveConversion<UtcDateTimeConverter>();
        configurationBuilder.Properties<DateTime?>().HaveConversion<NullableUtcDateTimeConverter>();
    }

    private sealed class UtcDateTimeConverter() : ValueConverter<DateTime, DateTime>(
        static v => v.Kind == DateTimeKind.Utc ? v : DateTime.SpecifyKind(v, DateTimeKind.Utc),
        static v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

    private sealed class NullableUtcDateTimeConverter() : ValueConverter<DateTime?, DateTime?>(
        static v => v.HasValue ? (v.Value.Kind == DateTimeKind.Utc ? v.Value : DateTime.SpecifyKind(v.Value, DateTimeKind.Utc)) : null,
        static v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        ArgumentNullException.ThrowIfNull(modelBuilder);
        base.OnModelCreating(modelBuilder);

        var runs = modelBuilder.Entity<CleanupRunRow>();
        runs.ToTable("cleanup_runs");
        runs.ExcludeFromPublicOutputRevision();
        runs.HasKey(static x => x.Id);
        runs.Property(static x => x.Trigger).HasMaxLength(20).IsRequired();
        runs.Property(static x => x.Actor).HasMaxLength(128).IsRequired();
        runs.Property(static x => x.Kind).HasMaxLength(20).IsRequired();
        runs.Property(static x => x.SummaryJson).HasColumnType(PluginColumnTypes.JsonColumnType(this)).IsRequired();
        runs.Property(static x => x.Status).HasMaxLength(20).IsRequired();
        runs.Property(static x => x.ErrorMessage).HasMaxLength(1000);
        runs.HasIndex(static x => x.CreatedAt);

        var queries = modelBuilder.Entity<SavedQueryRow>();
        queries.ToTable("saved_queries");
        queries.ExcludeFromPublicOutputRevision();
        queries.HasKey(static x => x.Id);
        queries.Property(static x => x.Name).HasMaxLength(120).IsRequired();
        queries.Property(static x => x.Sql).HasColumnType(PluginColumnTypes.TextFor(Database.ProviderName)).IsRequired();
        queries.Property(static x => x.Description).HasMaxLength(500);
        queries.Property(static x => x.CreatedBy).HasMaxLength(128).IsRequired();
        queries.HasIndex(static x => x.UpdatedAt);
    }
}
