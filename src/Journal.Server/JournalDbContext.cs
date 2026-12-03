using System.ComponentModel.DataAnnotations.Schema;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Unicode;
using Journal.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Journal.Data;

public sealed class JournalDbContext(DbContextOptions<JournalDbContext> options) : DbContext(options)
{
    public DbSet<User> Users => Set<User>();
    public DbSet<Session> Sessions => Set<Session>();
    public DbSet<Employee> Employees => Set<Employee>();
    public DbSet<AnnualCounter> AnnualCounters => Set<AnnualCounter>();
    public DbSet<RegistrationReservation> RegistrationReservations => Set<RegistrationReservation>();
    public DbSet<OutgoingAnnualCounter> OutgoingAnnualCounters => Set<OutgoingAnnualCounter>();
    public DbSet<OutgoingRegistrationReservation> OutgoingRegistrationReservations => Set<OutgoingRegistrationReservation>();
    public DbSet<MemoAnnualCounter> MemoAnnualCounters => Set<MemoAnnualCounter>();
    public DbSet<MemoRegistrationReservation> MemoRegistrationReservations => Set<MemoRegistrationReservation>();
    public DbSet<OrderAnnualCounter> OrderAnnualCounters => Set<OrderAnnualCounter>();
    public DbSet<OrderRegistrationReservation> OrderRegistrationReservations => Set<OrderRegistrationReservation>();
    public DbSet<TripOrderAnnualCounter> TripOrderAnnualCounters => Set<TripOrderAnnualCounter>();
    public DbSet<TripOrderRegistrationReservation> TripOrderRegistrationReservations => Set<TripOrderRegistrationReservation>();
    public DbSet<DocumentTrip> DocumentTrips => Set<DocumentTrip>();
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<DocumentUser> DocumentUsers => Set<DocumentUser>();
    public DbSet<DocumentEmployee> DocumentEmployees => Set<DocumentEmployee>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();
    public DbSet<FileDeletion> FileDeletions => Set<FileDeletion>();
    public DbSet<RegisteredMailSetting> RegisteredMailSettings => Set<RegisteredMailSetting>();
    public DbSet<RegisteredMailFolder> RegisteredMailFolders => Set<RegisteredMailFolder>();
    internal DbSet<CustomerOrder> CustomerOrders => Set<CustomerOrder>();
    internal DbSet<CustomerOrderDocument> CustomerOrderDocuments => Set<CustomerOrderDocument>();
    internal DbSet<CustomerOrderAttachment> CustomerOrderAttachments => Set<CustomerOrderAttachment>();
    private static readonly JsonSerializerOptions AuditJson = new() { Encoder = JavaScriptEncoder.Create(UnicodeRanges.All) };

    protected override void ConfigureConventions(ModelConfigurationBuilder builder) =>
        builder.Properties<DateTimeOffset>().HaveConversion<UtcTicksConverter>();

