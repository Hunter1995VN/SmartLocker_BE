using Microsoft.EntityFrameworkCore;
using Domain.Entities;
using Domain.Enums;
using Application.Interfaces;

namespace Infrastructure.Persistence;

/// <summary>
/// DbContext chính của SmartLocker - ánh xạ với database db65218 trên SQL Server.
/// </summary>
public class SmartLockerDbContext : DbContext, ISmartLockerDbContext
{
    public SmartLockerDbContext(DbContextOptions<SmartLockerDbContext> options) : base(options) { }

    public DbSet<PickupDelegation> PickupDelegations => Set<PickupDelegation>();
    public DbSet<WalkInSession> WalkInSessions => Set<WalkInSession>();
    public DbSet<LostItemReport> LostItemReports => Set<LostItemReport>();
    public DbSet<Notification> Notifications => Set<Notification>();
    public DbSet<StationReview> StationReviews => Set<StationReview>();
    public DbSet<StationReviewReport> StationReviewReports => Set<StationReviewReport>();
    public DbSet<User> Users => Set<User>();
    public DbSet<OtpCode> OtpCodes => Set<OtpCode>();
    public DbSet<Station> Stations => Set<Station>();
    public DbSet<Locker> Lockers => Set<Locker>();
    public DbSet<PricingPolicy> PricingPolicies => Set<PricingPolicy>();
    public DbSet<Booking> Bookings => Set<Booking>();
    public DbSet<Payment> Payments => Set<Payment>();
    public DbSet<BookingExtension> BookingExtensions => Set<BookingExtension>();
    public DbSet<AccessCredential> AccessCredentials => Set<AccessCredential>();
    public DbSet<IoTDevice> IoTDevices => Set<IoTDevice>();
    public DbSet<WifiAccessPoint> WifiAccessPoints => Set<WifiAccessPoint>();
    public DbSet<SecurityIncident> SecurityIncidents => Set<SecurityIncident>();
    public DbSet<MaintenanceTicket> MaintenanceTickets => Set<MaintenanceTicket>();
    public DbSet<AbandonedPropertyRecord> AbandonedPropertyRecords => Set<AbandonedPropertyRecord>();
    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();
    public DbSet<Voucher> Vouchers => Set<Voucher>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        base.OnModelCreating(modelBuilder);
        modelBuilder.ApplyConfiguration(new Infrastructure.Data.Configurations.PickupDelegationConfiguration());
        modelBuilder.ApplyConfiguration(new Infrastructure.Data.Configurations.WalkInSessionConfiguration());
        modelBuilder.ApplyConfiguration(new Infrastructure.Data.Configurations.StationReviewConfiguration());
        modelBuilder.ApplyConfiguration(new Infrastructure.Data.Configurations.StationReviewReportConfiguration());
        modelBuilder.ApplyConfiguration(new Infrastructure.Data.Configurations.LostItemReportConfiguration());
        modelBuilder.ApplyConfiguration(new Infrastructure.Data.Configurations.NotificationConfiguration());
        modelBuilder.ApplyConfiguration(new Infrastructure.Data.Configurations.WifiAccessPointConfiguration());

        // === Ánh xạ bảng Users ===
        modelBuilder.Entity<User>(entity =>
        {
            entity.ToTable("Users", t => t.HasTrigger("trg_Users_UpdatedAt"));
            entity.HasKey(u => u.Id);
            entity.Property(u => u.Id).HasDefaultValueSql("newsequentialid()");

            entity.Property(u => u.FullName).IsRequired().HasMaxLength(100);
            entity.Property(u => u.Email).IsRequired().HasMaxLength(255);
            entity.Property(u => u.Phone).IsRequired().HasMaxLength(20);
            entity.Property(u => u.PasswordHash).IsRequired().HasMaxLength(255);

            entity.Property(u => u.Role)
                .IsRequired()
                .HasMaxLength(20)
                .HasConversion(v => v.ToString(), v => Enum.Parse<UserRole>(v, true))
                .HasDefaultValue(UserRole.TRAVELER);

            entity.Property(u => u.Status)
                .IsRequired()
                .HasMaxLength(30)
                .HasConversion(v => v.ToString(), v => Enum.Parse<UserStatus>(v, true))
                .HasDefaultValue(UserStatus.PENDING_VERIFICATION);

            entity.Property(u => u.OverdueDebt).HasColumnType("decimal(12,2)").HasDefaultValue(0m);
            entity.Property(u => u.GoogleId).HasMaxLength(128);
            entity.Property(u => u.AvatarUrl).HasMaxLength(512);
            entity.Property(u => u.CreatedAt).HasDefaultValueSql("getutcdate()");
            entity.Property(u => u.UpdatedAt).HasDefaultValueSql("getutcdate()");

            entity.HasIndex(u => u.Email).IsUnique();
        });

