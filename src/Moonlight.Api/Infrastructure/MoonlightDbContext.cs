using Microsoft.EntityFrameworkCore;

using Moonlight.Api.Console.Domain;
using Moonlight.Api.Domain;

namespace Moonlight.Api.Infrastructure;

public class MoonlightDbContext(DbContextOptions<MoonlightDbContext> options, ClinicScope? clinicScope = null, TimeProvider? clock = null) : DbContext(options)
{
    // The clinic every query filter reads (see ClinicScope). A context built without a scope filters nothing.
    private Guid? ScopeClinicId => clinicScope?.ClinicId;

    public DbSet<User> Users => Set<User>();

    public DbSet<Clinic> Clinics => Set<Clinic>();

    public DbSet<Governorate> Governorates => Set<Governorate>();

    public DbSet<City> Cities => Set<City>();

    public DbSet<ClinicStaff> ClinicStaff => Set<ClinicStaff>();

    public DbSet<Membership> Memberships => Set<Membership>();

    public DbSet<Specialty> Specialties => Set<Specialty>();

    public DbSet<Doctor> Doctors => Set<Doctor>();

    public DbSet<Service> Services => Set<Service>();

    public DbSet<Slot> Slots => Set<Slot>();

    public DbSet<Appointment> Appointments => Set<Appointment>();

    public DbSet<PatientClinicBlock> PatientClinicBlocks => Set<PatientClinicBlock>();
    public DbSet<ClinicPatient> ClinicPatients => Set<ClinicPatient>();

    public DbSet<ClinicReport> ClinicReports => Set<ClinicReport>();
    public DbSet<DoctorVerificationRequest> DoctorVerificationRequests => Set<DoctorVerificationRequest>();

    public DbSet<ClinicProcedure> ClinicProcedures => Set<ClinicProcedure>();

    public DbSet<TreatmentPlan> TreatmentPlans => Set<TreatmentPlan>();

    public DbSet<TreatmentPlanStage> TreatmentPlanStages => Set<TreatmentPlanStage>();

    public DbSet<TreatmentPlanItem> TreatmentPlanItems => Set<TreatmentPlanItem>();

    public DbSet<TreatmentPlanInstallment> TreatmentPlanInstallments => Set<TreatmentPlanInstallment>();

    public DbSet<TreatmentPlanPayment> TreatmentPlanPayments => Set<TreatmentPlanPayment>();

    public DbSet<AppointmentStatusCorrection> AppointmentStatusCorrections => Set<AppointmentStatusCorrection>();

    public DbSet<PaymentRefund> PaymentRefunds => Set<PaymentRefund>();

    public DbSet<MedicalRecordAccess> MedicalRecordAccesses => Set<MedicalRecordAccess>();

    public DbSet<OtpCode> OtpCodes => Set<OtpCode>();

    public DbSet<ConsoleRecoveryCode> ConsoleRecoveryCodes => Set<ConsoleRecoveryCode>();

    public DbSet<ClinicSubscription> ClinicSubscriptions => Set<ClinicSubscription>();

    public DbSet<ClinicSubscriptionPayment> ClinicSubscriptionPayments => Set<ClinicSubscriptionPayment>();

    public DbSet<ConsoleAuditEntry> ConsoleAuditEntries => Set<ConsoleAuditEntry>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<ClinicSignupRequest> ClinicSignupRequests => Set<ClinicSignupRequest>();

    public DbSet<DeviceToken> DeviceTokens => Set<DeviceToken>();


    public DbSet<ClinicFeatureOverride> ClinicFeatureOverrides => Set<ClinicFeatureOverride>();

    public DbSet<ClinicHoliday> ClinicHolidays => Set<ClinicHoliday>();

    public DbSet<DoctorLeave> DoctorLeaves => Set<DoctorLeave>();

    public DbSet<DoctorCalendarConnection> DoctorCalendarConnections => Set<DoctorCalendarConnection>();

    public DbSet<DoctorCalendarOutbox> DoctorCalendarOutbox => Set<DoctorCalendarOutbox>();

    /// <summary>
    /// A booking, a move or a cancellation queues its calendar write here, in the same save as the appointment itself,
    /// so Google is never called while a patient waits and a broken calendar can never fail a booking. Nothing is queued
    /// when the doctor has no live connection, and a row that has not gone out yet is reused, so a visit moved twice in
    /// a minute is one write rather than three.
    /// </summary>
    public override async Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
    {
        // The rows are built before the save below, not after it: one save means the booking and its calendar write
        // commit together, so a failure here can never leave a committed booking behind a 500 answer.
        var pending = CollectCalendarWrites();
        if (pending.Count > 0)
        {
            await QueueCalendarWritesAsync(pending, cancellationToken);
        }

        return await base.SaveChangesAsync(cancellationToken);
    }

    private sealed record PendingCalendarWrite(Guid AppointmentId, Guid SlotId, DoctorCalendarEventKind Kind);

    // Read before the save, because afterwards every entry is Unchanged and the move or the cancellation is invisible.
    private List<PendingCalendarWrite> CollectCalendarWrites()
    {
        var writes = new List<PendingCalendarWrite>();
        foreach (var entry in ChangeTracker.Entries<Appointment>())
        {
            if (entry.State == EntityState.Added)
            {
                writes.Add(new PendingCalendarWrite(entry.Entity.Id, entry.Entity.SlotId, DoctorCalendarEventKind.Upsert));
            }
            else if (entry.State == EntityState.Modified)
            {
                // The status has to have changed in this save, not merely be Cancelled: a later edit of a cancelled
                // visit (a note, a refund flag) must not queue a second Delete.
                var cancelled = entry.Property(a => a.Status).IsModified && entry.Entity.Status == AppointmentStatus.Cancelled;
                var moved = entry.Property(a => a.SlotId).IsModified;
                if (cancelled || moved)
                {
                    writes.Add(new PendingCalendarWrite(
                        entry.Entity.Id,
                        entry.Entity.SlotId,
                        cancelled ? DoctorCalendarEventKind.Delete : DoctorCalendarEventKind.Upsert));
                }
            }
        }

        return writes;
    }

    // Adds the rows to this context; the caller's single save writes them with the appointment. The doctor comes from the
    // slot, which is where an appointment keeps it, and an appointment added in this same save has no row to read yet.
    private async Task QueueCalendarWritesAsync(List<PendingCalendarWrite> pending, CancellationToken ct)
    {
        var slotIds = pending.Select(p => p.SlotId).Distinct().ToList();
        var slots = await Slots.AsNoTracking()
            .Where(s => slotIds.Contains(s.Id))
            .Select(s => new { s.Id, s.ClinicId, s.DoctorId })
            .ToListAsync(ct);
        var now = clock?.GetUtcNow().UtcDateTime ?? DateTime.UtcNow;
        foreach (var write in pending)
        {
            var slot = slots.FirstOrDefault(s => s.Id == write.SlotId);
            if (slot is null)
            {
                continue;
            }

            var connected = await DoctorCalendarConnections
                .AnyAsync(c => c.ClinicId == slot.ClinicId && c.DoctorId == slot.DoctorId && c.SyncEnabled, ct);
            if (!connected)
            {
                continue;
            }

            var row = await DoctorCalendarOutbox
                .FirstOrDefaultAsync(r => r.AppointmentId == write.AppointmentId && r.SentAt == null, ct);
            if (row is null)
            {
                // A move or a cancellation follows an earlier write that already made the event: the new row carries
                // that event's id, so a move patches the event that is there and a cancellation deletes it, instead of
                // the visit becoming a second event that nobody removes.
                var eventId = await DoctorCalendarOutbox
                    .Where(r => r.AppointmentId == write.AppointmentId && r.EventId != null)
                    .OrderByDescending(r => r.CreatedAt)
                    .Select(r => r.EventId)
                    .FirstOrDefaultAsync(ct);
                row = new DoctorCalendarOutbox
                {
                    ClinicId = slot.ClinicId,
                    DoctorId = slot.DoctorId,
                    AppointmentId = write.AppointmentId,
                    EventId = eventId,
                    CreatedAt = now,
                };
                DoctorCalendarOutbox.Add(row);
            }

            row.Kind = write.Kind;
            row.Attempts = 0;
            row.NextAttemptAt = now;
            row.LastError = null;
        }
    }

    public DbSet<StaffMember> StaffMembers => Set<StaffMember>();

    public DbSet<WorkSchedule> WorkSchedules => Set<WorkSchedule>();

    public DbSet<AttendanceEntry> AttendanceEntries => Set<AttendanceEntry>();

    public DbSet<StaffSalaryHistory> StaffSalaryHistories => Set<StaffSalaryHistory>();