    protected override void OnModelCreating(ModelBuilder model)
    {
        const string now = "(unixepoch('now') * 10000000 + 621355968000000000)";
        model.Entity<User>(e =>
        {
            e.ToTable("users");
            e.HasKey(x => x.Id);
            e.Property(x => x.Login).UseCollation("UNICODE_NOCASE").HasMaxLength(100);
            e.HasIndex(x => x.Login).IsUnique();
            e.Property(x => x.FullName).HasMaxLength(200);
            e.Property(x => x.IsActive).HasDefaultValue(true);
            e.Property(x => x.IsLocalTest).HasDefaultValue(false);
            e.Property(x => x.CreatedAt).HasDefaultValueSql(now);
            e.Property(x => x.FailedAttempts).HasDefaultValue(0);
        });
        model.Entity<Session>(e =>
        {
            e.ToTable("sessions");
            e.HasKey(x => x.TokenHash);
            e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.ExpiresAt);
        });
        model.Entity<Employee>(e =>
        {
            e.ToTable("employees");
            e.Property(x => x.FullName).HasMaxLength(200);
            e.Property(x => x.IsActive).HasDefaultValue(true);
        });
        model.Entity<AnnualCounter>(e =>
        {
            e.ToTable("annual_counters", t =>
            {
                t.HasCheckConstraint("counter_year", "year BETWEEN 1900 AND 9999");
                t.HasCheckConstraint("counter_positive", "last_number > 0");
                t.HasTrigger("protect_counter_update");
                t.HasTrigger("protect_counter_delete");
            });
            e.HasKey(x => x.Year);
            e.Property(x => x.Year).ValueGeneratedNever();
            e.Property(x => x.ReservedThrough).HasDefaultValue(0L);
        });
        model.Entity<RegistrationReservation>(e =>
        {
            e.ToTable("registration_reservations", t =>
            {
                t.HasCheckConstraint("reservation_identity", "number > 0 AND year BETWEEN 1900 AND 9999");
                t.HasTrigger("protect_reservation_update");
                t.HasTrigger("protect_reservation_delete");
            });
            e.HasKey(x => new { x.Year, x.Number });
        });
        model.Entity<OutgoingAnnualCounter>(e =>
        {
            e.ToTable("outgoing_annual_counters", t =>
            {
                t.HasCheckConstraint("outgoing_counter_identity", "year BETWEEN 1900 AND 9999 AND last_number > 0");
                t.HasTrigger("protect_outgoing_counter_update"); t.HasTrigger("protect_outgoing_counter_delete");
            });
            e.HasKey(x => x.Year); e.Property(x => x.Year).ValueGeneratedNever();
        });
        model.Entity<OutgoingRegistrationReservation>(e =>
        {
            e.ToTable("outgoing_registration_reservations", t =>
            {
                t.HasCheckConstraint("outgoing_reservation_identity", "number > 0 AND year BETWEEN 1900 AND 9999");
                t.HasTrigger("protect_outgoing_reservation_update"); t.HasTrigger("protect_outgoing_reservation_delete");
            });
            e.HasKey(x => new { x.Year, x.Number });
        });
        model.Entity<MemoAnnualCounter>(e =>
        {
            e.ToTable("memo_annual_counters", t =>
            {
                t.HasCheckConstraint("memo_counter_identity", "year BETWEEN 1900 AND 9999 AND last_number > 0");
                t.HasTrigger("protect_memo_counter_update"); t.HasTrigger("protect_memo_counter_delete");
            });
            e.HasKey(x => x.Year); e.Property(x => x.Year).ValueGeneratedNever();
        });
        model.Entity<MemoRegistrationReservation>(e =>
        {
            e.ToTable("memo_registration_reservations", t =>
            {
                t.HasCheckConstraint("memo_reservation_identity", "number > 0 AND year BETWEEN 1900 AND 9999");
                t.HasTrigger("protect_memo_reservation_update"); t.HasTrigger("protect_memo_reservation_delete");
            });
            e.HasKey(x => new { x.Year, x.Number });
        });
        model.Entity<OrderAnnualCounter>(e =>
        {
            e.ToTable("order_annual_counters", t =>
            {
                t.HasCheckConstraint("order_counter_identity", "year BETWEEN 1900 AND 9999 AND last_number > 0");
                t.HasTrigger("protect_order_counter_update"); t.HasTrigger("protect_order_counter_delete");
            });
            e.HasKey(x => x.Year); e.Property(x => x.Year).ValueGeneratedNever();
        });
        model.Entity<OrderRegistrationReservation>(e =>
        {
            e.ToTable("order_registration_reservations", t =>
            {
                t.HasCheckConstraint("order_reservation_identity", "number > 0 AND year BETWEEN 1900 AND 9999");
                t.HasTrigger("protect_order_reservation_update"); t.HasTrigger("protect_order_reservation_delete");
            });
            e.HasKey(x => new { x.Year, x.Number });
        });
        model.Entity<TripOrderAnnualCounter>(e =>
        {
            e.ToTable("trip_order_annual_counters", t =>
            {
                t.HasCheckConstraint("trip_order_counter_identity", "year BETWEEN 1900 AND 9999 AND last_number > 0");
                t.HasTrigger("protect_trip_order_counter_update"); t.HasTrigger("protect_trip_order_counter_delete");
            });
            e.HasKey(x => x.Year); e.Property(x => x.Year).ValueGeneratedNever();
        });
        model.Entity<TripOrderRegistrationReservation>(e =>
        {
            e.ToTable("trip_order_registration_reservations", t =>
            {
                t.HasCheckConstraint("trip_order_reservation_identity", "number > 0 AND year BETWEEN 1900 AND 9999");
                t.HasTrigger("protect_trip_order_reservation_update"); t.HasTrigger("protect_trip_order_reservation_delete");
            });
            e.HasKey(x => new { x.Year, x.Number });
        });
        model.Entity<Document>(e =>
        {
            e.ToTable("documents", t =>
            {
                t.HasCheckConstraint("registration_identity", "registration_number > 0 AND registration_year BETWEEN 1900 AND 9999 AND registration_year = CAST(strftime('%Y',registration_date) AS INTEGER)");
                t.HasCheckConstraint("document_version", "version > 0");
                t.HasTrigger("immutable_registration");
                t.HasTrigger("reserve_registration_insert");
                t.HasTrigger("reserve_registration_update");
                t.HasTrigger("validate_document_kind_insert");
                t.HasTrigger("validate_document_kind_update");
                t.HasTrigger("reserve_outgoing_insert");
                t.HasTrigger("reserve_outgoing_update");
                t.HasTrigger("reserve_memo_insert"); t.HasTrigger("reserve_memo_update");
                t.HasTrigger("validate_memo_insert"); t.HasTrigger("validate_memo_update");
                t.HasTrigger("reserve_order_insert"); t.HasTrigger("reserve_order_update");
                t.HasTrigger("validate_order_insert"); t.HasTrigger("validate_order_update");
                t.HasTrigger("reserve_trip_order_insert"); t.HasTrigger("reserve_trip_order_update");
                t.HasTrigger("validate_trip_order_insert"); t.HasTrigger("validate_trip_order_update");
            });
            e.HasIndex(x => new { x.IsTripOrder, x.IsOrder, x.IsMemo, x.IsOutgoing, x.RegistrationYear, x.RegistrationNumber }).IsUnique();
            e.Property(x => x.IsTripOrder).HasDefaultValue(false);
            e.Property(x => x.IsOrder).HasDefaultValue(false);
            e.Property(x => x.Developer).HasMaxLength(500).HasDefaultValue("");
            e.HasOne(x => x.DeveloperEmployee).WithMany().HasForeignKey(x => x.DeveloperId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.IsMemo).HasDefaultValue(false);
            e.Property(x => x.MemoType).HasDefaultValue("");
            e.Property(x => x.TransferredTo).HasMaxLength(500).HasDefaultValue("");
            e.Property(x => x.PaymentRecipient).HasMaxLength(2000).HasDefaultValue("");
            e.HasOne(x => x.Author).WithMany().HasForeignKey(x => x.AuthorId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(x => x.TransferredToEmployee).WithMany().HasForeignKey(x => x.TransferredToId).OnDelete(DeleteBehavior.Restrict);
            e.Property(x => x.IsOutgoing).HasDefaultValue(false);
            e.Property(x => x.NomenclatureCode).HasMaxLength(2).HasDefaultValue("");
            e.Property(x => x.Recipient).HasMaxLength(500).HasDefaultValue("");
            e.Property(x => x.Executor).HasMaxLength(200).HasDefaultValue("");
            e.Property(x => x.IncomingNumber).HasMaxLength(100).HasDefaultValue("");
            e.Property(x => x.Sender).HasMaxLength(500).HasDefaultValue("");
            e.Property(x => x.Title).HasMaxLength(500).HasDefaultValue("");
            e.Property(x => x.Content).HasDefaultValue("");
            e.Property(x => x.AllUsers).HasDefaultValue(true);
            e.Property(x => x.Version).HasDefaultValue(1).IsConcurrencyToken();
            e.Property(x => x.IsArchived).HasDefaultValue(false);
            e.Property(x => x.CreatedAt).HasDefaultValueSql(now);
            e.Property(x => x.UpdatedAt).HasDefaultValueSql(now);
        });
        model.Entity<DocumentUser>(e =>
        {
            e.ToTable("document_users");
            e.HasKey(x => new { x.DocumentId, x.UserId });
            e.HasOne(x => x.Document).WithMany(x => x.VisibleUsers).HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.UserId, x.DocumentId });
        });
        model.Entity<DocumentEmployee>(e =>
        {
            e.ToTable("document_employees");
            e.HasKey(x => new { x.DocumentId, x.EmployeeId });
            e.HasOne(x => x.Document).WithMany(x => x.Assignments).HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Employee).WithMany().HasForeignKey(x => x.EmployeeId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.EmployeeId, x.DocumentId });
        });
        model.Entity<DocumentTrip>(e =>
        {
            e.ToTable("document_trips", t =>
            {
                t.HasCheckConstraint("trip_position", "position BETWEEN 0 AND 499");
                t.HasCheckConstraint("trip_dates", "trip_from IS NULL OR trip_to IS NULL OR trip_to >= trip_from");
                t.HasCheckConstraint("trip_person", "(employee_id IS NULL OR full_name='') AND length(full_name)<=200 AND length(city)<=500 AND length(organization)<=500");
                t.HasTrigger("validate_trip_insert"); t.HasTrigger("validate_trip_update");
            });
            e.HasKey(x => new { x.DocumentId, x.Position });
            e.HasOne(x => x.Document).WithMany(x => x.Trips).HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Employee).WithMany().HasForeignKey(x => x.EmployeeId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => new { x.DocumentId, x.EmployeeId }).IsUnique();
            e.Property(x => x.FullName).HasMaxLength(200).HasDefaultValue("");
            e.Property(x => x.City).HasMaxLength(500).HasDefaultValue("");
            e.Property(x => x.Organization).HasMaxLength(500).HasDefaultValue("");
        });
        model.Entity<Attachment>(e =>
        {
            e.Property(a => a.NetworkDeletion).HasColumnName("network_deletion");
            e.ToTable("attachments", t => t.HasCheckConstraint("attachment_size", "size >= 0"));
            e.HasOne(x => x.Document).WithMany(x => x.Attachments).HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
            e.Property(x => x.FileName).HasMaxLength(255);
            e.HasIndex(x => x.StorageKey).IsUnique();
            e.Property(x => x.AddedAt).HasDefaultValueSql(now);
        });
        model.Entity<AuditEntry>(e =>
        {
            e.ToTable("audit", t => { t.HasTrigger("protect_audit_update"); t.HasTrigger("protect_audit_delete"); });
            e.HasIndex(x => new { x.DocumentId, x.Id });
            e.Property(x => x.At).HasDefaultValueSql(now);
            e.Property(x => x.IsOutgoing).HasDefaultValue(false);
            e.Property(x => x.NomenclatureCode).HasDefaultValue("");
            e.Property(x => x.IsMemo).HasDefaultValue(false);
            e.Property(x => x.IsOrder).HasDefaultValue(false);
            e.Property(x => x.IsTripOrder).HasDefaultValue(false);
        });
        model.Entity<FileDeletion>(e => { e.ToTable("file_deletions"); e.HasKey(x => x.StorageKey); e.Property(x => x.QueuedAt).HasDefaultValueSql(now); });
        model.Entity<RegisteredMailSetting>(e =>
        {
            e.ToTable("registered_mail_settings", t => t.HasCheckConstraint("single_mail_setting", "id = 1"));
            e.HasKey(x => x.Id); e.Property(x => x.Id).ValueGeneratedNever();
        });
        model.Entity<RegisteredMailFolder>(e =>
        {
            e.ToTable("registered_mail_folders"); e.HasKey(x => x.DocumentId);
            e.HasOne(x => x.Document).WithOne(x => x.CopyFolder).HasForeignKey<RegisteredMailFolder>(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
            e.HasIndex(x => x.Token).IsUnique();
            e.Property(x => x.NomenclatureCode).HasDefaultValue("");
            e.Property(x => x.IsMemo).HasDefaultValue(false);
            e.Property(x => x.IsOrder).HasDefaultValue(false);
            e.Property(x => x.IsTripOrder).HasDefaultValue(false);
        });
        model.Entity<CustomerOrder>(e =>
        {
            // SQLite trim() defaults to ASCII space; match the whitespace set of .NET Trim() for titles.
            e.ToTable("customer_orders", t => t.HasCheckConstraint("customer_order_fields", $"""
                length(title) BETWEEN 1 AND {CustomerOrderWrite.TitleLimit}
                AND title = trim(title, char(9,10,11,12,13,32,133,160,5760,8192,8193,8194,8195,8196,8197,8198,8199,8200,8201,8202,8232,8233,8239,8287,12288))
                AND length(customer) <= {CustomerOrderWrite.CustomerLimit}
                AND length(number) <= {CustomerOrderWrite.NumberLimit}
                AND length(description) <= {CustomerOrderWrite.DescriptionLimit}
                AND instr(title, char(0)) = 0 AND instr(customer, char(0)) = 0
                AND instr(number, char(0)) = 0 AND instr(description, char(0)) = 0
                AND version > 0
                """));
            e.Property(x => x.Version).IsConcurrencyToken();
        });
        model.Entity<CustomerOrderDocument>(e =>
        {
            e.ToTable("customer_order_documents", t =>
            {
                t.HasTrigger("validate_customer_order_document_insert");
                t.HasTrigger("validate_customer_order_document_update");
            });
            e.HasKey(x => new { x.OrderId, x.DocumentId });
            e.HasOne<CustomerOrder>().WithMany().HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Document).WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<CustomerOrderAttachment>(e =>
        {
            e.ToTable("customer_order_attachments", t =>
            {
                t.HasCheckConstraint("project_attachment_size", "size BETWEEN 0 AND 10737418240");
                t.HasCheckConstraint("project_attachment_hash", "length(hash) = 64 AND hash NOT GLOB '*[^0-9A-F]*'");
                t.HasCheckConstraint("project_attachment_local_identity", "length(local_identity) = 80 AND local_identity NOT GLOB '*[^0-9A-F]*'");
                t.HasCheckConstraint("project_attachment_copy_state", """
                    (copy_state IN (0,4) AND root IS NULL AND directory_identity IS NULL AND copy_identity IS NULL AND stage_name IS NULL)
                    OR
                    (copy_state IN (1,2,3) AND root IS NOT NULL AND directory_identity IS NOT NULL AND copy_identity IS NOT NULL AND stage_name IS NOT NULL)
                    """);
            });
            e.HasOne<CustomerOrder>().WithMany().HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(x => x.StorageKey).IsUnique();
            e.Property(x => x.Revision).IsConcurrencyToken();
        });
        model.Entity<ProjectNetworkFolder>(e =>
        {
            e.ToTable("project_network_folders");
            e.HasKey(x => x.OrderId);
            e.HasOne<CustomerOrder>().WithOne().HasForeignKey<ProjectNetworkFolder>(x => x.OrderId).OnDelete(DeleteBehavior.Cascade);
        });
        model.Entity<ProjectNetworkFile>(e =>
        {
            e.ToTable("project_network_files");
            e.HasKey(x => new { x.OrderId, x.FromDocument, x.FileId });
            e.HasOne<ProjectNetworkFolder>().WithMany().HasForeignKey(x => x.OrderId).OnDelete(DeleteBehavior.Cascade);
        });
    }

    public void AddAudit(AuditActor actor, string action, object data, DocumentDetail? document = null) => Audit.Add(new AuditEntry
    {
        DocumentId = document?.Id, RegistrationYear = document?.Year, RegistrationNumber = document?.Number,
        IsOutgoing = document?.IsOutgoing ?? false, IsMemo = document?.IsMemo ?? false, IsOrder = document?.IsOrder ?? false,
        IsTripOrder = document?.IsTripOrder ?? false, NomenclatureCode = document?.NomenclatureCode ?? "",
        ActorId = actor.Id, Actor = $"{actor.FullName} ({actor.Login})", Action = action,
        Data = JsonSerializer.Serialize(data, AuditJson)
    });
}

