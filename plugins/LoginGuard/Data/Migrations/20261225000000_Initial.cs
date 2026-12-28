using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NetPress.Data;

namespace NetPress.Plugins.LoginGuard.Data.Migrations;

/// <summary>SQLite、PostgreSQL、MySQL 共用的 Login Guard 初始迁移。</summary>
[DbContext(typeof(LoginGuardDbContext))]
[Migration("20261225000000_Initial")]
internal sealed class Initial : Migration
{
    private const string Prefix = LoginGuardIds.TablePrefix;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        var eventsTable = Prefix + "events";
        migrationBuilder.CreateTable(
            name: eventsTable,
            columns: table => new
            {
                id = table.Column<long>(nullable: false),
                user_id = table.Column<long>(nullable: false),
                event_type = table.Column<string>(maxLength: 16, nullable: false),
                auth_method = table.Column<string>(maxLength: 16, nullable: false),
                ip = table.Column<string>(maxLength: 45, nullable: false),
                device_id = table.Column<string>(maxLength: 64, nullable: false),
                ua_family = table.Column<string>(maxLength: 64, nullable: false),
                country_code = table.Column<string>(maxLength: 8, nullable: false),
                country_name = table.Column<string>(maxLength: 64, nullable: false),
                province = table.Column<string>(maxLength: 64, nullable: false),
                city = table.Column<string>(maxLength: 64, nullable: false),
                district = table.Column<string>(maxLength: 64, nullable: false),
                isp = table.Column<string>(maxLength: 64, nullable: false),
                asn = table.Column<int>(nullable: true),
                asn_org = table.Column<string>(maxLength: 128, nullable: false),
                network_type = table.Column<string>(maxLength: 16, nullable: false),
                region_key = table.Column<string>(maxLength: 128, nullable: false),
                province_key = table.Column<string>(maxLength: 64, nullable: false),
                latitude = table.Column<double>(nullable: true),
                longitude = table.Column<double>(nullable: true),
                occurred_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: false),
            },
            constraints: table => table.PrimaryKey($"pk_{eventsTable}", x => x.id));
        migrationBuilder.AddIdentity(eventsTable, "id");
        migrationBuilder.CreateIndex($"ix_{eventsTable}_user_id_occurred_at", eventsTable, ["user_id", "occurred_at"]);
        migrationBuilder.CreateIndex($"ix_{eventsTable}_user_id_device_id_occurred_at", eventsTable, ["user_id", "device_id", "occurred_at"]);
        migrationBuilder.CreateIndex($"ix_{eventsTable}_occurred_at", eventsTable, "occurred_at");

        var profilesTable = Prefix + "profiles";
        migrationBuilder.CreateTable(
            name: profilesTable,
            columns: table => new
            {
                user_id = table.Column<long>(nullable: false),
                version = table.Column<long>(nullable: false, defaultValue: 1L),
                risk_score = table.Column<int>(nullable: false, defaultValue: 0),
                risk_level = table.Column<string>(maxLength: 16, nullable: false),
                summary_reason = table.Column<string>(maxLength: 260, nullable: false),
                evidence_json = table.Column<string>(type: migrationBuilder.Json(), nullable: false),
                home_region = table.Column<string>(maxLength: 128, nullable: false),
                recent_regions = table.Column<int>(nullable: false, defaultValue: 0),
                recent_provinces = table.Column<int>(nullable: false, defaultValue: 0),
                recent_devices = table.Column<int>(nullable: false, defaultValue: 0),
                recent_concurrent_hits = table.Column<int>(nullable: false, defaultValue: 0),
                last_ip = table.Column<string>(maxLength: 45, nullable: false),
                last_region = table.Column<string>(maxLength: 128, nullable: false),
                last_active_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: true),
                risk_reset_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: true),
                is_whitelisted = table.Column<bool>(nullable: false, defaultValue: false),
                review_note = table.Column<string>(maxLength: 500, nullable: false),
                reviewed_by = table.Column<long>(nullable: true),
                reviewed_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: true),
                alerted_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: true),
                updated_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: false),
            },
            constraints: table => table.PrimaryKey($"pk_{profilesTable}", x => x.user_id));
        migrationBuilder.CreateIndex($"ix_{profilesTable}_risk_score_updated_at", profilesTable, ["risk_score", "updated_at"]);
        migrationBuilder.CreateIndex($"ix_{profilesTable}_risk_level_is_whitelisted", profilesTable, ["risk_level", "is_whitelisted"]);

        var reviewsTable = Prefix + "reviews";
        migrationBuilder.CreateTable(
            name: reviewsTable,
            columns: table => new
            {
                id = table.Column<long>(nullable: false),
                user_id = table.Column<long>(nullable: false),
                action = table.Column<string>(maxLength: 24, nullable: false),
                score_snapshot = table.Column<int>(nullable: false),
                reason_snapshot = table.Column<string>(maxLength: 260, nullable: false),
                lock_until = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: true),
                is_permanent = table.Column<bool>(nullable: false, defaultValue: false),
                note = table.Column<string>(maxLength: 500, nullable: false),
                operator_id = table.Column<long>(nullable: false),
                operator_name = table.Column<string>(maxLength: 128, nullable: false),
                created_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: false),
            },
            constraints: table => table.PrimaryKey($"pk_{reviewsTable}", x => x.id));
        migrationBuilder.AddIdentity(reviewsTable, "id");
        migrationBuilder.CreateIndex($"ix_{reviewsTable}_user_id_created_at", reviewsTable, ["user_id", "created_at"]);
        migrationBuilder.CreateIndex($"ix_{reviewsTable}_created_at", reviewsTable, "created_at");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.DropTable(Prefix + "reviews");
        migrationBuilder.DropTable(Prefix + "profiles");
        migrationBuilder.DropTable(Prefix + "events");
    }
}