        // === Ánh xạ bảng OtpCodes ===
        modelBuilder.Entity<OtpCode>(entity =>
        {
            entity.ToTable("OtpCodes", t => t.HasTrigger("trg_OtpCodes_UpdatedAt"));
            entity.HasKey(o => o.Id);
            entity.Property(o => o.Id).HasDefaultValueSql("newsequentialid()");
            entity.Property(o => o.Recipient).IsRequired().HasMaxLength(255);
            entity.Property(o => o.CodeHash).IsRequired().HasMaxLength(255);
            entity.Property(o => o.Purpose).IsRequired().HasMaxLength(20);
        });

        // === Ánh xạ bảng Stations ===
        modelBuilder.Entity<Station>(entity =>
        {
            entity.ToTable("Stations", t => t.HasTrigger("trg_Stations_UpdatedAt"));
            entity.HasKey(s => s.Id);
            entity.Property(s => s.Id).HasDefaultValueSql("newsequentialid()");
            entity.Property(s => s.Name).IsRequired().HasMaxLength(150);
            entity.Property(s => s.Address).IsRequired().HasMaxLength(255);
            entity.Property(s => s.Latitude).HasColumnType("decimal(10,8)");
            entity.Property(s => s.Longitude).HasColumnType("decimal(11,8)");
            entity.Property(s => s.IsMobile).HasDefaultValue(false);
            entity.Property(s => s.Status)
                .HasConversion(v => v.ToString(), v => Enum.Parse<StationStatus>(v, true));
        });

