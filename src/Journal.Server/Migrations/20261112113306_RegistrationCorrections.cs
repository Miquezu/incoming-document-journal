using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Journal.Data.Migrations
{
    /// <inheritdoc />
    public partial class RegistrationCorrections : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<long>(
                name: "reserved_through",
                table: "annual_counters",
                type: "INTEGER",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.CreateTable(
                name: "registration_reservations",
                columns: table => new
                {
                    year = table.Column<int>(type: "INTEGER", nullable: false),
                    number = table.Column<long>(type: "INTEGER", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_registration_reservations", x => new { x.year, x.number });
                    table.CheckConstraint("reservation_identity", "number > 0 AND year BETWEEN 1900 AND 9999");
                });

            migrationBuilder.Sql("""
                INSERT INTO registration_reservations(year,number)
                SELECT registration_year,registration_number FROM documents
                UNION
                SELECT registration_year,registration_number FROM audit
                WHERE registration_year BETWEEN 1900 AND 9999 AND registration_number > 0
                UNION
                SELECT registration_year,registration_number FROM registered_mail_folders
                WHERE registration_year BETWEEN 1900 AND 9999 AND registration_number > 0;

                INSERT INTO annual_counters(year,last_number)
                SELECT year,max(number) FROM registration_reservations GROUP BY year
                ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                -- Compactly reserve the legacy issued range, including deleted rows, without expanding Int64 counters.
                UPDATE annual_counters SET reserved_through=last_number;

                DROP TRIGGER immutable_registration;
                CREATE TRIGGER immutable_registration BEFORE UPDATE OF registration_year,registration_number,registration_date,created_at ON documents
                WHEN NEW.created_at <> OLD.created_at OR
                    ((NEW.registration_year <> OLD.registration_year OR NEW.registration_number <> OLD.registration_number OR NEW.registration_date <> OLD.registration_date)
                    AND registration_correction_allowed() <> 1)
                BEGIN SELECT RAISE(ABORT, 'Use the audited registration correction operation'); END;

                CREATE TRIGGER protect_counter_update BEFORE UPDATE ON annual_counters
                WHEN NEW.year <> OLD.year OR NEW.last_number < OLD.last_number OR NEW.reserved_through <> OLD.reserved_through
                BEGIN SELECT RAISE(ABORT, 'Annual counters and legacy reservations cannot be reset'); END;
                CREATE TRIGGER protect_counter_delete BEFORE DELETE ON annual_counters
                BEGIN SELECT RAISE(ABORT, 'Annual counters cannot be deleted'); END;
                CREATE TRIGGER protect_reservation_update BEFORE UPDATE ON registration_reservations
                BEGIN SELECT RAISE(ABORT, 'Registration reservations are permanent'); END;
                CREATE TRIGGER protect_reservation_delete BEFORE DELETE ON registration_reservations
                BEGIN SELECT RAISE(ABORT, 'Registration reservations are permanent'); END;

                CREATE TRIGGER reserve_registration_insert BEFORE INSERT ON documents
                BEGIN
                    SELECT RAISE(ABORT, 'Registration number was already used')
                    WHERE NEW.registration_number <= coalesce((SELECT reserved_through FROM annual_counters WHERE year=NEW.registration_year),0)
                        OR EXISTS(SELECT 1 FROM registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;

                CREATE TRIGGER reserve_registration_update BEFORE UPDATE OF registration_year,registration_number ON documents
                WHEN NEW.registration_year <> OLD.registration_year OR NEW.registration_number <> OLD.registration_number
                BEGIN
                    SELECT RAISE(ABORT, 'Registration number was already used')
                    WHERE NEW.registration_number <= coalesce((SELECT reserved_through FROM annual_counters WHERE year=NEW.registration_year),0)
                        OR EXISTS(SELECT 1 FROM registration_reservations WHERE year=NEW.registration_year AND number=NEW.registration_number);
                    INSERT INTO registration_reservations(year,number) VALUES(NEW.registration_year,NEW.registration_number);
                    INSERT INTO annual_counters(year,last_number) VALUES(NEW.registration_year,NEW.registration_number)
                    ON CONFLICT(year) DO UPDATE SET last_number=max(last_number,excluded.last_number);
                END;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            throw new System.NotSupportedException("Downgrade would discard permanent registration reservations. Use a matching application version; no data was removed.");
        }
    }
}
