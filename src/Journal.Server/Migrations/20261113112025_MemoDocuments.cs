using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Journal.Data.Migrations
{
    /// <inheritdoc />
    public partial class MemoDocuments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_documents_is_outgoing_registration_year_registration_number",
                table: "documents");

            migrationBuilder.AddColumn<bool>(
                name: "is_memo",
                table: "registered_mail_folders",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<long>(
                name: "amount_kopecks",
                table: "documents",
                type: "INTEGER",
                nullable: true);

            // Inline nullable REFERENCES avoids EF's SQLite table rebuild and preserves legacy triggers/data.
            migrationBuilder.Sql("ALTER TABLE documents ADD COLUMN author_id TEXT CONSTRAINT FK_documents_employees_author_id REFERENCES employees(id) ON DELETE RESTRICT;");

            migrationBuilder.AddColumn<bool>(
                name: "is_memo",
                table: "documents",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "memo_type",
                table: "documents",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "payment_recipient",
                table: "documents",
                type: "TEXT",
                maxLength: 2000,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "transferred_to",
                table: "documents",
                type: "TEXT",
                maxLength: 500,
                nullable: false,
                defaultValue: "");

            migrationBuilder.Sql("ALTER TABLE documents ADD COLUMN transferred_to_id TEXT CONSTRAINT FK_documents_employees_transferred_to_id REFERENCES employees(id) ON DELETE RESTRICT;");

            migrationBuilder.AddColumn<bool>(
                name: "is_memo",
                table: "audit",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.CreateTable(
                name: "memo_annual_counters",
                columns: table => new
                {
                    year = table.Column<int>(type: "INTEGER", nullable: false),
                    last_number = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_memo_annual_counters", x => x.year);
                    table.CheckConstraint("memo_counter_identity", "year BETWEEN 1900 AND 9999 AND last_number > 0");
                });

            migrationBuilder.CreateTable(
                name: "memo_registration_reservations",
                columns: table => new
                {
                    year = table.Column<int>(type: "INTEGER", nullable: false),
                    number = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_memo_registration_reservations", x => new { x.year, x.number });
                    table.CheckConstraint("memo_reservation_identity", "number > 0 AND year BETWEEN 1900 AND 9999");
                });

            migrationBuilder.CreateIndex(
                name: "IX_documents_author_id",
                table: "documents",
                column: "author_id");

            migrationBuilder.CreateIndex(
                name: "IX_documents_is_memo_is_outgoing_registration_year_registration_number",
                table: "documents",
                columns: new[] { "is_memo", "is_outgoing", "registration_year", "registration_number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_documents_transferred_to_id",
                table: "documents",
                column: "transferred_to_id");

            migrationBuilder.Sql("""
                DROP TRIGGER validate_document_kind_insert;
                DROP TRIGGER validate_document_kind_update;
                CREATE TRIGGER validate_document_kind_insert BEFORE INSERT ON documents
                WHEN NOT ((NEW.is_memo=1 AND NEW.is_outgoing=0 AND NEW.nomenclature_code='') OR
                    (NEW.is_memo=0 AND ((NEW.is_outgoing=0 AND NEW.nomenclature_code='') OR
                    (NEW.is_outgoing=1 AND NEW.nomenclature_code IN ('01','02','03','04','05','06','07')))))
                BEGIN SELECT RAISE(ABORT, 'Invalid document section or nomenclature code'); END;
                CREATE TRIGGER validate_document_kind_update BEFORE UPDATE OF is_memo,is_outgoing,nomenclature_code ON documents
                WHEN NEW.is_memo <> OLD.is_memo OR NEW.is_outgoing <> OLD.is_outgoing OR NOT
                    ((NEW.is_memo=1 AND NEW.is_outgoing=0 AND NEW.nomenclature_code='') OR
                    (NEW.is_memo=0 AND ((NEW.is_outgoing=0 AND NEW.nomenclature_code='') OR
                    (NEW.is_outgoing=1 AND NEW.nomenclature_code IN ('01','02','03','04','05','06','07')))))
                BEGIN SELECT RAISE(ABORT, 'Document section is immutable; invalid nomenclature code'); END;

                CREATE TRIGGER validate_memo_insert BEFORE INSERT ON documents
                WHEN NOT ((NEW.is_memo=0 AND NEW.memo_type='' AND NEW.author_id IS NULL AND NEW.transferred_to_id IS NULL
                    AND NEW.transferred_to='' AND NEW.payment_recipient='' AND NEW.amount_kopecks IS NULL) OR
                    (NEW.is_memo=1 AND NEW.author_id IS NOT NULL AND length(NEW.transferred_to)<=500
                    AND (NEW.transferred_to_id IS NULL OR NEW.transferred_to='')
                    AND NEW.incoming_date IS NULL AND NEW.incoming_number='' AND NEW.sender='' AND NEW.recipient='' AND NEW.executor='' AND NEW.content=''
                    AND ((NEW.memo_type='payment' AND NEW.title='' AND length(trim(NEW.payment_recipient)) BETWEEN 1 AND 2000
                        AND typeof(NEW.amount_kopecks)='integer' AND NEW.amount_kopecks>0) OR
                    (NEW.memo_type='report' AND length(trim(NEW.title)) BETWEEN 1 AND 500 AND NEW.payment_recipient='' AND NEW.amount_kopecks IS NULL))))
                BEGIN SELECT RAISE(ABORT, 'Invalid memo fields or money'); END;
                CREATE TRIGGER validate_memo_update BEFORE UPDATE ON documents
                WHEN NOT ((NEW.is_memo=0 AND NEW.memo_type='' AND NEW.author_id IS NULL AND NEW.transferred_to_id IS NULL
                    AND NEW.transferred_to='' AND NEW.payment_recipient='' AND NEW.amount_kopecks IS NULL) OR
                    (NEW.is_memo=1 AND NEW.author_id IS NOT NULL AND length(NEW.transferred_to)<=500
                    AND (NEW.transferred_to_id IS NULL OR NEW.transferred_to='')
                    AND NEW.incoming_date IS NULL AND NEW.incoming_number='' AND NEW.sender='' AND NEW.recipient='' AND NEW.executor='' AND NEW.content=''
                    AND ((NEW.memo_type='payment' AND NEW.title='' AND length(trim(NEW.payment_recipient)) BETWEEN 1 AND 2000
                        AND typeof(NEW.amount_kopecks)='integer' AND NEW.amount_kopecks>0) OR
                    (NEW.memo_type='report' AND length(trim(NEW.title)) BETWEEN 1 AND 500 AND NEW.payment_recipient='' AND NEW.amount_kopecks IS NULL))))
                BEGIN SELECT RAISE(ABORT, 'Invalid memo fields or money'); END;

                DROP TRIGGER reserve_registration_insert;
                DROP TRIGGER reserve_registration_update;
                CREATE TRIGGER reserve_registration_insert BEFORE INSERT ON documents WHEN NEW.is_outgoing=0 AND NEW.is_memo=0
                BEGIN
                    SELECT RAISE(ABORT, 'Registration number was already used')
                    WHERE NEW.registration_number <= coalesce((SELECT reserved_through FROM annual_counters WHERE year=NEW.registration_year),0)
                        OR EXISTS(SELECT 1 FROM registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;
                CREATE TRIGGER reserve_registration_update BEFORE UPDATE OF registration_year,registration_number ON documents
                WHEN NEW.is_outgoing=0 AND NEW.is_memo=0 AND (NEW.registration_year <> OLD.registration_year OR NEW.registration_number <> OLD.registration_number)
                BEGIN
                    SELECT RAISE(ABORT, 'Registration number was already used')
                    WHERE NEW.registration_number <= coalesce((SELECT reserved_through FROM annual_counters WHERE year=NEW.registration_year),0)
                        OR EXISTS(SELECT 1 FROM registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;

                CREATE TRIGGER protect_memo_counter_update BEFORE UPDATE ON memo_annual_counters
                WHEN NEW.year <> OLD.year OR NEW.last_number < OLD.last_number
                BEGIN SELECT RAISE(ABORT, 'Memo annual counters cannot be reset'); END;
                CREATE TRIGGER protect_memo_counter_delete BEFORE DELETE ON memo_annual_counters
                BEGIN SELECT RAISE(ABORT, 'Memo annual counters cannot be deleted'); END;
                CREATE TRIGGER protect_memo_reservation_update BEFORE UPDATE ON memo_registration_reservations
                BEGIN SELECT RAISE(ABORT, 'Memo registration reservations are permanent'); END;
                CREATE TRIGGER protect_memo_reservation_delete BEFORE DELETE ON memo_registration_reservations
                BEGIN SELECT RAISE(ABORT, 'Memo registration reservations are permanent'); END;
                CREATE TRIGGER reserve_memo_insert BEFORE INSERT ON documents WHEN NEW.is_memo=1
                BEGIN
                    SELECT RAISE(ABORT, 'Memo registration number was already used')
                    WHERE EXISTS(SELECT 1 FROM memo_registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO memo_registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO memo_annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;
                CREATE TRIGGER reserve_memo_update BEFORE UPDATE OF registration_year,registration_number ON documents
                WHEN NEW.is_memo=1 AND (NEW.registration_year <> OLD.registration_year OR NEW.registration_number <> OLD.registration_number)
                BEGIN
                    SELECT RAISE(ABORT, 'Memo registration number was already used')
                    WHERE EXISTS(SELECT 1 FROM memo_registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO memo_registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO memo_annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new NotSupportedException("Downgrade would discard memos and permanent reservations. No data was removed.");
        }
    }
}