        // === Ánh xạ bảng Lockers ===
        modelBuilder.Entity<Locker>(entity =>
        {
            entity.ToTable("Lockers", t => t.HasTrigger("trg_Lockers_UpdatedAt"));
            entity.HasKey(l => l.Id);
            entity.Property(l => l.Id).HasDefaultValueSql("newsequentialid()");
            entity.Property(l => l.LockerCode).IsRequired().HasMaxLength(50);
            entity.Property(l => l.Size).HasConversion(v => v.ToString(), v => Enum.Parse<LockerSize>(v, true));
            entity.Property(l => l.BusinessStatus).HasConversion(v => v.ToString(), v => Enum.Parse<LockerBusinessStatus>(v, true));
            entity.Property(l => l.HealthStatus).HasConversion(v => v.ToString(), v => Enum.Parse<LockerHealthStatus>(v, true));

            entity.HasOne(l => l.Station)
                .WithMany(s => s.Lockers)
                .HasForeignKey(l => l.StationId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // === Ánh xạ bảng PricingPolicies ===
        modelBuilder.Entity<PricingPolicy>(entity =>
        {
            entity.ToTable("PricingPolicies");
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Id).HasDefaultValueSql("newsequentialid()");
            entity.Property(p => p.PricePerBlock).HasColumnType("decimal(12,2)");
            entity.Property(p => p.OverdueFeePerHour).HasColumnType("decimal(12,2)");
            entity.Property(p => p.Size).HasConversion(v => v.ToString(), v => Enum.Parse<LockerSize>(v, true));
        });

        // === Ánh xạ bảng Bookings ===
        modelBuilder.Entity<Booking>(entity =>
        {
            entity.ToTable("Bookings", t => t.HasTrigger("trg_Bookings_UpdatedAt"));
            entity.HasKey(b => b.Id);
            entity.Property(b => b.Id).HasDefaultValueSql("newsequentialid()");
            entity.Property(b => b.BookingCode).IsRequired().HasMaxLength(50);
            entity.Property(b => b.BaseAmount).HasColumnType("decimal(12,2)");
            entity.Property(b => b.Size).HasConversion(v => v.ToString(), v => Enum.Parse<LockerSize>(v, true));
            entity.Property(b => b.Status).HasConversion(v => v.ToString(), v => Enum.Parse<BookingStatus>(v, true));
        });

        // === Ánh xạ bảng Payments ===
        modelBuilder.Entity<Payment>(entity =>
        {
            entity.ToTable("Payments", t => t.HasTrigger("trg_Payments_UpdatedAt"));
            entity.HasKey(p => p.Id);
            entity.Property(p => p.Id).HasDefaultValueSql("newsequentialid()");
            entity.Property(p => p.Amount).HasColumnType("decimal(12,2)");
            entity.Property(p => p.Kind).HasConversion(v => v.ToString(), v => Enum.Parse<PaymentKind>(v, true));
            entity.Property(p => p.Status).HasConversion(v => v.ToString(), v => Enum.Parse<PaymentStatus>(v, true));
        });

        // === Ánh xạ bảng IoTDevices ===
        modelBuilder.Entity<IoTDevice>(entity =>
        {
            entity.ToTable("IoTDevices", t => t.HasTrigger("trg_IoTDevices_UpdatedAt"));
            entity.HasKey(d => d.Id);
            entity.Property(d => d.Id).HasDefaultValueSql("newsequentialid()");
            entity.Property(d => d.DeviceCode).IsRequired().HasMaxLength(50);
            entity.Property(d => d.ConnectivityStatus).HasMaxLength(10);
            entity.Property(d => d.LastBssid).HasMaxLength(17);
            entity.Property(d => d.LastSsid).HasMaxLength(64);
            entity.Property(d => d.LocationName).HasMaxLength(200);
            entity.Property(d => d.LocationLatitude).HasPrecision(9, 6);
            entity.Property(d => d.LocationLongitude).HasPrecision(9, 6);
            entity.Property(d => d.LocationSource).HasMaxLength(10);

            entity.HasOne(d => d.Station)
                .WithMany()
                .HasForeignKey(d => d.StationId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        // === Ánh xạ bảng SecurityIncidents ===
        modelBuilder.Entity<SecurityIncident>(entity =>
        {
            entity.ToTable("SecurityIncidents", t => t.HasTrigger("trg_SecurityIncidents_UpdatedAt"));
            entity.HasKey(i => i.Id);
            entity.Property(i => i.Id).HasDefaultValueSql("newsequentialid()");
            entity.Property(i => i.IncidentCode).IsRequired().HasMaxLength(50);
            entity.Property(i => i.Type).HasConversion(v => v.ToString(), v => Enum.Parse<IncidentType>(v, true));
            entity.Property(i => i.Status).HasConversion(v => v.ToString(), v => Enum.Parse<IncidentStatus>(v, true));

            entity.HasOne(i => i.ReportedByUser)
                .WithMany()
                .HasForeignKey(i => i.ReportedByUserId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(i => i.ResolvedByUser)
                .WithMany()
                .HasForeignKey(i => i.ResolvedByUserId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // === Ánh xạ bảng MaintenanceTickets ===
        modelBuilder.Entity<MaintenanceTicket>(entity =>
        {
            entity.ToTable("MaintenanceTickets", t => t.HasTrigger("trg_MaintenanceTickets_UpdatedAt"));
            entity.HasKey(m => m.Id);
            entity.Property(m => m.Id).HasDefaultValueSql("newsequentialid()");
            entity.Property(m => m.TicketCode).IsRequired().HasMaxLength(50);
            entity.Property(m => m.Status).HasConversion(v => v.ToString(), v => Enum.Parse<MaintenanceStatus>(v, true));

            entity.HasOne(m => m.ReportedByUser)
                .WithMany()
                .HasForeignKey(m => m.ReportedByUserId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(m => m.AssignedStaff)
                .WithMany()
                .HasForeignKey(m => m.AssignedStaffId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // === Ánh xạ bảng AbandonedPropertyRecords ===
        modelBuilder.Entity<AbandonedPropertyRecord>(entity =>
        {
            entity.ToTable("AbandonedPropertyRecords", t => t.HasTrigger("trg_AbandonedProperty_UpdatedAt"));
            entity.HasKey(a => a.Id);
            entity.Property(a => a.Id).HasDefaultValueSql("newsequentialid()");
            entity.Property(a => a.RecordCode).IsRequired().HasMaxLength(50);
            entity.Property(a => a.Status).HasConversion(v => v.ToString(), v => Enum.Parse<AbandonedPropertyStatus>(v, true));

            entity.HasOne(a => a.StaffWitness)
                .WithMany()
                .HasForeignKey(a => a.StaffWitnessId)
                .OnDelete(DeleteBehavior.Restrict);

            entity.HasOne(a => a.AdminApproval)
                .WithMany()
                .HasForeignKey(a => a.AdminApprovalId)
                .OnDelete(DeleteBehavior.Restrict);
        });

        // === Ánh xạ bảng AuditLogs ===
        modelBuilder.Entity<AuditLog>(entity =>
        {
            entity.ToTable("AuditLogs");
            entity.HasKey(l => l.Id);
            entity.Property(l => l.Id).ValueGeneratedOnAdd();
            entity.Property(l => l.Action).IsRequired().HasMaxLength(100);
            entity.Property(l => l.TargetEntity).IsRequired().HasMaxLength(100);
        });

        // === Ánh xạ bảng Vouchers (UC-T18) ===
        modelBuilder.Entity<Voucher>(entity =>
        {
            entity.ToTable("Vouchers", tb => tb.UseSqlOutputClause(false));
            entity.HasKey(v => v.Id);
            entity.Property(v => v.Id).ValueGeneratedNever();
            entity.Property(v => v.Code).IsRequired().HasMaxLength(40);
            entity.HasIndex(v => v.Code).IsUnique();
            entity.Property(v => v.Title).IsRequired().HasMaxLength(150);
            entity.Property(v => v.Description).HasMaxLength(350);
            entity.Property(v => v.DiscountType).IsRequired().HasMaxLength(20).HasDefaultValue("PERCENTAGE");
            entity.Property(v => v.DiscountValue).HasColumnType("decimal(12,2)");
            entity.Property(v => v.MaxDiscountAmount).HasColumnType("decimal(12,2)");
            entity.Property(v => v.MinOrderAmount).HasColumnType("decimal(12,2)").HasDefaultValue(0m);
        });
    }
}