public sealed class UtcTicksConverter() : ValueConverter<DateTimeOffset, long>(value => value.UtcTicks, value => new DateTimeOffset(value, TimeSpan.Zero));

// Legacy identity/visibility mappings stay intact so migrations and existing SQLite data remain compatible.
public sealed class User
{
    [Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("login")] public string Login { get; set; } = "";
    [Column("full_name")] public string FullName { get; set; } = "";
    [Column("password_hash")] public string PasswordHash { get; set; } = "";
    [Column("is_admin")] public bool IsAdmin { get; set; }
    [Column("is_active")] public bool IsActive { get; set; } = true;
    [Column("is_local_test")] public bool IsLocalTest { get; set; }
    [Column("failed_attempts")] public int FailedAttempts { get; set; }
    [Column("locked_until")] public DateTimeOffset? LockedUntil { get; set; }
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}

public sealed class Session
{
    [Column("token_hash")] public string TokenHash { get; set; } = "";
    [Column("user_id")] public Guid UserId { get; set; }
    [Column("expires_at")] public DateTimeOffset ExpiresAt { get; set; }
    public User User { get; set; } = null!;
}

public sealed class Employee
{
    [Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("full_name")] public string FullName { get; set; } = "";
    [Column("is_active")] public bool IsActive { get; set; } = true;
    public EmployeeInfo Info() => new(Id, FullName, IsActive);
}

