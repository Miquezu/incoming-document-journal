using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Journal.Data.Migrations
{
    /// <inheritdoc />
    public partial class OutgoingDocuments : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_documents_registration_year_registration_number",
                table: "documents");

            migrationBuilder.AddColumn<string>(
                name: "move_code",
                table: "registered_mail_folders",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "nomenclature_code",
                table: "registered_mail_folders",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "owner_code",
                table: "registered_mail_folders",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "sibling_source_root",
                table: "registered_mail_folders",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "executor",
                table: "documents",
                type: "TEXT",
                maxLength: 200,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "is_outgoing",
                table: "documents",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "nomenclature_code",
                table: "documents",
                type: "TEXT",
                maxLength: 2,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<string>(
                name: "recipient",
                table: "documents",
                type: "TEXT",
                maxLength: 500,
                nullable: false,
                defaultValue: "");

            migrationBuilder.AddColumn<bool>(
                name: "is_outgoing",
                table: "audit",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "nomenclature_code",
                table: "audit",
                type: "TEXT",
                nullable: false,
                defaultValue: "");

            migrationBuilder.CreateTable(
                name: "outgoing_annual_counters",
                columns: table => new
                {
                    year = table.Column<int>(type: "INTEGER", nullable: false),
                    last_number = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outgoing_annual_counters", x => x.year);
                    table.CheckConstraint("outgoing_counter_identity", "year BETWEEN 1900 AND 9999 AND last_number > 0");
                });

            migrationBuilder.CreateTable(
                name: "outgoing_registration_reservations",
                columns: table => new
                {
                    year = table.Column<int>(type: "INTEGER", nullable: false),
                    number = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_outgoing_registration_reservations", x => new { x.year, x.number });
                    table.CheckConstraint("outgoing_reservation_identity", "number > 0 AND year BETWEEN 1900 AND 9999");
                });

            migrationBuilder.CreateIndex(
                name: "IX_documents_is_outgoing_registration_year_registration_number",
                table: "documents",
                columns: new[] { "is_outgoing", "registration_year", "registration_number" },
                unique: true);

            // Additive migration: no document/audit rewrite, counter reset, blob or shared-folder access.
            migrationBuilder.Sql("""
                DROP TRIGGER immutable_registration;
                CREATE TRIGGER immutable_registration BEFORE UPDATE OF registration_year,registration_number,registration_date,nomenclature_code,created_at ON documents
                WHEN NEW.created_at <> OLD.created_at OR
                    ((NEW.registration_year <> OLD.registration_year OR NEW.registration_number <> OLD.registration_number OR
                      NEW.registration_date <> OLD.registration_date OR NEW.nomenclature_code <> OLD.nomenclature_code)
                    AND registration_correction_allowed() <> 1)
                BEGIN SELECT RAISE(ABORT, 'Use the audited registration correction operation'); END;

                CREATE TRIGGER validate_document_kind_insert BEFORE INSERT ON documents
                WHEN NOT ((NEW.is_outgoing=0 AND NEW.nomenclature_code='') OR
                          (NEW.is_outgoing=1 AND NEW.nomenclature_code IN ('01','02','03','04','05','06','07')))
                BEGIN SELECT RAISE(ABORT, 'Invalid document section or nomenclature code'); END;
                CREATE TRIGGER validate_document_kind_update BEFORE UPDATE OF is_outgoing,nomenclature_code ON documents
                WHEN NEW.is_outgoing <> OLD.is_outgoing OR NOT
                    ((NEW.is_outgoing=0 AND NEW.nomenclature_code='') OR
                     (NEW.is_outgoing=1 AND NEW.nomenclature_code IN ('01','02','03','04','05','06','07')))
                BEGIN SELECT RAISE(ABORT, 'Document section is immutable; invalid nomenclature code'); END;

                DROP TRIGGER reserve_registration_insert;
                DROP TRIGGER reserve_registration_update;
                CREATE TRIGGER reserve_registration_insert BEFORE INSERT ON documents WHEN NEW.is_outgoing=0
                BEGIN
                    SELECT RAISE(ABORT, 'Registration number was already used')
                    WHERE NEW.registration_number <= coalesce((SELECT reserved_through FROM annual_counters WHERE year=NEW.registration_year),0)
                        OR EXISTS(SELECT 1 FROM registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;
                CREATE TRIGGER reserve_registration_update BEFORE UPDATE OF registration_year,registration_number ON documents
                WHEN NEW.is_outgoing=0 AND (NEW.registration_year <> OLD.registration_year OR NEW.registration_number <> OLD.registration_number)
                BEGIN
                    SELECT RAISE(ABORT, 'Registration number was already used')
                    WHERE NEW.registration_number <= coalesce((SELECT reserved_through FROM annual_counters WHERE year=NEW.registration_year),0)
                        OR EXISTS(SELECT 1 FROM registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;

                CREATE TRIGGER protect_outgoing_counter_update BEFORE UPDATE ON outgoing_annual_counters
                WHEN NEW.year <> OLD.year OR NEW.last_number < OLD.last_number
                BEGIN SELECT RAISE(ABORT, 'Outgoing annual counters cannot be reset'); END;
                CREATE TRIGGER protect_outgoing_counter_delete BEFORE DELETE ON outgoing_annual_counters
                BEGIN SELECT RAISE(ABORT, 'Outgoing annual counters cannot be deleted'); END;
                CREATE TRIGGER protect_outgoing_reservation_update BEFORE UPDATE ON outgoing_registration_reservations
                BEGIN SELECT RAISE(ABORT, 'Outgoing registration reservations are permanent'); END;
                CREATE TRIGGER protect_outgoing_reservation_delete BEFORE DELETE ON outgoing_registration_reservations
                BEGIN SELECT RAISE(ABORT, 'Outgoing registration reservations are permanent'); END;
                CREATE TRIGGER reserve_outgoing_insert BEFORE INSERT ON documents WHEN NEW.is_outgoing=1
                BEGIN
                    SELECT RAISE(ABORT, 'Outgoing registration number was already used')
                    WHERE EXISTS(SELECT 1 FROM outgoing_registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO outgoing_registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO outgoing_annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;
                CREATE TRIGGER reserve_outgoing_update BEFORE UPDATE OF registration_year,registration_number ON documents
                WHEN NEW.is_outgoing=1 AND (NEW.registration_year <> OLD.registration_year OR NEW.registration_number <> OLD.registration_number)
                BEGIN
                    SELECT RAISE(ABORT, 'Outgoing registration number was already used')
                    WHERE EXISTS(SELECT 1 FROM outgoing_registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO outgoing_registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO outgoing_annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new System.NotSupportedException("Downgrade would discard outgoing registrations and permanent reservations. No data was removed.");
        }
    }
}
