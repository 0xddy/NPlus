using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using NetPress.Data;

namespace NetPress.Plugins.LoginGuard.Data;

/// <summary>Login Guard 独立数据上下文（3 张精简表，全部显式排除公开输出版本跟踪）。</summary>
internal sealed class LoginGuardDbContext(DbContextOptions<LoginGuardDbContext> options) : PluginDbContext(options)
{
    public DbSet<LoginEventRow> Events => Set<LoginEventRow>();
    public DbSet<RiskProfileRow> Profiles => Set<RiskProfileRow>();
    public DbSet<ReviewLogRow> Reviews => Set<ReviewLogRow>();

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

        var events = modelBuilder.Entity<LoginEventRow>();
        events.ToTable("events");
        events.ExcludeFromPublicOutputRevision();
        events.HasKey(static x => x.Id);
        events.Property(static x => x.EventType).HasMaxLength(16).IsRequired();
        events.Property(static x => x.AuthMethod).HasMaxLength(16).IsRequired();
        events.Property(static x => x.Ip).HasMaxLength(45).IsRequired();
        events.Property(static x => x.DeviceId).HasMaxLength(64).IsRequired();
        events.Property(static x => x.UaFamily).HasMaxLength(64).IsRequired();
        events.Property(static x => x.CountryCode).HasMaxLength(8).IsRequired();
        events.Property(static x => x.CountryName).HasMaxLength(64).IsRequired();
        events.Property(static x => x.Province).HasMaxLength(64).IsRequired();
        events.Property(static x => x.City).HasMaxLength(64).IsRequired();
        events.Property(static x => x.District).HasMaxLength(64).IsRequired();
        events.Property(static x => x.Isp).HasMaxLength(64).IsRequired();
        events.Property(static x => x.AsnOrg).HasMaxLength(128).IsRequired();
        events.Property(static x => x.NetworkType).HasMaxLength(16).IsRequired();
        events.Property(static x => x.RegionKey).HasMaxLength(128).IsRequired();
        events.Property(static x => x.ProvinceKey).HasMaxLength(64).IsRequired();
        events.HasIndex(static x => new { x.UserId, x.OccurredAt });
        events.HasIndex(static x => new { x.UserId, x.DeviceId, x.OccurredAt });
        events.HasIndex(static x => x.OccurredAt);

        var profiles = modelBuilder.Entity<RiskProfileRow>();
        profiles.ToTable("profiles");
        profiles.ExcludeFromPublicOutputRevision();
        profiles.HasKey(static x => x.UserId);
        profiles.Property(static x => x.UserId).ValueGeneratedNever();
        profiles.Property(static x => x.Version).IsConcurrencyToken();
        profiles.Property(static x => x.RiskLevel).HasMaxLength(16).IsRequired();
        profiles.Property(static x => x.SummaryReason).HasMaxLength(260).IsRequired();
        profiles.Property(static x => x.EvidenceJson).HasColumnType(PluginColumnTypes.JsonColumnType(this)).IsRequired();
        profiles.Property(static x => x.HomeRegion).HasMaxLength(128).IsRequired();
        profiles.Property(static x => x.LastIp).HasMaxLength(45).IsRequired();
        profiles.Property(static x => x.LastRegion).HasMaxLength(128).IsRequired();
        profiles.Property(static x => x.ReviewNote).HasMaxLength(500).IsRequired();
        profiles.HasIndex(static x => new { x.RiskScore, x.UpdatedAt });
        profiles.HasIndex(static x => new { x.RiskLevel, x.IsWhitelisted });

        var reviews = modelBuilder.Entity<ReviewLogRow>();
        reviews.ToTable("reviews");
        reviews.ExcludeFromPublicOutputRevision();
        reviews.HasKey(static x => x.Id);
        reviews.Property(static x => x.Action).HasMaxLength(24).IsRequired();
        reviews.Property(static x => x.ReasonSnapshot).HasMaxLength(260).IsRequired();
        reviews.Property(static x => x.Note).HasMaxLength(500).IsRequired();
        reviews.Property(static x => x.OperatorName).HasMaxLength(128).IsRequired();
        reviews.HasIndex(static x => new { x.UserId, x.CreatedAt });
        reviews.HasIndex(static x => x.CreatedAt);
    }
}