    public DbSet<StaffAdvance> StaffAdvances => Set<StaffAdvance>();

    public DbSet<StaffAdvanceRepayment> StaffAdvanceRepayments => Set<StaffAdvanceRepayment>();

    public DbSet<Payslip> Payslips => Set<Payslip>();

    public DbSet<PayslipLine> PayslipLines => Set<PayslipLine>();

    public DbSet<ClinicAuditEntry> ClinicAuditLog => Set<ClinicAuditEntry>();

    public DbSet<ClinicRolePermission> ClinicRolePermissions => Set<ClinicRolePermission>();

    public DbSet<MembershipPermission> MembershipPermissions => Set<MembershipPermission>();

    public DbSet<ClinicExpenseCategory> ClinicExpenseCategories => Set<ClinicExpenseCategory>();

    public DbSet<ClinicExpense> ClinicExpenses => Set<ClinicExpense>();

    public DbSet<WorkingHoursTemplate> WorkingHoursTemplates => Set<WorkingHoursTemplate>();

    public DbSet<WaitingListEntry> WaitingListEntries => Set<WaitingListEntry>();

    public DbSet<InventoryItem> InventoryItems => Set<InventoryItem>();

    public DbSet<InventoryMovement> InventoryMovements => Set<InventoryMovement>();
    public DbSet<LabOrder> LabOrders => Set<LabOrder>();

    public DbSet<FamilyMember> FamilyMembers => Set<FamilyMember>();

    public DbSet<FavoriteDoctor> FavoriteDoctors => Set<FavoriteDoctor>();

    public DbSet<OutboundMessage> OutboundMessages => Set<OutboundMessage>();

    public DbSet<Payment> Payments => Set<Payment>();

    public DbSet<PaymentAllocation> PaymentAllocations => Set<PaymentAllocation>();

    public DbSet<InsuranceProvider> InsuranceProviders => Set<InsuranceProvider>();

    public DbSet<DoctorInsuranceProvider> DoctorInsuranceProviders => Set<DoctorInsuranceProvider>();

    public DbSet<PatientMedicalInfo> PatientMedicalInfos => Set<PatientMedicalInfo>();

    public DbSet<PatientRecordEntry> PatientRecordEntries => Set<PatientRecordEntry>();

    public DbSet<ToothEntry> ToothEntries => Set<ToothEntry>();

    public DbSet<CashClose> CashCloses => Set<CashClose>();
    public DbSet<PrescriptionTemplate> PrescriptionTemplates => Set<PrescriptionTemplate>();

    public DbSet<PrescriptionTemplateItem> PrescriptionTemplateItems => Set<PrescriptionTemplateItem>();

    public DbSet<Review> Reviews => Set<Review>();

    public DbSet<Coupon> Coupons => Set<Coupon>();

    public DbSet<CouponRedemption> CouponRedemptions => Set<CouponRedemption>();

    public DbSet<HomeOffer> HomeOffers => Set<HomeOffer>();

    public DbSet<CouponClinic> CouponClinics => Set<CouponClinic>();

    public DbSet<RecallCampaign> RecallCampaigns => Set<RecallCampaign>();

