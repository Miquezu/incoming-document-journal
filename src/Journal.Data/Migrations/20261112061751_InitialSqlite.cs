using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Journal.Data.Migrations
{
    /// <inheritdoc />
    public partial class InitialSqlite : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "annual_counters",
                columns: table => new
                {
                    year = table.Column<int>(type: "INTEGER", nullable: false),
                    last_number = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_annual_counters", x => x.year);
                    table.CheckConstraint("counter_positive", "last_number > 0");
                    table.CheckConstraint("counter_year", "year BETWEEN 1900 AND 9999");
                });

            migrationBuilder.CreateTable(
                name: "audit",
                columns: table => new
                {
                    id = table.Column<long>(type: "INTEGER", nullable: false)
                        .Annotation("Sqlite:Autoincrement", true),
                    document_id = table.Column<Guid>(type: "TEXT", nullable: true),
                    registration_year = table.Column<int>(type: "INTEGER", nullable: true),
                    registration_number = table.Column<long>(type: "INTEGER", nullable: true),
                    at = table.Column<long>(type: "INTEGER", nullable: false, defaultValueSql: "(unixepoch('now') * 10000000 + 621355968000000000)"),
                    actor_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    actor = table.Column<string>(type: "TEXT", nullable: false),
                    action = table.Column<string>(type: "TEXT", nullable: false),
                    data = table.Column<string>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_audit", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "documents",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    registration_year = table.Column<int>(type: "INTEGER", nullable: false),
                    registration_number = table.Column<long>(type: "INTEGER", nullable: false),
                    registration_date = table.Column<DateOnly>(type: "TEXT", nullable: false),
                    incoming_date = table.Column<DateOnly>(type: "TEXT", nullable: true),
                    incoming_number = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, defaultValue: ""),
                    sender = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false, defaultValue: ""),
                    title = table.Column<string>(type: "TEXT", maxLength: 500, nullable: false, defaultValue: ""),
                    content = table.Column<string>(type: "TEXT", nullable: false, defaultValue: ""),
                    all_users = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    is_archived = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    version = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 1),
                    created_at = table.Column<long>(type: "INTEGER", nullable: false, defaultValueSql: "(unixepoch('now') * 10000000 + 621355968000000000)"),
                    updated_at = table.Column<long>(type: "INTEGER", nullable: false, defaultValueSql: "(unixepoch('now') * 10000000 + 621355968000000000)")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_documents", x => x.id);
                    table.CheckConstraint("document_version", "version > 0");
                    table.CheckConstraint("registration_identity", "registration_number > 0 AND registration_year BETWEEN 1900 AND 9999 AND registration_year = CAST(strftime('%Y',registration_date) AS INTEGER)");
                });

            migrationBuilder.CreateTable(
                name: "employees",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    full_name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    is_active = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_employees", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "file_deletions",
                columns: table => new
                {
                    storage_key = table.Column<string>(type: "TEXT", nullable: false),
                    queued_at = table.Column<long>(type: "INTEGER", nullable: false, defaultValueSql: "(unixepoch('now') * 10000000 + 621355968000000000)"),
                    last_error = table.Column<string>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_file_deletions", x => x.storage_key);
                });

            migrationBuilder.CreateTable(
                name: "users",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    login = table.Column<string>(type: "TEXT", maxLength: 100, nullable: false, collation: "UNICODE_NOCASE"),
                    full_name = table.Column<string>(type: "TEXT", maxLength: 200, nullable: false),
                    password_hash = table.Column<string>(type: "TEXT", nullable: false),
                    is_admin = table.Column<bool>(type: "INTEGER", nullable: false),
                    is_active = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: true),
                    is_local_test = table.Column<bool>(type: "INTEGER", nullable: false, defaultValue: false),
                    failed_attempts = table.Column<int>(type: "INTEGER", nullable: false, defaultValue: 0),
                    locked_until = table.Column<long>(type: "INTEGER", nullable: true),
                    created_at = table.Column<long>(type: "INTEGER", nullable: false, defaultValueSql: "(unixepoch('now') * 10000000 + 621355968000000000)")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_users", x => x.id);
                });

            migrationBuilder.CreateTable(
                name: "attachments",
                columns: table => new
                {
                    id = table.Column<Guid>(type: "TEXT", nullable: false),
                    document_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    file_name = table.Column<string>(type: "TEXT", maxLength: 255, nullable: false),
                    storage_key = table.Column<string>(type: "TEXT", nullable: false),
                    size = table.Column<long>(type: "INTEGER", nullable: false),
                    added_at = table.Column<long>(type: "INTEGER", nullable: false, defaultValueSql: "(unixepoch('now') * 10000000 + 621355968000000000)")
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_attachments", x => x.id);
                    table.CheckConstraint("attachment_size", "size >= 0");
                    table.ForeignKey(
                        name: "FK_attachments_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "document_employees",
                columns: table => new
                {
                    document_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    employee_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    transfer_date = table.Column<DateOnly>(type: "TEXT", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_document_employees", x => new { x.document_id, x.employee_id });
                    table.ForeignKey(
                        name: "FK_document_employees_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_document_employees_employees_employee_id",
                        column: x => x.employee_id,
                        principalTable: "employees",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "document_users",
                columns: table => new
                {
                    document_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    user_id = table.Column<Guid>(type: "TEXT", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_document_users", x => new { x.document_id, x.user_id });
                    table.ForeignKey(
                        name: "FK_document_users_documents_document_id",
                        column: x => x.document_id,
                        principalTable: "documents",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_document_users_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "sessions",
                columns: table => new
                {
                    token_hash = table.Column<string>(type: "TEXT", nullable: false),
                    user_id = table.Column<Guid>(type: "TEXT", nullable: false),
                    expires_at = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_sessions", x => x.token_hash);
                    table.ForeignKey(
                        name: "FK_sessions_users_user_id",
                        column: x => x.user_id,
                        principalTable: "users",
                        principalColumn: "id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_attachments_document_id",
                table: "attachments",
                column: "document_id");

            migrationBuilder.CreateIndex(
                name: "IX_attachments_storage_key",
                table: "attachments",
                column: "storage_key",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_audit_document_id_id",
                table: "audit",
                columns: new[] { "document_id", "id" });

            migrationBuilder.CreateIndex(
                name: "IX_document_employees_employee_id_document_id",
                table: "document_employees",
                columns: new[] { "employee_id", "document_id" });

            migrationBuilder.CreateIndex(
                name: "IX_document_users_user_id_document_id",
                table: "document_users",
                columns: new[] { "user_id", "document_id" });

            migrationBuilder.CreateIndex(
                name: "IX_documents_registration_year_registration_number",
                table: "documents",
                columns: new[] { "registration_year", "registration_number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_sessions_expires_at",
                table: "sessions",
                column: "expires_at");

            migrationBuilder.CreateIndex(
                name: "IX_sessions_user_id",
                table: "sessions",
                column: "user_id");

            migrationBuilder.CreateIndex(
                name: "IX_users_login",
                table: "users",
                column: "login",
                unique: true);

            migrationBuilder.Sql("""
                CREATE TRIGGER immutable_registration BEFORE UPDATE OF registration_year,registration_number ON documents
                WHEN NEW.registration_year <> OLD.registration_year OR NEW.registration_number <> OLD.registration_number
                BEGIN SELECT RAISE(ABORT, 'Registration identity is immutable'); END;
                CREATE TRIGGER protect_audit_update BEFORE UPDATE ON audit
                BEGIN SELECT RAISE(ABORT, 'Audit is append-only'); END;
                CREATE TRIGGER protect_audit_delete BEFORE DELETE ON audit
                BEGIN SELECT RAISE(ABORT, 'Audit is append-only'); END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "annual_counters");

            migrationBuilder.DropTable(
                name: "attachments");

            migrationBuilder.DropTable(
                name: "audit");

            migrationBuilder.DropTable(
                name: "document_employees");

            migrationBuilder.DropTable(
                name: "document_users");

            migrationBuilder.DropTable(
                name: "file_deletions");

            migrationBuilder.DropTable(
                name: "sessions");

            migrationBuilder.DropTable(
                name: "employees");

            migrationBuilder.DropTable(
                name: "documents");

            migrationBuilder.DropTable(
                name: "users");
        }
    }
}
