using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NetPress.Data;

namespace NetPress.Plugins.CloudMedia.Data;

/// <summary>Cloud Media 独立数据上下文（3 张精简表，全部显式排除公开输出版本跟踪）。</summary>
internal sealed class CloudMediaDbContext(DbContextOptions<CloudMediaDbContext> options) : PluginDbContext(options)
{
    public DbSet<CloudObjectRow> Objects => Set<CloudObjectRow>();
    public DbSet<SyncRunRow> SyncRuns => Set<SyncRunRow>();
    public DbSet<SyncErrorRow> SyncErrors => Set<SyncErrorRow>();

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

        var objects = modelBuilder.Entity<CloudObjectRow>();
        objects.ToTable("objects");
        objects.ExcludeFromPublicOutputRevision();
        objects.HasKey(static x => x.Id);
        objects.Property(static x => x.LocalPath).HasMaxLength(512).IsRequired();
        objects.Property(static x => x.Role).HasMaxLength(24).IsRequired();
        objects.Property(static x => x.Provider).HasMaxLength(32).IsRequired();
        objects.Property(static x => x.Bucket).HasMaxLength(128).IsRequired();
        objects.Property(static x => x.RemoteKey).HasMaxLength(1024).IsRequired();
        objects.Property(static x => x.RemoteKeyHash).HasMaxLength(64).IsFixedLength().IsRequired();
        objects.Property(static x => x.ETag).HasMaxLength(128).IsRequired();
        objects.Property(static x => x.MimeType).HasMaxLength(128).IsRequired();
        objects.Property(static x => x.SyncState).HasMaxLength(16).IsRequired();
        objects.HasIndex(static x => x.LocalPath).IsUnique();
        objects.HasIndex(static x => x.RemoteKeyHash).IsUnique();
        objects.HasIndex(static x => x.MediaId);
        objects.HasIndex(static x => new { x.SyncState, x.LocalExists });
        objects.HasIndex(static x => x.UpdatedAt);

        var runs = modelBuilder.Entity<SyncRunRow>();
        runs.ToTable("sync_runs");
        runs.ExcludeFromPublicOutputRevision();
        runs.HasKey(static x => x.Id);
        runs.Property(static x => x.RunType).HasMaxLength(24).IsRequired();
        runs.Property(static x => x.Status).HasMaxLength(24).IsRequired();
        runs.Property(static x => x.PayloadJson).HasColumnType(PluginColumnTypes.JsonColumnType(this)).IsRequired();
        runs.Property(static x => x.SummaryMessage).HasMaxLength(500).IsRequired();
        runs.HasIndex(static x => new { x.Status, x.UpdatedAt });
        runs.HasIndex(static x => x.StartedAt);

        var errors = modelBuilder.Entity<SyncErrorRow>();
        errors.ToTable("sync_errors");
        errors.ExcludeFromPublicOutputRevision();
        errors.HasKey(static x => x.Id);
        errors.Property(static x => x.TargetPath).HasMaxLength(1024).IsRequired();
        errors.Property(static x => x.ErrorCode).HasMaxLength(64).IsRequired();
        errors.Property(static x => x.ErrorMessage).HasMaxLength(500).IsRequired();
        errors.HasIndex(static x => new { x.RunId, x.Resolved });
        errors.HasIndex(static x => new { x.Resolved, x.CreatedAt });
    }
}