    public DbSet<RecallSend> RecallSends => Set<RecallSend>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(e =>
        {
            e.HasIndex(u => u.Phone).IsUnique();
            e.Property(u => u.Phone).HasMaxLength(20);
            e.Property(u => u.FullName).HasMaxLength(200);
            e.Property(u => u.Role).HasConversion<string>().HasMaxLength(20);
            e.Property(u => u.PreferredLanguage).HasMaxLength(2);
            e.Property(u => u.Email).HasMaxLength(320);
            // Unique where it is set: the console signs in by email, and a second account with the same one would be
            // ambiguous. Patients and staff without an email are unaffected.
            e.HasIndex(u => u.Email).IsUnique();
            // A patient's own place: a governorate or a city with patients in it is switched off, never deleted.
            e.HasIndex(u => u.GovernorateId);
            e.HasIndex(u => u.CityId);
            e.HasOne<Governorate>().WithMany().HasForeignKey(u => u.GovernorateId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<City>().WithMany().HasForeignKey(u => u.CityId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable(t => t.HasCheckConstraint("ck_users_preferred_language", "preferred_language IN ('ar', 'en')"));
        });

        modelBuilder.Entity<Clinic>(e =>
        {
            e.HasIndex(c => c.Slug).IsUnique();
            e.HasIndex(c => c.Region);
            e.Property(c => c.Slug).HasMaxLength(60);
            e.Property(c => c.Region).HasMaxLength(60);
            e.Property(c => c.LogoUrl).HasMaxLength(500);
            e.Property(c => c.CoverImageUrl).HasMaxLength(500);
            e.Property(c => c.NameAr).HasMaxLength(200);
            e.Property(c => c.NameEn).HasMaxLength(200);
            e.Property(c => c.AddressAr).HasMaxLength(500);
            e.Property(c => c.AddressEn).HasMaxLength(500);
            e.Property(c => c.City).HasMaxLength(100);
            e.Property(c => c.Phone).HasMaxLength(30);
            e.Property(c => c.Timezone).HasMaxLength(64);
            // The no-show rule's own defaults live in the database too, so a clinic created before the rule existed reads
            // three no-shows in six months rather than a limit of zero that would put every patient on the red list.
            e.Property(c => c.NoShowLimit).HasDefaultValue(3);
            e.Property(c => c.NoShowWindowMonths).HasDefaultValue(6);
            e.Property(c => c.MaxPlanDiscountPercent).HasPrecision(5, 2).HasDefaultValue(20m);
            e.ToTable(t => t.HasCheckConstraint("ck_clinics_max_plan_discount_percent", "max_plan_discount_percent BETWEEN 0 AND 50"));
            // The place list is the clinic's canonical address; a governorate or a city that still has clinics in it is
            // never deleted, only switched off, so these two restrict instead of cascading.
            e.HasIndex(c => c.GovernorateId);
            e.HasIndex(c => c.CityId);
            e.HasOne<Governorate>().WithMany().HasForeignKey(c => c.GovernorateId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<City>().WithMany().HasForeignKey(c => c.CityId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Governorate>(e =>
        {
            e.HasIndex(g => g.Code).IsUnique();
            e.Property(g => g.Code).HasMaxLength(40);
            e.Property(g => g.NameAr).HasMaxLength(100);
            e.Property(g => g.NameEn).HasMaxLength(100);
        });

        modelBuilder.Entity<City>(e =>
        {
            // One town name per governorate: the point of the list is that the same town cannot be typed two ways.
            e.HasIndex(c => new { c.GovernorateId, c.NameEn }).IsUnique();
            e.Property(c => c.NameAr).HasMaxLength(100);
            e.Property(c => c.NameEn).HasMaxLength(100);
            e.HasOne<Governorate>().WithMany().HasForeignKey(c => c.GovernorateId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ClinicFeatureOverride>(e =>
        {
            e.HasKey(o => new { o.ClinicId, o.Key });
            e.Property(o => o.Key).HasMaxLength(64);
            e.HasOne(o => o.Clinic).WithMany().HasForeignKey(o => o.ClinicId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ClinicStaff>(e =>
        {
            e.HasIndex(s => new { s.UserId, s.ClinicId }).IsUnique();
            e.HasOne(s => s.User).WithMany().HasForeignKey(s => s.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(s => s.Clinic).WithMany().HasForeignKey(s => s.ClinicId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Membership>(e =>
        {
            e.Property(m => m.Role).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(m => new { m.UserId, m.ClinicId }).IsUnique();
            e.HasIndex(m => m.ClinicId);
            e.HasOne(m => m.User).WithMany().HasForeignKey(m => m.UserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(m => m.Clinic).WithMany().HasForeignKey(m => m.ClinicId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Specialty>(e =>
        {
            e.Property(s => s.NameAr).HasMaxLength(100);
            e.Property(s => s.NameEn).HasMaxLength(100);
            // The specialty's public address: one per specialty, and it never changes when the name does.
            e.Property(s => s.Slug).HasMaxLength(80);
            e.HasIndex(s => s.Slug).IsUnique();
            e.Property(s => s.Id).ValueGeneratedNever();
            e.HasData(ReferenceData.Specialties);
        });

        modelBuilder.Entity<Doctor>(e =>
        {
            // One profile per clinic: a doctor who works in two clinics holds a profile in each, under one login.
            e.HasIndex(d => new { d.UserId, d.ClinicId }).IsUnique();
            e.HasIndex(d => d.Slug).IsUnique();
            e.HasIndex(d => d.ClinicId);
            e.HasIndex(d => d.SpecialtyId).HasFilter("is_published").HasDatabaseName("ix_doctors_specialty_id_published");
            e.Property(d => d.Slug).HasMaxLength(200);
            e.Property(d => d.NameAr).HasMaxLength(200);
            e.Property(d => d.NameEn).HasMaxLength(200);
            e.Property(d => d.BioAr).HasMaxLength(4000);
            e.Property(d => d.BioEn).HasMaxLength(4000);
            e.Property(d => d.PhotoUrl).HasMaxLength(500);
            e.Property(d => d.ConsultationFeeEgp).HasPrecision(10, 2);
            e.HasOne(d => d.User).WithMany().HasForeignKey(d => d.UserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(d => d.Clinic).WithMany().HasForeignKey(d => d.ClinicId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(d => d.Specialty).WithMany().HasForeignKey(d => d.SpecialtyId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Service>(e =>
        {
            e.HasIndex(s => s.ClinicId);
            e.Property(s => s.NameAr).HasMaxLength(200);
            e.Property(s => s.NameEn).HasMaxLength(200);
            e.Property(s => s.PriceEgp).HasPrecision(10, 2);
            e.HasIndex(s => s.DoctorId);
            e.HasOne<Doctor>().WithMany().HasForeignKey(s => s.DoctorId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Clinic>().WithMany().HasForeignKey(s => s.ClinicId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable(t => t.HasCheckConstraint("ck_services_duration", "duration_minutes BETWEEN 15 AND 240"));
        });

        modelBuilder.Entity<Slot>(e =>
        {
            e.Property(s => s.Status).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(s => new { s.DoctorId, s.StartsAt }, "all_slots").HasDatabaseName("ix_slots_doctor_id_starts_at");
            e.HasIndex(s => new { s.DoctorId, s.StartsAt }, "open_slots").HasFilter("status = 'Open'").HasDatabaseName("ix_slots_doctor_id_starts_at_open");
            e.HasIndex(s => new { s.ClinicId, s.StartsAt });
            e.HasOne(s => s.Doctor).WithMany().HasForeignKey(s => s.DoctorId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Clinic>().WithMany().HasForeignKey(s => s.ClinicId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable(t => t.HasCheckConstraint("ck_slots_time_order", "ends_at > starts_at"));
            // The no_overlapping_slots exclusion constraint and btree_gist are created by raw SQL in a migration.
        });

        modelBuilder.Entity<ClinicProcedure>(e =>
        {
            e.Property(p => p.NameAr).HasMaxLength(ClinicProcedure.MaxNameLength);
            e.Property(p => p.NameEn).HasMaxLength(ClinicProcedure.MaxNameLength);
            e.Property(p => p.PriceEgp).HasPrecision(10, 2);
            e.HasIndex(p => new { p.ClinicId, p.IsActive });
        });

        modelBuilder.Entity<TreatmentPlan>(e =>
        {
            e.Property(p => p.Title).HasMaxLength(TreatmentPlan.MaxTitleLength);
            e.Property(p => p.Note).HasMaxLength(TreatmentPlan.MaxNoteLength);
            e.Property(p => p.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(p => p.DiscountPercent).HasPrecision(5, 2);
            e.Property(p => p.DiscountEgp).HasColumnName("discount_amount_egp").HasPrecision(10, 2).HasDefaultValue(0m);
            e.Property(p => p.DiscountReason).HasMaxLength(TreatmentPlan.MaxDiscountReasonLength);
            e.HasOne<User>().WithMany().HasForeignKey(p => p.DiscountByUserId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable(t => t.HasCheckConstraint("ck_treatment_plans_discount", "discount_amount_egp >= 0 AND (discount_percent IS NULL OR discount_percent BETWEEN 0 AND 50)"));
            e.HasIndex(p => new { p.PatientUserId, p.ClinicId, p.CreatedAt });
            e.HasIndex(p => new { p.ClinicId, p.Status });
            e.HasOne<User>().WithMany().HasForeignKey(p => p.PatientUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(p => p.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<FamilyMember>().WithMany().HasForeignKey(p => p.FamilyMemberId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Doctor>().WithMany().HasForeignKey(p => p.DoctorId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<TreatmentPlanStage>(e =>
        {
            e.Property(s => s.Title).HasMaxLength(TreatmentPlanStage.MaxTitleLength);
            e.Property(s => s.Note).HasMaxLength(TreatmentPlan.MaxNoteLength);
            e.HasIndex(s => new { s.PlanId, s.SortOrder });
            e.HasOne(s => s.Plan).WithMany(p => p.Stages).HasForeignKey(s => s.PlanId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TreatmentPlanItem>(e =>
        {
            e.Property(i => i.NameAr).HasMaxLength(ClinicProcedure.MaxNameLength);
            e.Property(i => i.NameEn).HasMaxLength(ClinicProcedure.MaxNameLength);
            e.Property(i => i.PriceEgp).HasPrecision(10, 2);
            e.Property(i => i.Surfaces).HasMaxLength(6);
            e.Property(i => i.Note).HasMaxLength(1000);
            e.HasIndex(i => new { i.StageId, i.Tooth });
            e.HasOne(i => i.Stage).WithMany(s => s.Items).HasForeignKey(i => i.StageId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<ClinicProcedure>().WithMany().HasForeignKey(i => i.ProcedureId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable(t => t.HasCheckConstraint("ck_treatment_plan_items_tooth", "tooth IS NULL OR tooth BETWEEN 11 AND 85"));
            e.ToTable(t => t.HasCheckConstraint("ck_treatment_plan_items_quantity", "quantity BETWEEN 1 AND 50"));
        });

        modelBuilder.Entity<TreatmentPlanInstallment>(e =>
        {
            e.Property(i => i.AmountEgp).HasPrecision(10, 2);
            e.Property(i => i.DiscountEgp).HasPrecision(10, 2).HasDefaultValue(0m);
            e.Property(i => i.Note).HasMaxLength(1000);
            e.HasIndex(i => new { i.PlanId, i.DueOn });
            e.HasOne(i => i.Plan).WithMany(p => p.Installments).HasForeignKey(i => i.PlanId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<TreatmentPlanPayment>(e =>
        {
            e.Property(p => p.AmountEgp).HasPrecision(10, 2);
            e.Property(p => p.Method).HasConversion<string>().HasMaxLength(20);
            e.Property(p => p.Note).HasMaxLength(1000);
            e.HasIndex(p => new { p.InstallmentId, p.PaidOn });
            e.HasOne(p => p.Installment).WithMany(i => i.Payments).HasForeignKey(p => p.InstallmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(p => p.RecordedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Appointment>(e =>
        {
            e.Property(a => a.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(a => a.CancelledBy).HasConversion<string>().HasMaxLength(20);
            e.Property(a => a.CancelReason).HasMaxLength(500);
            e.Property(a => a.PatientNote).HasMaxLength(1000);
            e.Property(a => a.NoShowReason).HasConversion<string>().HasMaxLength(20);
            e.Property(a => a.NoShowNote).HasMaxLength(500);
            e.Property(a => a.RowVersion).IsRowVersion();
            e.HasIndex(a => a.SlotId)
                .IsUnique()
                .HasFilter("status <> 'Cancelled'")
                .HasDatabaseName("ux_appointments_active_slot");
            e.HasIndex(a => a.PatientUserId);
            // The agenda joins a clinic's slots to their visits. The only index on the slot was the partial unique one
            // (status <> 'Cancelled'), which a join cannot use, so every agenda read scanned the whole table (Ahmed,
            // Dec 20, 2026).
            e.HasIndex(a => a.SlotId, "ix_appointments_slot_id").HasDatabaseName("ix_appointments_slot_id");
            e.HasIndex(a => new { a.ClinicId, a.CreatedAt });
            e.HasIndex(a => a.CreatedAt)
                .HasFilter("status = 'Confirmed' AND reminder_sent_at IS NULL")
                .HasDatabaseName("ix_appointments_reminder_due");
            // Cancelled appointments of a freed slot go away if that slot is later removed.
            e.HasOne(a => a.Slot).WithMany().HasForeignKey(a => a.SlotId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(a => a.Patient).WithMany().HasForeignKey(a => a.PatientUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(a => a.Service).WithMany().HasForeignKey(a => a.ServiceId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(a => a.CreatedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Clinic>().WithMany().HasForeignKey(a => a.ClinicId).OnDelete(DeleteBehavior.Restrict);
            e.Property(a => a.Mode).HasConversion<string>().HasMaxLength(20).HasDefaultValue(AppointmentMode.InPerson);
            e.Property(a => a.PriceEgp).HasPrecision(10, 2);
            e.Property(a => a.DiscountEgp).HasPrecision(10, 2);
            e.Property(a => a.InsuranceStatus).HasConversion<string>().HasMaxLength(20);
            e.Property(a => a.InsuranceMemberNumber).HasMaxLength(100);
            e.Property(a => a.InsuranceNote).HasMaxLength(500);
            e.Property(a => a.VideoRoomName).HasMaxLength(100);
            e.Property(a => a.VideoPatientUrl).HasMaxLength(500);
            e.Property(a => a.VideoHostUrl).HasMaxLength(500);
            e.HasIndex(a => a.FamilyMemberId);
            e.HasIndex(a => a.CompletedAt)
                .HasFilter("status = 'Completed' AND review_prompt_sent_at IS NULL")
                .HasDatabaseName("ix_appointments_review_prompt_due");
            e.HasOne(a => a.FamilyMember).WithMany().HasForeignKey(a => a.FamilyMemberId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(a => a.InsuranceProvider).WithMany().HasForeignKey(a => a.InsuranceProviderId).OnDelete(DeleteBehavior.Restrict);
            e.HasMany(a => a.Payments).WithOne(p => p.Appointment).HasForeignKey(p => p.AppointmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(a => a.Review).WithOne().HasForeignKey<Review>(r => r.AppointmentId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PatientClinicBlock>(e =>
        {
            e.Property(b => b.Reason).HasMaxLength(500);
            e.Property(b => b.RevokeNote).HasMaxLength(300);
            e.Property(b => b.Source).HasConversion<string>().HasMaxLength(20);
            // One row per patient per clinic: blocking again flips the same row, and the clinic audit log keeps each round
            // with its reason. The unique index is what stops two rows for one patient.
            e.HasIndex(b => new { b.ClinicId, b.PatientUserId }).IsUnique().HasDatabaseName("ux_patient_clinic_blocks_clinic_patient");
            // The booking guard asks "is this account blocked here" on every booking, so it gets its own index.
            e.HasIndex(b => new { b.ClinicId, b.PatientUserId, b.IsActive }).HasDatabaseName("ix_patient_clinic_blocks_active");
            e.HasOne<Clinic>().WithMany().HasForeignKey(b => b.ClinicId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(b => b.PatientUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(b => b.BlockedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(b => b.RevokedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ClinicPatient>(e =>
        {
            e.Property(p => p.DisplayName).HasMaxLength(200);
            e.Property(p => p.Phone).HasMaxLength(20);
            e.Property(p => p.Source).HasConversion<string>().HasMaxLength(20);
            // One row per phone per clinic: a second import of the same number is "already in your list", never a copy.
            e.HasIndex(p => new { p.ClinicId, p.Phone }).IsUnique().HasDatabaseName("ux_clinic_patients_clinic_phone");
            e.HasOne<Clinic>().WithMany().HasForeignKey(p => p.ClinicId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(p => p.PatientUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(p => p.AddedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ClinicReport>(e =>
        {
            e.Property(r => r.Reason).HasConversion<string>().HasMaxLength(40);
            e.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(r => r.Details).HasMaxLength(1000);
            e.Property(r => r.InternalNote).HasMaxLength(1000);
            // One report per patient per clinic per week: the week's own date is in the index, so a second report in the
            // same week is refused by the database and not only by the check before it.
            e.HasIndex(r => new { r.ClinicId, r.PatientUserId, r.WeekStart }).IsUnique().HasDatabaseName("ux_clinic_reports_clinic_patient_week");
            // The five-a-day cap counts one account's reports since midnight, so that is its own index.
            e.HasIndex(r => new { r.PatientUserId, r.CreatedAt }).HasDatabaseName("ix_clinic_reports_patient_day");
            // The console's list: newest first, for one clinic or across all of them, filtered by state.
            e.HasIndex(r => new { r.ClinicId, r.CreatedAt }).HasDatabaseName("ix_clinic_reports_clinic_created");
            e.HasIndex(r => r.Status).HasDatabaseName("ix_clinic_reports_status");
            e.HasIndex(r => r.HandledByPlatformAdminId).HasDatabaseName("ix_clinic_reports_handled_by_platform_admin_id");
            e.HasOne<Clinic>().WithMany().HasForeignKey(r => r.ClinicId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(r => r.PatientUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(r => r.HandledByPlatformAdminId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<DoctorVerificationRequest>(e =>
        {
            e.Property(r => r.SyndicateNumber).HasMaxLength(30);
            e.Property(r => r.CardFileKey).HasMaxLength(300);
            e.Property(r => r.CardContentType).HasMaxLength(100);
            e.Property(r => r.CardFileName).HasMaxLength(200);
            e.Property(r => r.RejectReason).HasMaxLength(500);
            e.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(r => r.Fingerprint).HasMaxLength(64);
            // Verification belongs to the person: one pending submission per doctor, whichever clinic sends it.
            e.HasIndex(r => r.DoctorUserId).IsUnique().HasFilter("status = 'Pending'").HasDatabaseName("ux_doctor_verification_requests_pending");
            e.HasIndex(r => new { r.DoctorUserId, r.Status }).HasDatabaseName("ix_doctor_verification_requests_doctor_status");
            e.HasIndex(r => r.DoctorId).HasDatabaseName("ix_doctor_verification_requests_doctor_id");
            e.HasIndex(r => r.ClinicId).HasDatabaseName("ix_doctor_verification_requests_clinic_id");
            e.HasOne<Clinic>().WithMany().HasForeignKey(r => r.ClinicId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(r => r.DoctorUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Doctor>().WithMany().HasForeignKey(r => r.DoctorId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(r => r.SubmittedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(r => r.ReviewedByPlatformAdminId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PaymentRefund>(e =>
        {
            e.Property(c => c.Method).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(c => c.ClinicId);
            e.HasOne(c => c.Clinic).WithMany().HasForeignKey(c => c.ClinicId).OnDelete(DeleteBehavior.Restrict);
            e.Property(c => c.AmountEgp).HasPrecision(12, 2);
            e.Property(c => c.Reason).HasMaxLength(500);
            e.HasIndex(c => c.PaymentId);
            // The revenue report reads the refunds of a date range by the visit they were given back for.
            e.HasIndex(c => c.AppointmentId);
            e.HasOne(c => c.Payment).WithMany().HasForeignKey(c => c.PaymentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(c => c.RefundedBy).WithMany().HasForeignKey(c => c.RefundedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<AppointmentStatusCorrection>(e =>
        {
            e.Property(c => c.FromStatus).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(c => c.ClinicId);
            e.HasOne(c => c.Clinic).WithMany().HasForeignKey(c => c.ClinicId).OnDelete(DeleteBehavior.Restrict);
            e.Property(c => c.ToStatus).HasConversion<string>().HasMaxLength(20);
            e.Property(c => c.Reason).HasMaxLength(500);
            e.HasIndex(c => c.AppointmentId);
            e.HasOne(c => c.Appointment).WithMany().HasForeignKey(c => c.AppointmentId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(c => c.ChangedBy).WithMany().HasForeignKey(c => c.ChangedByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MedicalRecordAccess>(e =>
        {
            e.Property(a => a.Resource).HasConversion<string>().HasMaxLength(20);
            e.Property(a => a.Action).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(a => a.ResourceId);
            e.HasIndex(a => a.ActorUserId);
            e.HasIndex(a => new { a.ClinicId, a.PatientUserId, a.CreatedAt });
            e.HasOne(a => a.Actor).WithMany().HasForeignKey(a => a.ActorUserId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<User>(e =>
        {
            e.Property(u => u.WhatsAppOptIn).HasDefaultValue(true);
            e.Property(u => u.MarketingOptIn).HasDefaultValue(true);
            // Protected by the data protection key ring, so it is longer than the secret it carries.
            e.Property(u => u.TotpSecret).HasMaxLength(400);
        });

        modelBuilder.Entity<ConsoleAuditEntry>(e =>
        {
            e.HasIndex(a => a.At);
            e.HasIndex(a => a.ClinicId);
            e.Property(a => a.Actor).HasMaxLength(200);
            e.Property(a => a.Action).HasMaxLength(100);
        });

        // A clinic's subscription is the platform's billing record: one row per clinic, corrected in place, and its
        // payments are the history next to it. Nothing here carries a clinic's own query filter: the console reads every
        // clinic's row, and no clinic route reads it at all (F12, Dec 22, 2026).
        modelBuilder.Entity<ClinicSubscription>(e =>
        {
            e.HasIndex(s => s.ClinicId).IsUnique();
            e.HasIndex(s => s.RenewsOn);
            e.Property(s => s.PlanName).HasMaxLength(100);
            e.Property(s => s.Note).HasMaxLength(500);
            e.Property(s => s.AmountEgp).HasPrecision(10, 2);
            e.HasOne(s => s.Clinic).WithMany().HasForeignKey(s => s.ClinicId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ClinicSubscriptionPayment>(e =>
        {
            e.HasIndex(p => p.ClinicId);
            e.HasIndex(p => p.SubscriptionId);
            e.Property(p => p.Reference).HasMaxLength(100);
            e.Property(p => p.Note).HasMaxLength(500);
            e.Property(p => p.AmountEgp).HasPrecision(10, 2);
            e.HasOne(p => p.Subscription).WithMany(s => s.Payments).HasForeignKey(p => p.SubscriptionId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ConsoleRecoveryCode>(e =>
        {
            e.HasIndex(c => c.UserId);
            e.Property(c => c.CodeHash).HasMaxLength(64);
            e.HasOne(c => c.User).WithMany().HasForeignKey(c => c.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Doctor>(e => e.Property(d => d.OffersVideo).HasDefaultValue(false));

        modelBuilder.Entity<WorkSchedule>(e =>
        {
            e.Property(x => x.StartsAt).HasColumnType("time without time zone");
            e.Property(x => x.EndsAt).HasColumnType("time without time zone");
            e.HasIndex(x => new { x.StaffMemberId, x.EffectiveFrom }).IsUnique();
            e.HasOne<StaffMember>().WithMany().HasForeignKey(x => x.StaffMemberId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<AttendanceEntry>(e =>
        {
            // One open entry per person: two simultaneous check-ins cannot both land, whatever the app does.
            e.HasIndex(x => x.StaffMemberId).IsUnique().HasFilter("checked_out_at IS NULL");

            e.Property(x => x.Note).HasMaxLength(500);
            e.HasIndex(x => new { x.StaffMemberId, x.WorkDate });
            e.HasIndex(x => new { x.ClinicId, x.WorkDate });
            e.HasOne<StaffMember>().WithMany().HasForeignKey(x => x.StaffMemberId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<StaffMember>(e =>
        {
            e.Property(s => s.FullName).HasMaxLength(200);
            e.Property(s => s.JobTitle).HasMaxLength(100);
            e.Property(s => s.Phone).HasMaxLength(20);
            e.Property(s => s.Notes).HasMaxLength(1000);
            e.Property(s => s.MonthlySalaryEgp).HasPrecision(12, 2);
            e.Property(s => s.Status).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(s => new { s.ClinicId, s.Status });
            e.HasIndex(s => new { s.ClinicId, s.MembershipId }).IsUnique().HasFilter("membership_id IS NOT NULL");
            e.ToTable(t => t.HasCheckConstraint(
                "ck_staff_members_ended_on",
                "ended_on IS NULL OR ended_on >= hired_on"));
            e.HasOne<Clinic>().WithMany().HasForeignKey(s => s.ClinicId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<StaffSalaryHistory>(e =>
        {
            e.Property(h => h.MonthlySalaryEgp).HasPrecision(12, 2);
            e.HasIndex(h => new { h.StaffMemberId, h.EffectiveFrom }).IsUnique();
            e.HasOne<Clinic>().WithMany().HasForeignKey(h => h.ClinicId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<StaffMember>().WithMany().HasForeignKey(h => h.StaffMemberId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<StaffAdvance>(e =>
        {
            e.Property(x => x.AmountEgp).HasPrecision(12, 2);
            e.Property(x => x.Reason).HasMaxLength(500);
            e.Property(x => x.CancelledReason).HasMaxLength(500);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => new { x.ClinicId, x.GivenOn });
            e.HasIndex(x => new { x.StaffMemberId, x.Status });
            // A lost update on the status would pay an advance back twice: the update carries the status it read, so the
            // second writer changes no rows and is refused.
            e.Property(x => x.Status).IsConcurrencyToken();
            // Money rows are never removed by a delete: removing a staff record must not take an advance with it.
            e.HasOne<StaffMember>().WithMany().HasForeignKey(x => x.StaffMemberId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable(t => t.HasCheckConstraint("ck_staff_advances_amount", "amount_egp > 0"));
        });

        modelBuilder.Entity<StaffAdvanceRepayment>(e =>
        {
            e.Property(x => x.AmountEgp).HasPrecision(12, 2);
            e.Property(x => x.CancelledReason).HasMaxLength(500);
            e.HasIndex(x => new { x.StaffAdvanceId, x.TakenOn });
            e.HasIndex(x => new { x.ClinicId, x.TakenOn });
            e.HasOne<StaffAdvance>().WithMany().HasForeignKey(x => x.StaffAdvanceId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable(t => t.HasCheckConstraint("ck_staff_advance_repayments_amount", "amount_egp > 0"));
        });

        modelBuilder.Entity<Payslip>(e =>
        {
            e.Property(x => x.BaseSalaryEgp).HasPrecision(12, 2);
            e.Property(x => x.BonusEgp).HasPrecision(12, 2);
            e.Property(x => x.DeductionEgp).HasPrecision(12, 2);
            e.Property(x => x.AdvanceInstalmentEgp).HasPrecision(12, 2);
            e.Property(x => x.NetEgp).HasPrecision(12, 2);
            e.Property(x => x.Notes).HasMaxLength(1000);
            e.Property(x => x.ReopenedReason).HasMaxLength(500);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.PaymentMethod).HasConversion<string>().HasMaxLength(20);
            // Two finalizes of the same month must not both win: the update carries the status it read, so the second
            // writer changes no rows and is refused.
            e.Property(x => x.Status).IsConcurrencyToken();
            // One payslip per person per month: a second one would record the same salary twice.
            e.HasIndex(x => new { x.ClinicId, x.StaffMemberId, x.PeriodYear, x.PeriodMonth }).IsUnique();
            e.HasIndex(x => new { x.ClinicId, x.PeriodYear, x.PeriodMonth });
            // Money rows are never removed by a delete: ending a staff record must not take a payslip with it.
            e.HasOne<StaffMember>().WithMany().HasForeignKey(x => x.StaffMemberId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable(t =>
            {
                t.HasCheckConstraint("ck_payslips_period_month", "period_month between 1 and 12");
                t.HasCheckConstraint("ck_payslips_base_salary", "base_salary_egp >= 0");
                t.HasCheckConstraint("ck_payslips_net", "net_egp >= 0");
                t.HasCheckConstraint("ck_payslips_instalment", "advance_instalment_egp >= 0");
            });
        });

        modelBuilder.Entity<PayslipLine>(e =>
        {
            e.Property(x => x.AmountEgp).HasPrecision(12, 2);
            e.Property(x => x.Reason).HasMaxLength(500);
            e.Property(x => x.CancelledReason).HasMaxLength(500);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => x.PayslipId);
            // A line belongs to its payslip and is removed with it only when the payslip itself goes, which it never does.
            e.HasOne<Payslip>().WithMany().HasForeignKey(x => x.PayslipId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable(t => t.HasCheckConstraint("ck_payslip_lines_amount", "amount_egp > 0"));
        });

        modelBuilder.Entity<ClinicExpenseCategory>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(60).IsRequired();
            // One name per clinic: the same kind of spending twice would split a report nobody asked to split.
            e.HasIndex(x => new { x.ClinicId, x.Name }).IsUnique();
        });

        modelBuilder.Entity<InventoryItem>(e =>
        {
            e.Property(x => x.Name).HasMaxLength(120);
            e.Property(x => x.Unit).HasMaxLength(20);
            e.Property(x => x.Quantity).HasPrecision(12, 3);
            e.Property(x => x.MinQuantity).HasPrecision(12, 3);
            e.HasIndex(x => new { x.ClinicId, x.IsActive });
            e.HasOne<Clinic>().WithMany().HasForeignKey(x => x.ClinicId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<InventoryMovement>(e =>
        {
            e.Property(x => x.Quantity).HasPrecision(12, 3);
            e.Property(x => x.BalanceAfter).HasPrecision(12, 3);
            e.Property(x => x.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(x => x.Note).HasMaxLength(500);
            e.HasIndex(x => new { x.ItemId, x.CreatedAt });
            e.HasOne(x => x.Item).WithMany().HasForeignKey(x => x.ItemId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Clinic>().WithMany().HasForeignKey(x => x.ClinicId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ClinicRolePermission>(e =>
        {
            e.Property(p => p.Permission).HasMaxLength(60);
            e.Property(p => p.Role).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(p => new { p.ClinicId, p.Role, p.Permission }).IsUnique();
            e.HasOne<Clinic>().WithMany().HasForeignKey(p => p.ClinicId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<MembershipPermission>(e =>
        {
            e.Property(p => p.Permission).HasMaxLength(60);
            e.HasIndex(p => new { p.MembershipId, p.Permission }).IsUnique();
            e.HasOne(p => p.Membership).WithMany().HasForeignKey(p => p.MembershipId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Clinic>().WithMany().HasForeignKey(p => p.ClinicId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<ClinicExpense>(e =>
        {
            e.Property(x => x.AmountEgp).HasPrecision(12, 2);
            e.Property(x => x.Note).HasMaxLength(500);
            e.Property(x => x.VoidedReason).HasMaxLength(500);
            e.Property(x => x.ReceiptFile).HasMaxLength(120);
            e.Property(x => x.ReceiptContentType).HasMaxLength(60);
            e.Property(x => x.ReceiptFileName).HasMaxLength(120);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => new { x.ClinicId, x.SpentOn });
            e.HasIndex(x => new { x.CategoryId, x.SpentOn });
            // The automatic salaries row is found from its payslip, so a reopened month can void it.
            e.HasIndex(x => x.PayslipId);
            // A purchase writes its expense once: the unique index is what stops a retried request doubling the money.
            e.HasIndex(x => x.InventoryMovementId).IsUnique().HasFilter("inventory_movement_id IS NOT NULL");
            // A lab order writes its expense once: the unique index is what stops a retried request doubling the money.
            e.HasIndex(x => x.LabOrderId).IsUnique().HasFilter("lab_order_id IS NOT NULL");
            // Money rows are never removed by a delete: a category or a payslip going away must not take an expense with it.
            e.HasOne<ClinicExpenseCategory>().WithMany().HasForeignKey(x => x.CategoryId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Payslip>().WithMany().HasForeignKey(x => x.PayslipId).OnDelete(DeleteBehavior.Restrict);
            e.ToTable(t => t.HasCheckConstraint("ck_clinic_expenses_amount", "amount_egp > 0"));
        });

        modelBuilder.Entity<ClinicAuditEntry>(e =>
        {
            e.Property(a => a.Entity).HasMaxLength(50);
            e.Property(a => a.Action).HasMaxLength(30);
            e.Property(a => a.Reason).HasMaxLength(500);
            e.Property(a => a.BeforeJson).HasColumnType("jsonb");
            e.Property(a => a.AfterJson).HasColumnType("jsonb");
            e.HasIndex(a => new { a.ClinicId, a.Entity, a.EntityId, a.CreatedAt });
            e.HasOne<Clinic>().WithMany().HasForeignKey(a => a.ClinicId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<ClinicHoliday>(e =>
        {
            e.HasIndex(h => new { h.ClinicId, h.Date }).IsUnique();
            e.Property(h => h.NameAr).HasMaxLength(200);
            e.Property(h => h.NameEn).HasMaxLength(200);
            e.Property(h => h.Source).HasConversion<string>().HasMaxLength(20);
            e.HasOne<Clinic>().WithMany().HasForeignKey(h => h.ClinicId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DoctorLeave>(e =>
        {
            e.Property(l => l.Reason).HasMaxLength(300);
            e.Property(l => l.CancelNote).HasMaxLength(300);
            e.HasIndex(l => new { l.DoctorId, l.FromDate });
            e.HasIndex(l => l.ClinicId);
            e.HasOne<Clinic>().WithMany().HasForeignKey(l => l.ClinicId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Doctor>().WithMany().HasForeignKey(l => l.DoctorId).OnDelete(DeleteBehavior.Cascade);
            e.ToTable(t => t.HasCheckConstraint("ck_doctor_leaves_range", "to_date >= from_date"));
        });

        modelBuilder.Entity<DoctorCalendarOutbox>(e =>
        {
            e.Property(r => r.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(r => r.EventId).HasMaxLength(200);
            e.Property(r => r.LastError).HasMaxLength(300);
            // The pusher's own read: the rows that are due, oldest first.
            e.HasIndex(r => new { r.SentAt, r.NextAttemptAt });
            e.HasIndex(r => r.AppointmentId);
            e.HasOne<Clinic>().WithMany().HasForeignKey(r => r.ClinicId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Doctor>().WithMany().HasForeignKey(r => r.DoctorId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DoctorCalendarConnection>(e =>
        {
            e.Property(c => c.GoogleSubject).HasMaxLength(100);
            e.Property(c => c.EncryptedRefreshToken).HasMaxLength(1000);
            e.Property(c => c.CalendarId).HasMaxLength(300);
            e.Property(c => c.LastError).HasMaxLength(300);
            // One connection per doctor per clinic: a second connect replaces the token on the same row.
            e.HasIndex(c => new { c.ClinicId, c.DoctorId }).IsUnique();
            e.HasIndex(c => c.DoctorId);
            e.HasOne<Clinic>().WithMany().HasForeignKey(c => c.ClinicId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Doctor>().WithMany().HasForeignKey(c => c.DoctorId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WorkingHoursTemplate>(e =>
        {
            e.Property(t => t.Name).HasMaxLength(200);
            e.Property(t => t.Rules)
                .HasColumnType("jsonb")
                .HasConversion(
                    rules => System.Text.Json.JsonSerializer.Serialize(rules, (System.Text.Json.JsonSerializerOptions?)null),
                    json => System.Text.Json.JsonSerializer.Deserialize<List<WorkingHoursRule>>(json, (System.Text.Json.JsonSerializerOptions?)null) ?? new List<WorkingHoursRule>(),
                    new Microsoft.EntityFrameworkCore.ChangeTracking.ValueComparer<List<WorkingHoursRule>>(
                        (a, b) => System.Text.Json.JsonSerializer.Serialize(a, (System.Text.Json.JsonSerializerOptions?)null) == System.Text.Json.JsonSerializer.Serialize(b, (System.Text.Json.JsonSerializerOptions?)null),
                        v => System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null).GetHashCode(),
                        v => System.Text.Json.JsonSerializer.Deserialize<List<WorkingHoursRule>>(System.Text.Json.JsonSerializer.Serialize(v, (System.Text.Json.JsonSerializerOptions?)null), (System.Text.Json.JsonSerializerOptions?)null)!));
            e.HasIndex(t => t.ClinicId);
            e.HasOne<Clinic>().WithMany().HasForeignKey(t => t.ClinicId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<WaitingListEntry>(e =>
        {
            e.Property(w => w.Status).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(w => new { w.DoctorId, w.Date, w.Status });
            e.HasIndex(w => w.ClinicId);
            e.HasOne<Clinic>().WithMany().HasForeignKey(w => w.ClinicId).OnDelete(DeleteBehavior.Restrict);
            e.HasIndex(w => w.PatientUserId);
            e.HasIndex(w => new { w.PatientUserId, w.DoctorId, w.Date, w.FamilyMemberId })
                .IsUnique()
                .HasFilter("status IN ('Waiting', 'Notified')")
                .AreNullsDistinct(false)
                .HasDatabaseName("ux_waiting_list_active");
            e.HasOne(w => w.Patient).WithMany().HasForeignKey(w => w.PatientUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(w => w.Doctor).WithMany().HasForeignKey(w => w.DoctorId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<FamilyMember>().WithMany().HasForeignKey(w => w.FamilyMemberId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<LabOrder>(e =>
        {
            e.Property(x => x.WorkType).HasMaxLength(120);
            e.Property(x => x.LabName).HasMaxLength(120);
            e.Property(x => x.Note).HasMaxLength(1000);
            e.Property(x => x.CostEgp).HasPrecision(10, 2);
            e.Property(x => x.Status).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(x => new { x.ClinicId, x.Status });
            e.HasIndex(x => x.PatientUserId);
            e.HasOne(x => x.Patient).WithMany().HasForeignKey(x => x.PatientUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(x => x.Doctor).WithMany().HasForeignKey(x => x.DoctorId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Clinic>().WithMany().HasForeignKey(x => x.ClinicId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<FamilyMember>(e =>
        {
            e.Property(f => f.FullName).HasMaxLength(200);
            e.Property(f => f.Relation).HasConversion<string>().HasMaxLength(20);
            e.Property(f => f.Gender).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(f => f.OwnerUserId);
            e.HasOne<User>().WithMany().HasForeignKey(f => f.OwnerUserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<FavoriteDoctor>(e =>
        {
            // The unique pair is also the index every read starts from, so a separate patient index would only be
            // written twice on every save.
            e.HasIndex(f => new { f.PatientUserId, f.DoctorId }).IsUnique();
            e.HasOne(f => f.Patient).WithMany().HasForeignKey(f => f.PatientUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(f => f.Doctor).WithMany().HasForeignKey(f => f.DoctorId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OutboundMessage>(e =>
        {
            e.Property(m => m.Channel).HasConversion<string>().HasMaxLength(20);
            e.Property(m => m.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(m => m.To).HasMaxLength(100);
            e.Property(m => m.Kind).HasMaxLength(60);
            e.Property(m => m.Body).HasMaxLength(4000);
            e.Property(m => m.ProviderRef).HasMaxLength(200);
            e.Property(m => m.Error).HasMaxLength(1000);
            e.HasIndex(m => m.CreatedAt);
            e.HasIndex(m => m.ClinicId);
        });

        modelBuilder.Entity<Payment>(e =>
        {
            e.Property(p => p.AmountEgp).HasPrecision(10, 2);
            e.Property(p => p.RefundedEgp).HasPrecision(10, 2);
            e.Property(p => p.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(p => p.Method).HasConversion<string>().HasMaxLength(20);
            e.Property(p => p.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(p => p.Provider).HasMaxLength(40);
            e.Property(p => p.ProviderRef).HasMaxLength(200);
            e.Property(p => p.ProviderTransactionId).HasMaxLength(200);
            e.Property(p => p.TransactionRef).HasMaxLength(60);
            e.Property(p => p.ReturnUrl).HasMaxLength(500);
            e.HasIndex(p => p.AppointmentId, "ix_payments_appointment_id").HasDatabaseName("ix_payments_appointment_id");
            // One live checkout per appointment.
            e.HasIndex(p => p.AppointmentId, "ux_payments_live_checkout").IsUnique().HasFilter("status = 'Pending'").HasDatabaseName("ux_payments_live_checkout");
            e.HasIndex(p => new { p.Provider, p.ProviderRef });
            e.HasIndex(p => p.CreatedAt);
            e.HasIndex(p => p.ClinicId);
            e.Property(p => p.CreditEgp).HasPrecision(10, 2);
            e.HasIndex(p => p.PatientUserId, "ix_payments_patient_user_id").HasDatabaseName("ix_payments_patient_user_id");
            e.HasOne<Clinic>().WithMany().HasForeignKey(p => p.ClinicId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PaymentAllocation>(e =>
        {
            e.Property(a => a.AmountEgp).HasPrecision(10, 2);
            e.HasIndex(a => a.PaymentId, "ix_payment_allocations_payment_id").HasDatabaseName("ix_payment_allocations_payment_id");
            e.HasIndex(a => a.InstallmentId, "ix_payment_allocations_installment_id").HasDatabaseName("ix_payment_allocations_installment_id");
            e.HasIndex(a => a.ClinicId, "ix_payment_allocations_clinic_id").HasDatabaseName("ix_payment_allocations_clinic_id");
            e.HasOne(a => a.Payment).WithMany().HasForeignKey(a => a.PaymentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(a => a.Appointment).WithMany(v => v.Allocations).HasForeignKey(a => a.AppointmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(a => a.Installment).WithMany(i => i.Allocations).HasForeignKey(a => a.InstallmentId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Clinic>().WithMany().HasForeignKey(a => a.ClinicId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<InsuranceProvider>(e =>
        {
            e.Property(i => i.NameAr).HasMaxLength(200);
            e.Property(i => i.NameEn).HasMaxLength(200);
        });

        modelBuilder.Entity<DoctorInsuranceProvider>(e =>
        {
            e.HasKey(d => new { d.DoctorId, d.InsuranceProviderId });
            e.HasOne<Doctor>().WithMany().HasForeignKey(d => d.DoctorId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne(d => d.InsuranceProvider).WithMany().HasForeignKey(d => d.InsuranceProviderId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<PatientMedicalInfo>(e =>
        {
            e.Property(m => m.BloodType).HasMaxLength(10);
            e.Property(m => m.Allergies).HasMaxLength(2000);
            e.Property(m => m.ChronicConditions).HasMaxLength(2000);
            e.Property(m => m.Medications).HasMaxLength(2000);
            e.HasIndex(m => m.PatientUserId).IsUnique().HasFilter("family_member_id IS NULL").HasDatabaseName("ux_medical_info_self");
            e.HasIndex(m => new { m.PatientUserId, m.FamilyMemberId }).IsUnique().HasFilter("family_member_id IS NOT NULL").HasDatabaseName("ux_medical_info_member");
            e.HasOne<User>().WithMany().HasForeignKey(m => m.PatientUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<FamilyMember>().WithMany().HasForeignKey(m => m.FamilyMemberId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PatientRecordEntry>(e =>
        {
            e.Property(r => r.Kind).HasConversion<string>().HasMaxLength(20);
            e.Property(r => r.Title).HasMaxLength(200);
            e.Property(r => r.Body).HasMaxLength(8000);
            e.Property(r => r.AttachmentFile).HasMaxLength(200);
            e.Property(r => r.AttachmentContentType).HasMaxLength(100);
            e.Property(r => r.SignedByGuardian).HasDefaultValue(false);
            e.HasIndex(r => new { r.PatientUserId, r.ClinicId });
            e.HasOne<User>().WithMany().HasForeignKey(r => r.PatientUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(r => r.AuthorUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<FamilyMember>().WithMany().HasForeignKey(r => r.FamilyMemberId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Appointment>().WithMany().HasForeignKey(r => r.AppointmentId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Doctor>().WithMany().HasForeignKey(r => r.DoctorId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<ToothEntry>(e =>
        {
            e.Property(t => t.Condition).HasConversion<string>().HasMaxLength(20);
            e.Property(t => t.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(t => t.Surfaces).HasMaxLength(6);
            e.Property(t => t.Note).HasMaxLength(1000);
            e.Property(t => t.PriceEgp).HasPrecision(10, 2);
            e.HasIndex(t => new { t.PatientUserId, t.ClinicId, t.Tooth });
            e.HasOne<User>().WithMany().HasForeignKey(t => t.PatientUserId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(t => t.AuthorUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<FamilyMember>().WithMany().HasForeignKey(t => t.FamilyMemberId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Appointment>().WithMany().HasForeignKey(t => t.AppointmentId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Doctor>().WithMany().HasForeignKey(t => t.DoctorId).OnDelete(DeleteBehavior.SetNull);
            e.ToTable(t => t.HasCheckConstraint("ck_tooth_entries_tooth", "tooth BETWEEN 11 AND 85"));
        });

        modelBuilder.Entity<CashClose>(e =>
        {
            e.Property(c => c.Note).HasMaxLength(500);
            e.Property(c => c.ReopenReason).HasMaxLength(500);
            e.Property(c => c.ExpectedCashEgp).HasPrecision(10, 2);
            e.Property(c => c.CountedCashEgp).HasPrecision(10, 2);
            e.Property(c => c.DifferenceEgp).HasPrecision(10, 2);
            e.Property(c => c.CashPaymentsEgp).HasPrecision(10, 2);
            e.Property(c => c.PlanCashEgp).HasPrecision(10, 2);
            e.Property(c => c.CashRefundsEgp).HasPrecision(10, 2);
            e.Property(c => c.InstaPayEgp).HasPrecision(10, 2);
            e.Property(c => c.WalletEgp).HasPrecision(10, 2);
            e.Property(c => c.MoneyOutEgp).HasPrecision(10, 2);
            // One live close per clinic per day. The partial index is the rule: a second close of the same day is
            // refused by the database itself, so two parallel closes cannot both write a row.
            e.HasIndex(c => new { c.ClinicId, c.BusinessDate }).IsUnique().HasFilter("superseded_at IS NULL")
                .HasDatabaseName("ux_cash_closes_clinic_day");
            e.HasOne<Clinic>().WithMany().HasForeignKey(c => c.ClinicId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(c => c.ClosedByUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<User>().WithMany().HasForeignKey(c => c.SupersededByUserId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PrescriptionTemplate>(e =>
        {
            e.Property(t => t.Name).HasMaxLength(200);
            // One name per doctor inside one clinic, which is what the create and the edit check before they write.
            e.HasIndex(t => new { t.ClinicId, t.DoctorId, t.Name }).IsUnique().HasDatabaseName("ux_prescription_templates_clinic_doctor_name");
            e.HasOne<Clinic>().WithMany().HasForeignKey(t => t.ClinicId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Doctor>().WithMany().HasForeignKey(t => t.DoctorId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(t => t.CreatedBy).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<PrescriptionTemplateItem>(e =>
        {
            e.Property(i => i.Drug).HasMaxLength(200);
            e.Property(i => i.Dose).HasMaxLength(100);
            e.Property(i => i.Frequency).HasMaxLength(100);
            e.Property(i => i.Duration).HasMaxLength(100);
            e.Property(i => i.Instructions).HasMaxLength(500);
            e.HasIndex(i => new { i.TemplateId, i.SortOrder });
            e.HasOne<PrescriptionTemplate>().WithMany(t => t.Items).HasForeignKey(i => i.TemplateId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<Review>(e =>
        {
            e.HasIndex(r => r.AppointmentId).IsUnique();
            e.HasIndex(r => new { r.DoctorId, r.Status, r.CreatedAt });
            e.HasIndex(r => r.ClinicId);
            e.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
            e.Property(r => r.Comment).HasMaxLength(1000);
            e.Property(r => r.Reply).HasMaxLength(1000);
            e.ToTable(t => t.HasCheckConstraint("ck_reviews_rating", "rating BETWEEN 1 AND 5"));
            e.HasOne(r => r.Doctor).WithMany().HasForeignKey(r => r.DoctorId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne(r => r.Patient).WithMany().HasForeignKey(r => r.PatientUserId).OnDelete(DeleteBehavior.Restrict);
            e.HasOne<Clinic>().WithMany().HasForeignKey(r => r.ClinicId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<Coupon>(e =>
        {
            e.HasIndex(c => new { c.ClinicId, c.Code }).IsUnique();
            e.Property(c => c.Code).HasMaxLength(20);
            e.Property(c => c.TitleAr).HasMaxLength(200);
            e.Property(c => c.TitleEn).HasMaxLength(200);
            e.Property(c => c.DescriptionAr).HasMaxLength(1000);
            e.Property(c => c.DescriptionEn).HasMaxLength(1000);
            e.Property(c => c.DiscountType).HasConversion<string>().HasMaxLength(20);
            e.Property(c => c.Funding).HasConversion<string>().HasMaxLength(20);
            // One platform coupon per code: the clinic index is (clinic_id, code), and a platform coupon has no clinic, so
            // this partial index is what keeps two platform coupons from sharing a code.
            e.HasIndex(c => c.Code).IsUnique().HasFilter("clinic_id IS NULL");
            e.Property(c => c.Value).HasPrecision(10, 2);
            e.Property(c => c.MaxDiscountEgp).HasPrecision(10, 2);
            e.HasOne<Clinic>().WithMany().HasForeignKey(c => c.ClinicId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Doctor>().WithMany().HasForeignKey(c => c.DoctorId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Service>().WithMany().HasForeignKey(c => c.ServiceId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CouponRedemption>(e =>
        {
            e.HasKey(r => new { r.CouponId, r.AppointmentId });
            e.Property(r => r.DiscountEgp).HasPrecision(10, 2);
            e.Property(r => r.Funding).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(r => new { r.CouponId, r.PatientUserId });
            e.HasOne<Coupon>().WithMany().HasForeignKey(r => r.CouponId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Appointment>().WithMany().HasForeignKey(r => r.AppointmentId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(r => r.PatientUserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<CouponClinic>(e =>
        {
            e.HasKey(c => new { c.CouponId, c.ClinicId });
            e.HasIndex(c => c.ClinicId);
            e.HasOne<Coupon>().WithMany(c => c.Clinics).HasForeignKey(c => c.CouponId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Clinic>().WithMany().HasForeignKey(c => c.ClinicId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<HomeOffer>(e =>
        {
            // One row per coupon: a coupon is on the home screen once, or not at all.
            e.HasIndex(o => o.CouponId).IsUnique();
            e.HasIndex(o => new { o.State, o.SortOrder });
            e.HasIndex(o => o.ClinicId);
            e.Property(o => o.State).HasConversion<string>().HasMaxLength(20);
            e.Property(o => o.BannerUrl).HasMaxLength(400);
            e.Property(o => o.DecidedBy).HasMaxLength(320);
            e.HasOne<Coupon>().WithMany().HasForeignKey(o => o.CouponId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Clinic>().WithMany().HasForeignKey(o => o.ClinicId).OnDelete(DeleteBehavior.Cascade);
            e.Property(o => o.DecisionNote).HasMaxLength(300);

        });

        modelBuilder.Entity<RecallCampaign>(e =>
        {
            e.Property(c => c.Name).HasMaxLength(200);
            e.Property(c => c.MessageAr).HasMaxLength(1000);
            e.Property(c => c.MessageEn).HasMaxLength(1000);
            e.Property(c => c.Channel).HasConversion<string>().HasMaxLength(20);
            e.Property(c => c.Mode).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(c => c.ClinicId);
            e.HasOne<Clinic>().WithMany().HasForeignKey(c => c.ClinicId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<Doctor>().WithMany().HasForeignKey(c => c.DoctorId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne<Service>().WithMany().HasForeignKey(c => c.ServiceId).OnDelete(DeleteBehavior.SetNull);
        });

        modelBuilder.Entity<RecallSend>(e =>
        {
            e.Property(s => s.Channel).HasConversion<string>().HasMaxLength(20);
            e.Property(s => s.Status).HasConversion<string>().HasMaxLength(20);
            e.HasIndex(s => new { s.CampaignId, s.PatientUserId, s.SentAt });
            e.HasOne<RecallCampaign>().WithMany().HasForeignKey(s => s.CampaignId).OnDelete(DeleteBehavior.Cascade);
            e.HasOne<User>().WithMany().HasForeignKey(s => s.PatientUserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OtpCode>(e =>
        {
            e.HasIndex(o => o.Phone);
            e.Property(o => o.Phone).HasMaxLength(20);
            e.Property(o => o.CodeHash).HasMaxLength(128);
        });

        modelBuilder.Entity<ClinicSignupRequest>(e =>
        {
            // One request under review per phone, enforced by the database and not only by the endpoint: a second one
            // waits for the first to be decided (CS1, issue #290).
            e.HasIndex(r => r.Phone).IsUnique().HasFilter("status = 'Pending'");
            e.HasIndex(r => r.Status);
            e.HasIndex(r => r.CreatedAt);
            e.Property(r => r.Phone).HasMaxLength(20);
            e.Property(r => r.DoctorNameAr).HasMaxLength(200);
            e.Property(r => r.DoctorNameEn).HasMaxLength(200);
            e.Property(r => r.ClinicNameAr).HasMaxLength(200);
            e.Property(r => r.ClinicNameEn).HasMaxLength(200);
            e.Property(r => r.SyndicateNumber).HasMaxLength(50);
            e.Property(r => r.Note).HasMaxLength(1000);
            e.Property(r => r.RejectReason).HasMaxLength(500);
            e.Property(r => r.Status).HasConversion<string>().HasMaxLength(20);
        });

        modelBuilder.Entity<RefreshToken>(e =>
        {
            e.HasIndex(t => t.TokenHash).IsUnique();
            e.HasIndex(t => t.FamilyId);
            e.HasIndex(t => t.UserId);
            e.Property(t => t.TokenHash).HasMaxLength(128);
            e.Property(t => t.Kind).HasConversion<string>().HasMaxLength(20);
            e.HasOne<User>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DeviceToken>(e =>
        {
            e.HasIndex(t => t.FcmToken).IsUnique();
            e.HasIndex(t => t.UserId);
            e.Property(t => t.FcmToken).HasMaxLength(512);
            e.Property(t => t.Platform).HasConversion<string>().HasMaxLength(20);
            e.HasOne<User>().WithMany().HasForeignKey(t => t.UserId).OnDelete(DeleteBehavior.Cascade);
        });

        // Second line of defence (plan point 10): every clinic-owned table is filtered by the clinic of the request, so a
        // query that forgets its own clinic check still cannot see another clinic's rows. With no clinic in the scope
        // nothing is filtered: that is a patient request (their own rows are filtered by patient id), a background job or
        // the platform admin console, and each of those says CrossClinic() where it relies on it.
        modelBuilder.Entity<ClinicFeatureOverride>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<PaymentRefund>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<AppointmentStatusCorrection>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<ClinicStaff>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<WorkSchedule>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<StaffAdvance>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<StaffAdvanceRepayment>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<Payslip>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<PayslipLine>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<AttendanceEntry>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<ClinicHoliday>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<DoctorLeave>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<DoctorCalendarConnection>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<DoctorCalendarOutbox>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<WorkingHoursTemplate>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<Doctor>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<Service>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<Slot>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<Appointment>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<PatientClinicBlock>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<ClinicPatient>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<DoctorVerificationRequest>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<ClinicProcedure>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<TreatmentPlan>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<TreatmentPlanStage>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<TreatmentPlanItem>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<TreatmentPlanInstallment>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<TreatmentPlanPayment>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<Payment>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<PaymentAllocation>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<Review>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<WaitingListEntry>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<InventoryItem>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<InventoryMovement>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<LabOrder>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<Coupon>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<HomeOffer>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<PatientRecordEntry>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<ToothEntry>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<OutboundMessage>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<MedicalRecordAccess>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<RecallCampaign>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<StaffMember>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<StaffSalaryHistory>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<ClinicAuditEntry>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<ClinicExpenseCategory>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<ClinicExpense>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<ClinicRolePermission>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
        modelBuilder.Entity<MembershipPermission>().HasQueryFilter(x => ScopeClinicId == null || x.ClinicId == ScopeClinicId);
    }
}