public sealed class AnnualCounter
{
    [Column("year")] public int Year { get; set; }
    [Column("last_number")] public long LastNumber { get; set; }
    [Column("reserved_through")] public long ReservedThrough { get; set; }
}

public sealed class RegistrationReservation
{
    [Column("year")] public int Year { get; set; }
    [Column("number")] public long Number { get; set; }
}

public sealed class Document
{
    [Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("is_trip_order")] public bool IsTripOrder { get; set; }
    [Column("is_order")] public bool IsOrder { get; set; }
    [Column("developer_id")] public Guid? DeveloperId { get; set; }
    [Column("developer")] public string Developer { get; set; } = "";
    public Employee? DeveloperEmployee { get; set; }
    [Column("is_memo")] public bool IsMemo { get; set; }
    [Column("memo_type")] public string MemoType { get; set; } = "";
    [Column("author_id")] public Guid? AuthorId { get; set; }
    [Column("transferred_to_id")] public Guid? TransferredToId { get; set; }
    [Column("transferred_to")] public string TransferredTo { get; set; } = "";
    [Column("payment_recipient")] public string PaymentRecipient { get; set; } = "";
    [Column("amount_kopecks")] public long? AmountKopecks { get; set; }
    public Employee? Author { get; set; }
    public Employee? TransferredToEmployee { get; set; }
    [Column("is_outgoing")] public bool IsOutgoing { get; set; }
    [Column("nomenclature_code")] public string NomenclatureCode { get; set; } = "";
    [Column("recipient")] public string Recipient { get; set; } = "";
    [Column("executor")] public string Executor { get; set; } = "";
    [Column("registration_year")] public int RegistrationYear { get; set; }
    [Column("registration_number")] public long RegistrationNumber { get; set; }
    [Column("registration_date")] public DateOnly RegistrationDate { get; set; }
    [Column("incoming_date")] public DateOnly? IncomingDate { get; set; }
    [Column("incoming_number")] public string IncomingNumber { get; set; } = "";
    [Column("sender")] public string Sender { get; set; } = "";
    [Column("title")] public string Title { get; set; } = "";
    [Column("content")] public string Content { get; set; } = "";
    [Column("all_users")] public bool AllUsers { get; set; } = true;
    [Column("is_archived")] public bool IsArchived { get; set; }
    [Column("version")] public int Version { get; set; } = 1;
    [Column("created_at")] public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
    [Column("updated_at")] public DateTimeOffset UpdatedAt { get; set; } = DateTimeOffset.UtcNow;
    public List<DocumentUser> VisibleUsers { get; set; } = [];
    public List<DocumentEmployee> Assignments { get; set; } = [];
    public List<DocumentTrip> Trips { get; set; } = [];
    public List<Attachment> Attachments { get; set; } = [];
    public RegisteredMailFolder? CopyFolder { get; set; }
}

