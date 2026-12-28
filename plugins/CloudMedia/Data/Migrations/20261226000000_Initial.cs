using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using NetPress.Data;

namespace NetPress.Plugins.CloudMedia.Data.Migrations;

/// <summary>SQLite、PostgreSQL、MySQL 共用的 Cloud Media 初始迁移。</summary>
[DbContext(typeof(CloudMediaDbContext))]
[Migration("20261226000000_Initial")]
internal sealed class Initial : Migration
{
    private const string Prefix = CloudMediaIds.TablePrefix;

    protected override void Up(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);

        var objectsTable = Prefix + "objects";
        migrationBuilder.CreateTable(
            name: objectsTable,
            columns: table => new
            {
                id = table.Column<long>(nullable: false),
                local_path = table.Column<string>(maxLength: 512, nullable: false),
                media_id = table.Column<long>(nullable: true),
                role = table.Column<string>(maxLength: 24, nullable: false),
                provider = table.Column<string>(maxLength: 32, nullable: false),
                bucket = table.Column<string>(maxLength: 128, nullable: false),
                remote_key = table.Column<string>(maxLength: 1024, nullable: false),
                remote_key_hash = table.Column<string>(maxLength: 64, fixedLength: true, nullable: false),
                etag = table.Column<string>(maxLength: 128, nullable: false),
                size_bytes = table.Column<long>(nullable: false, defaultValue: 0L),
                mime_type = table.Column<string>(maxLength: 128, nullable: false),
                sync_state = table.Column<string>(maxLength: 16, nullable: false),
                local_exists = table.Column<bool>(nullable: false, defaultValue: true),
                is_external_import = table.Column<bool>(nullable: false, defaultValue: false),
                synced_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: false),
                verified_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: true),
                updated_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: false),
            },
            constraints: table => table.PrimaryKey($"pk_{objectsTable}", x => x.id));
        migrationBuilder.AddIdentity(objectsTable, "id");
        migrationBuilder.CreateIndex($"ux_{objectsTable}_local_path", objectsTable, "local_path", unique: true);
        migrationBuilder.CreateIndex($"ux_{objectsTable}_remote_key_hash", objectsTable, "remote_key_hash", unique: true);
        migrationBuilder.CreateIndex($"ix_{objectsTable}_media_id", objectsTable, "media_id");
        migrationBuilder.CreateIndex($"ix_{objectsTable}_sync_state_local_exists", objectsTable, ["sync_state", "local_exists"]);
        migrationBuilder.CreateIndex($"ix_{objectsTable}_updated_at", objectsTable, "updated_at");

        var runsTable = Prefix + "sync_runs";
        migrationBuilder.CreateTable(
            name: runsTable,
            columns: table => new
            {
                id = table.Column<long>(nullable: false),
                run_type = table.Column<string>(maxLength: 24, nullable: false),
                status = table.Column<string>(maxLength: 24, nullable: false),
                cursor_time = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: true),
                cursor_id = table.Column<long>(nullable: false, defaultValue: 0L),
                payload_json = table.Column<string>(type: migrationBuilder.Json(), nullable: false),
                total_items = table.Column<int>(nullable: false, defaultValue: 0),
                processed_items = table.Column<int>(nullable: false, defaultValue: 0),
                succeeded_items = table.Column<int>(nullable: false, defaultValue: 0),
                skipped_items = table.Column<int>(nullable: false, defaultValue: 0),
                failed_items = table.Column<int>(nullable: false, defaultValue: 0),
                bytes_transferred = table.Column<long>(nullable: false, defaultValue: 0L),
                summary_message = table.Column<string>(maxLength: 500, nullable: false),
                operator_id = table.Column<long>(nullable: true),
                started_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: false),
                finished_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: true),
                updated_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: false),
            },
            constraints: table => table.PrimaryKey($"pk_{runsTable}", x => x.id));
        migrationBuilder.AddIdentity(runsTable, "id");
        migrationBuilder.CreateIndex($"ix_{runsTable}_status_updated_at", runsTable, ["status", "updated_at"]);
        migrationBuilder.CreateIndex($"ix_{runsTable}_started_at", runsTable, "started_at");

        var errorsTable = Prefix + "sync_errors";
        migrationBuilder.CreateTable(
            name: errorsTable,
            columns: table => new
            {
                id = table.Column<long>(nullable: false),
                run_id = table.Column<long>(nullable: false, defaultValue: 0L),
                media_id = table.Column<long>(nullable: true),
                target_path = table.Column<string>(maxLength: 1024, nullable: false),
                error_code = table.Column<string>(maxLength: 64, nullable: false),
                error_message = table.Column<string>(maxLength: 500, nullable: false),
                retry_count = table.Column<int>(nullable: false, defaultValue: 0),
                resolved = table.Column<bool>(nullable: false, defaultValue: false),
                created_at = table.Column<DateTime>(type: migrationBuilder.Timestamp(), nullable: false),
            },
            constraints: table => table.PrimaryKey($"pk_{errorsTable}", x => x.id));
        migrationBuilder.AddIdentity(errorsTable, "id");
        migrationBuilder.CreateIndex($"ix_{errorsTable}_run_id_resolved", errorsTable, ["run_id", "resolved"]);
        migrationBuilder.CreateIndex($"ix_{errorsTable}_resolved_created_at", errorsTable, ["resolved", "created_at"]);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        ArgumentNullException.ThrowIfNull(migrationBuilder);
        migrationBuilder.DropTable(Prefix + "sync_errors");
        migrationBuilder.DropTable(Prefix + "sync_runs");
        migrationBuilder.DropTable(Prefix + "objects");
    }
}
