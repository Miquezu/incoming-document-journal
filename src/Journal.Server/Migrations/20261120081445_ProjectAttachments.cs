using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Journal.Data.Migrations
{
    /// <inheritdoc />
    public partial class ProjectAttachments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "local_identity",
                table: "file_deletions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "local_hash",
                table: "file_deletions",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "local_size",
                table: "file_deletions",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "customer_order_attachments",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    order_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    file_name = table.Column<string>(type: "TEXT", nullable: false),
                    storage_key = table.Column<string>(type: "TEXT", nullable: false),
                    size = table.Column<long>(type: "INTEGER", nullable: false),
                    hash = table.Column<string>(type: "TEXT", nullable: false),
                    local_identity = table.Column<string>(type: "TEXT", nullable: false),
                    revision = table.Column<Guid>(type: "TEXT", nullable: false),
                    root = table.Column<string>(type: "TEXT", nullable: true),
                    directory_identity = table.Column<string>(type: "TEXT", nullable: true),
                    stage_name = table.Column<string>(type: "TEXT", nullable: true),
                    copy_identity = table.Column<string>(type: "TEXT", nullable: true),
                    copy_state = table.Column<int>(type: "INTEGER", nullable: false),
                    copy_error = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_customer_order_attachments", x => x.id);
                    table.CheckConstraint("project_attachment_copy_state", "(copy_state IN (0,4) AND root IS NULL AND directory_identity IS NULL AND copy_identity IS NULL AND stage_name IS NULL)\nOR\n(copy_state IN (1,2,3) AND root IS NOT NULL AND directory_identity IS NOT NULL AND copy_identity IS NOT NULL AND stage_name IS NOT NULL)");
                    table.CheckConstraint("project_attachment_hash", "length(hash) = 64 AND hash NOT GLOB '*[^0-9A-F]*'");
                    table.CheckConstraint("project_attachment_local_identity", "length(local_identity) = 80 AND local_identity NOT GLOB '*[^0-9A-F]*'");
                    table.CheckConstraint("project_attachment_size", "size BETWEEN 0 AND 10737418240");
                    table.ForeignKey(
                        name: "FK_customer_order_attachments_customer_orders_order_id",
                        column: x => x.order_id,
                        principalTable: "customer_orders",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_customer_order_attachments_order_id",
                table: "customer_order_attachments",
                column: "order_id");

            migrationBuilder.CreateIndex(
                name: "IX_customer_order_attachments_storage_key",
                table: "customer_order_attachments",
                column: "storage_key",
                unique: true);

            // shortcut: EF does not model these lookup collations; recreate the indexes if their tables are rebuilt.
            migrationBuilder.Sql("""
                CREATE INDEX IX_attachments_storage_key_nocase ON attachments (storage_key COLLATE NOCASE);
                CREATE INDEX IX_customer_order_attachments_storage_key_nocase ON customer_order_attachments (storage_key COLLATE NOCASE);
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Откат потеряет сведения о файлах проектов. Откат миграции запрещён.");
        }
    }
}