internal sealed class CustomerOrder
{
    [Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("version")] public int Version { get; set; } = 1;
    [Column("title")] public string Title { get; set; } = "";
    [Column("customer")] public string Customer { get; set; } = "";
    [Column("number")] public string Number { get; set; } = "";
    [Column("description")] public string Description { get; set; } = "";
    public CustomerOrderInfo Info() => new(Id, Version, Title, Customer, Number, Description);
}

internal sealed class CustomerOrderDocument
{
    [Column("order_id")] public Guid OrderId { get; set; }
    [Column("document_id")] public Guid DocumentId { get; set; }
    public Document Document { get; set; } = null!;
}

internal sealed class CustomerOrderAttachment
{
    [Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("order_id")] public Guid OrderId { get; set; }
    [Column("file_name")] public string FileName { get; set; } = "";
    [Column("storage_key")] public string StorageKey { get; set; } = "";
    [Column("size")] public long Size { get; set; }
    [Column("hash")] public string Hash { get; set; } = "";
    [Column("local_identity")] public string LocalIdentity { get; set; } = "";
    [Column("revision")] public Guid Revision { get; set; } = Guid.NewGuid();
    [Column("root")] public string? Root { get; set; }
    [Column("directory_identity")] public string? DirectoryIdentity { get; set; }
    [Column("stage_name")] public string? StageName { get; set; }
    [Column("copy_identity")] public string? CopyIdentity { get; set; }
    [Column("copy_state")] public ProjectAttachmentState State { get; set; }
    [Column("copy_error")] public string? CopyError { get; set; }
    [Column("file_date")] public DateOnly? FileDate { get; set; }
    public string CopyName
    {
        get
        {
            var extension = Path.GetExtension(FileName);
            return Id.ToString("N") + (extension.Length <= 223 ? extension : "");
        }
    }

