using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Journal.Data.Migrations
{
    /// <inheritdoc />
    public partial class OrganizationOrders : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_documents_is_memo_is_outgoing_registration_year_registration_number",
                table: "documents");

            migrationBuilder.AddColumn<bool>(
                name: "is_order",
                table: "registered_mail_folders",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "developer",
                table: "documents",
                type: "TEXT",
                maxLength: 500,
                nullable: false,
                defaultValue: "");

            // Inline nullable REFERENCES preserves the existing table, rows and custom triggers.
            migrationBuilder.Sql("ALTER TABLE documents ADD COLUMN developer_id TEXT CONSTRAINT FK_documents_employees_developer_id REFERENCES employees(id) ON DELETE RESTRICT;");

            migrationBuilder.AddColumn<bool>(
                name: "is_order",
                table: "documents",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "is_order",
                table: "audit",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "order_annual_counters",
                columns: table => new
                {
                    year = table.Column<int>(type: "INTEGER", nullable: false),
                    last_number = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_order_annual_counters", x => x.year);
                    table.CheckConstraint("order_counter_identity", "year BETWEEN 1900 AND 9999 AND last_number > 0");
                });

            migrationBuilder.CreateTable(
                name: "order_registration_reservations",
                columns: table => new
                {
                    year = table.Column<int>(type: "INTEGER", nullable: false),
                    number = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_order_registration_reservations", x => new { x.year, x.number });
                    table.CheckConstraint("order_reservation_identity", "number > 0 AND year BETWEEN 1900 AND 9999");
                });

            migrationBuilder.CreateIndex(
                name: "IX_documents_developer_id",
                table: "documents",
                column: "developer_id");

            migrationBuilder.CreateIndex(
                name: "IX_documents_is_order_is_memo_is_outgoing_registration_year_registration_number",
                table: "documents",
                columns: new[] { "is_order", "is_memo", "is_outgoing", "registration_year", "registration_number" },
                unique: true);

            migrationBuilder.Sql("""
                DROP TRIGGER validate_document_kind_insert;
                DROP TRIGGER validate_document_kind_update;
                CREATE TRIGGER validate_document_kind_insert BEFORE INSERT ON documents
                WHEN NOT ((NEW.is_order=1 AND NEW.is_memo=0 AND NEW.is_outgoing=0 AND NEW.nomenclature_code='') OR
                    (NEW.is_order=0 AND ((NEW.is_memo=1 AND NEW.is_outgoing=0 AND NEW.nomenclature_code='') OR
                    (NEW.is_memo=0 AND ((NEW.is_outgoing=0 AND NEW.nomenclature_code='') OR
                    (NEW.is_outgoing=1 AND NEW.nomenclature_code IN ('01','02','03','04','05','06','07')))))))
                BEGIN SELECT RAISE(ABORT, 'Invalid document section or nomenclature code'); END;
                CREATE TRIGGER validate_document_kind_update BEFORE UPDATE OF is_order,is_memo,is_outgoing,nomenclature_code ON documents
                WHEN NEW.is_order <> OLD.is_order OR NEW.is_memo <> OLD.is_memo OR NEW.is_outgoing <> OLD.is_outgoing OR NOT
                    ((NEW.is_order=1 AND NEW.is_memo=0 AND NEW.is_outgoing=0 AND NEW.nomenclature_code='') OR
                    (NEW.is_order=0 AND ((NEW.is_memo=1 AND NEW.is_outgoing=0 AND NEW.nomenclature_code='') OR
                    (NEW.is_memo=0 AND ((NEW.is_outgoing=0 AND NEW.nomenclature_code='') OR
                    (NEW.is_outgoing=1 AND NEW.nomenclature_code IN ('01','02','03','04','05','06','07')))))))
                BEGIN SELECT RAISE(ABORT, 'Document section is immutable; invalid nomenclature code'); END;

                CREATE TRIGGER validate_order_insert BEFORE INSERT ON documents
                WHEN NOT ((NEW.is_order=0 AND NEW.developer_id IS NULL AND NEW.developer='') OR
                    (NEW.is_order=1 AND typeof(NEW.registration_number)='integer' AND length(NEW.title)<=500 AND length(NEW.developer)<=500
                    AND (NEW.developer_id IS NULL OR NEW.developer='')
                    AND NEW.incoming_date IS NULL AND NEW.incoming_number='' AND NEW.sender='' AND NEW.recipient='' AND NEW.executor='' AND NEW.content=''))
                BEGIN SELECT RAISE(ABORT, 'Invalid organization order fields'); END;
                CREATE TRIGGER validate_order_update BEFORE UPDATE ON documents
                WHEN NOT ((NEW.is_order=0 AND NEW.developer_id IS NULL AND NEW.developer='') OR
                    (NEW.is_order=1 AND typeof(NEW.registration_number)='integer' AND length(NEW.title)<=500 AND length(NEW.developer)<=500
                    AND (NEW.developer_id IS NULL OR NEW.developer='')
                    AND NEW.incoming_date IS NULL AND NEW.incoming_number='' AND NEW.sender='' AND NEW.recipient='' AND NEW.executor='' AND NEW.content=''))
                BEGIN SELECT RAISE(ABORT, 'Invalid organization order fields'); END;

                DROP TRIGGER reserve_registration_insert;
                DROP TRIGGER reserve_registration_update;
                CREATE TRIGGER reserve_registration_insert BEFORE INSERT ON documents WHEN NEW.is_outgoing=0 AND NEW.is_memo=0 AND NEW.is_order=0
                BEGIN
                    SELECT RAISE(ABORT, 'Registration number was already used')
                    WHERE NEW.registration_number <= coalesce((SELECT reserved_through FROM annual_counters WHERE year=NEW.registration_year),0)
                        OR EXISTS(SELECT 1 FROM registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;
                CREATE TRIGGER reserve_registration_update BEFORE UPDATE OF registration_year,registration_number ON documents
                WHEN NEW.is_outgoing=0 AND NEW.is_memo=0 AND NEW.is_order=0 AND (NEW.registration_year <> OLD.registration_year OR NEW.registration_number <> OLD.registration_number)
                BEGIN
                    SELECT RAISE(ABORT, 'Registration number was already used')
                    WHERE NEW.registration_number <= coalesce((SELECT reserved_through FROM annual_counters WHERE year=NEW.registration_year),0)
                        OR EXISTS(SELECT 1 FROM registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;

                CREATE TRIGGER protect_order_counter_update BEFORE UPDATE ON order_annual_counters
                WHEN NEW.year <> OLD.year OR NEW.last_number < OLD.last_number
                BEGIN SELECT RAISE(ABORT, 'Order annual counters cannot be reset'); END;
                CREATE TRIGGER protect_order_counter_delete BEFORE DELETE ON order_annual_counters
                BEGIN SELECT RAISE(ABORT, 'Order annual counters cannot be deleted'); END;
                CREATE TRIGGER protect_order_reservation_update BEFORE UPDATE ON order_registration_reservations
                BEGIN SELECT RAISE(ABORT, 'Order registration reservations are permanent'); END;
                CREATE TRIGGER protect_order_reservation_delete BEFORE DELETE ON order_registration_reservations
                BEGIN SELECT RAISE(ABORT, 'Order registration reservations are permanent'); END;
                CREATE TRIGGER reserve_order_insert BEFORE INSERT ON documents WHEN NEW.is_order=1
                BEGIN
                    SELECT RAISE(ABORT, 'Order registration number was already used')
                    WHERE EXISTS(SELECT 1 FROM order_registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO order_registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO order_annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;
                CREATE TRIGGER reserve_order_update BEFORE UPDATE OF registration_year,registration_number ON documents
                WHEN NEW.is_order=1 AND (NEW.registration_year <> OLD.registration_year OR NEW.registration_number <> OLD.registration_number)
                BEGIN
                    SELECT RAISE(ABORT, 'Order registration number was already used')
                    WHERE EXISTS(SELECT 1 FROM order_registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO order_registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO order_annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Downgrade would discard organization orders and permanent reservations. No data was removed.");
        }
    }
}