    public CustomerOrderAttachmentInfo Info() => new(Id, FileName, Size, Root, State, CopyError, CopyName, Revision) { FileDate = FileDate };
}

public sealed class DocumentUser
{
    [Column("document_id")] public Guid DocumentId { get; set; }
    [Column("user_id")] public Guid UserId { get; set; }
    public Document Document { get; set; } = null!;
}

public sealed class DocumentEmployee
{
    [Column("document_id")] public Guid DocumentId { get; set; }
    [Column("employee_id")] public Guid EmployeeId { get; set; }
    [Column("transfer_date")] public DateOnly? TransferDate { get; set; }
    public Document Document { get; set; } = null!;
    public Employee Employee { get; set; } = null!;
}

public sealed class DocumentTrip
{
    [Column("document_id")] public Guid DocumentId { get; set; }
    [Column("position")] public int Position { get; set; }
    [Column("employee_id")] public Guid? EmployeeId { get; set; }
    [Column("full_name")] public string FullName { get; set; } = "";
    [Column("trip_from")] public DateOnly? From { get; set; }
    [Column("trip_to")] public DateOnly? To { get; set; }
    [Column("city")] public string City { get; set; } = "";
    [Column("organization")] public string Organization { get; set; } = "";
    public Document Document { get; set; } = null!;
    public Employee? Employee { get; set; }
}

public sealed class Attachment
{
    [Column("id")] public Guid Id { get; set; } = Guid.NewGuid();
    [Column("document_id")] public Guid DocumentId { get; set; }
    [Column("file_name")] public string FileName { get; set; } = "";
    [Column("storage_key")] public string StorageKey { get; set; } = "";
    [Column("size")] public long Size { get; set; }
    [Column("added_at")] public DateTimeOffset AddedAt { get; set; } = DateTimeOffset.UtcNow;
    [Column("copy_name")] public string? CopyName { get; set; }
    [Column("copy_hash")] public string? CopyHash { get; set; }
    [Column("copied_at")] public DateTimeOffset? CopiedAt { get; set; }
    [Column("copy_error")] public string? CopyError { get; set; }
    [Column("network_identity")] public string? NetworkIdentity { get; set; }
    [Column("network_deletion")] internal NetworkDeletionState NetworkDeletion { get; set; }
    public Document Document { get; set; } = null!;
}

public sealed class AuditEntry
{
    [Column("id")] public long Id { get; set; }
    [Column("is_trip_order")] public bool IsTripOrder { get; set; }
    [Column("is_order")] public bool IsOrder { get; set; }
    [Column("is_memo")] public bool IsMemo { get; set; }
    [Column("is_outgoing")] public bool IsOutgoing { get; set; }
    [Column("nomenclature_code")] public string NomenclatureCode { get; set; } = "";
    [Column("document_id")] public Guid? DocumentId { get; set; }
    [Column("registration_year")] public int? RegistrationYear { get; set; }
    [Column("registration_number")] public long? RegistrationNumber { get; set; }
    [Column("at")] public DateTimeOffset At { get; set; } = DateTimeOffset.UtcNow;
    [Column("actor_id")] public Guid ActorId { get; set; }
    [Column("actor")] public string Actor { get; set; } = "";
    [Column("action")] public string Action { get; set; } = "";
    [Column("data")] public string Data { get; set; } = "";
}

public sealed class FileDeletion
{
    [Column("storage_key")] public string StorageKey { get; set; } = "";
    [Column("local_identity")] public string? LocalIdentity { get; set; }
    [Column("local_hash")] public string? LocalHash { get; set; }
    [Column("local_size")] public long? LocalSize { get; set; }
    [Column("queued_at")] public DateTimeOffset QueuedAt { get; set; } = DateTimeOffset.UtcNow;
    [Column("last_error")] public string? LastError { get; set; }
}

public sealed class RegisteredMailSetting
{
    [Column("id")] public int Id { get; set; } = 1;
    [Column("root")] public string Root { get; set; } = "";
}

public sealed class RegisteredMailFolder
{
    [Column("document_id")] public Guid DocumentId { get; set; }
    [Column("is_trip_order")] public bool IsTripOrder { get; set; }
    [Column("is_order")] public bool IsOrder { get; set; }
    [Column("is_memo")] public bool IsMemo { get; set; }
    [Column("nomenclature_code")] public string NomenclatureCode { get; set; } = "";
    [Column("owner_code")] public string? OwnerCode { get; set; }
    [Column("move_code")] public string? MoveCode { get; set; }
    [Column("sibling_source_root")] public string? SiblingSourceRoot { get; set; }
    [Column("root")] public string Root { get; set; } = "";
    [Column("registration_year")] public int Year { get; set; }
    [Column("registration_number")] public long Number { get; set; }
    [Column("token")] public string Token { get; set; } = Guid.NewGuid().ToString("N");
    [Column("resolved_root")] public string? ResolvedRoot { get; set; }
    [Column("folder_ready")] public bool FolderReady { get; set; }
    [Column("last_error")] public string? LastError { get; set; }
    [Column("last_attempt_at")] public DateTimeOffset? LastAttemptAt { get; set; }
    // The original marker is immutable, including after a registration correction and directory rename.
    [Column("owner_year")] public int? OwnerYear { get; set; }
    [Column("owner_number")] public long? OwnerNumber { get; set; }
    [Column("move_year")] public int? MoveYear { get; set; }
    [Column("move_number")] public long? MoveNumber { get; set; }
    [Column("move_directory_id")] public string? MoveDirectoryId { get; set; }
    [Column("move_error")] public string? MoveError { get; set; }
    [Column("move_attempt_at")] public DateTimeOffset? MoveAttemptAt { get; set; }
    public Document Document { get; set; } = null!;
    [NotMapped] public string Path => PathFor(Year, Number);
    public string PathFor(int year, long number, string? code = null) => System.IO.Path.Combine(Root, year.ToString(System.Globalization.CultureInfo.InvariantCulture), Registration.Folder(code ?? NomenclatureCode, number, IsTripOrder));
}

public sealed class OutgoingAnnualCounter
{
    [Column("year")] public int Year { get; set; }
    [Column("last_number")] public long LastNumber { get; set; }
}

public sealed class OutgoingRegistrationReservation
{
    [Column("year")] public int Year { get; set; }
    [Column("number")] public long Number { get; set; }
}

public sealed class MemoAnnualCounter
{
    [Column("year")] public int Year { get; set; }
    [Column("last_number")] public long LastNumber { get; set; }
}

public sealed class MemoRegistrationReservation
{
    [Column("year")] public int Year { get; set; }
    [Column("number")] public long Number { get; set; }
}

public sealed class OrderAnnualCounter
{
    [Column("year")] public int Year { get; set; }
    [Column("last_number")] public long LastNumber { get; set; }
}

public sealed class OrderRegistrationReservation
{
    [Column("year")] public int Year { get; set; }
    [Column("number")] public long Number { get; set; }
}

public sealed class TripOrderAnnualCounter
{
    [Column("year")] public int Year { get; set; }
    [Column("last_number")] public long LastNumber { get; set; }
}

public sealed class TripOrderRegistrationReservation
{
    [Column("year")] public int Year { get; set; }
    [Column("number")] public long Number { get; set; }
}
