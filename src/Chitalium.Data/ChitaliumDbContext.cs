using Chitalium.Core;
using Microsoft.EntityFrameworkCore;

namespace Chitalium.Data;

public class ChitaliumDbContext(DbContextOptions<ChitaliumDbContext> options) : DbContext(options)
{
    public DbSet<Document> Documents => Set<Document>();
    public DbSet<Attachment> Attachments => Set<Attachment>();
    public DbSet<ReturnReceipt> Receipts => Set<ReturnReceipt>();
    public DbSet<Contact> Contacts => Set<Contact>();
    public DbSet<CaseFile> CaseFiles => Set<CaseFile>();
    public DbSet<WorkTask> Tasks => Set<WorkTask>();
    public DbSet<Reminder> Reminders => Set<Reminder>();
    public DbSet<User> Users => Set<User>();
    public DbSet<AuditEntry> Audit => Set<AuditEntry>();
    public DbSet<Setting> Settings => Set<Setting>();
    public DbSet<NumberCounter> Counters => Set<NumberCounter>();
    public DbSet<UpdateHistoryEntry> UpdateHistory => Set<UpdateHistoryEntry>();
    public DbSet<InventoryItem> Inventory => Set<InventoryItem>();
    public DbSet<Member> Members => Set<Member>();
    public DbSet<DuesPayment> Dues => Set<DuesPayment>();
    public DbSet<MemberOnlineAccess> MemberAccess => Set<MemberOnlineAccess>();
    public DbSet<BodyMember> BodyMembers => Set<BodyMember>();
    public DbSet<Meeting> Meetings => Set<Meeting>();
    public DbSet<MeetingDecision> Decisions => Set<MeetingDecision>();
    public DbSet<ActivityGroup> Groups => Set<ActivityGroup>();
    public DbSet<CulturalEvent> Events => Set<CulturalEvent>();
    public DbSet<CashEntry> Cash => Set<CashEntry>();
    public DbSet<Project> Projects => Set<Project>();
    public DbSet<Donation> Donations => Set<Donation>();
    public DbSet<Hall> Halls => Set<Hall>();
    public DbSet<HallBooking> Bookings => Set<HallBooking>();
    public DbSet<VolunteerWork> Volunteering => Set<VolunteerWork>();

    protected override void OnModelCreating(ModelBuilder b)
    {
        b.Entity<Document>(e =>
        {
            e.HasIndex(x => new { x.Direction, x.Year, x.Number }).IsUnique();
            e.HasIndex(x => x.RegDate);
            e.HasIndex(x => x.DueDate);
            e.Ignore(x => x.IsOverdueNow);
            e.Property(x => x.RegIndex).HasMaxLength(40);
            e.Property(x => x.Subject).HasMaxLength(1000);
            e.HasOne(x => x.Contact).WithMany().HasForeignKey(x => x.ContactId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.CaseFile).WithMany().HasForeignKey(x => x.CaseFileId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.RelatedDocument).WithMany().HasForeignKey(x => x.RelatedDocumentId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<Attachment>().HasOne(x => x.Document).WithMany(d => d.Attachments)
            .HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<ReturnReceipt>().HasOne(x => x.Document).WithMany(d => d.Receipts)
            .HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.Cascade);
        b.Entity<WorkTask>(e =>
        {
            e.HasOne(x => x.Document).WithMany(d => d.Tasks).HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.SetNull);
            e.HasOne(x => x.Assignee).WithMany().HasForeignKey(x => x.AssigneeId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<Reminder>().HasOne(x => x.Document).WithMany().HasForeignKey(x => x.DocumentId).OnDelete(DeleteBehavior.SetNull);
        b.Entity<Contact>(e =>
        {
            e.HasIndex(x => x.Name);
            e.Ignore(x => x.FullAddress);
        });
        b.Entity<CaseFile>(e =>
        {
            e.HasIndex(x => x.Index).IsUnique();
            e.Ignore(x => x.RetentionText);
            e.Ignore(x => x.Display);
        });
        b.Entity<InventoryItem>(e =>
        {
            e.HasIndex(x => x.InventoryNumber).IsUnique();
            e.HasIndex(x => x.Category);
            e.Ignore(x => x.TotalValue);
            e.Ignore(x => x.IsWrittenOff);
        });
        b.Entity<Member>(e =>
        {
            e.HasIndex(x => x.Number).IsUnique();
            e.Ignore(x => x.IsActive);
            e.Ignore(x => x.PaidForYear);
        });
        b.Entity<DuesPayment>(e =>
        {
            e.HasIndex(x => new { x.MemberId, x.Year }).IsUnique();
            e.HasOne(x => x.Member).WithMany(m => m.Payments).HasForeignKey(x => x.MemberId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<MemberOnlineAccess>(e =>
        {
            e.HasIndex(x => x.MemberId).IsUnique();
            e.HasOne(x => x.Member).WithMany().HasForeignKey(x => x.MemberId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<Meeting>(e =>
        {
            e.HasIndex(x => x.Date);
            e.Ignore(x => x.ProtocolText);
            e.HasMany(x => x.Decisions).WithOne(d => d.Meeting).HasForeignKey(d => d.MeetingId).OnDelete(DeleteBehavior.Cascade);
        });
        b.Entity<CulturalEvent>(e =>
        {
            e.HasIndex(x => x.Date);
            e.HasOne(x => x.Group).WithMany().HasForeignKey(x => x.GroupId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<CashEntry>(e =>
        {
            e.HasIndex(x => new { x.Account, x.Date });
            e.HasIndex(x => x.DuesPaymentId);
            e.HasIndex(x => x.DonationId);
            e.HasIndex(x => x.BookingId);
            e.HasIndex(x => x.TransferId);
            e.HasOne(x => x.Project).WithMany().HasForeignKey(x => x.ProjectId).OnDelete(DeleteBehavior.Restrict);
            e.Ignore(x => x.Income);
            e.Ignore(x => x.Expense);
            e.Ignore(x => x.IsTransfer);
            e.Ignore(x => x.IsLinked);
            e.Ignore(x => x.RowNumber);
            e.Ignore(x => x.Balance);
        });
        b.Entity<Project>(e =>
        {
            e.HasIndex(x => x.ReportDeadline);
            e.Ignore(x => x.Received);
            e.Ignore(x => x.Spent);
            e.Ignore(x => x.IsOpen);
        });
        b.Entity<Donation>(e =>
        {
            e.HasIndex(x => new { x.Year, x.Number }).IsUnique();
            e.HasIndex(x => x.Date);
            e.Ignore(x => x.CertificateNumber);
        });
        b.Entity<Hall>(e => e.HasIndex(x => x.Name).IsUnique());
        b.Entity<HallBooking>(e =>
        {
            e.HasIndex(x => new { x.HallId, x.Start });
            e.HasOne(x => x.Hall).WithMany().HasForeignKey(x => x.HallId).OnDelete(DeleteBehavior.Restrict);
            e.Ignore(x => x.IsPaid);
            e.Ignore(x => x.IsRental);
            e.Ignore(x => x.Hours);
            e.Ignore(x => x.HallName);
            e.Ignore(x => x.TimeText);
        });
        b.Entity<VolunteerWork>(e =>
        {
            e.HasIndex(x => x.Date);
            e.HasIndex(x => x.VolunteerName);
            e.HasOne(x => x.Event).WithMany().HasForeignKey(x => x.EventId).OnDelete(DeleteBehavior.SetNull);
        });
        b.Entity<User>().HasIndex(x => x.UserName).IsUnique();
        b.Entity<Setting>().HasKey(x => x.Key);
        b.Entity<NumberCounter>().HasIndex(x => new { x.Direction, x.Year }).IsUnique();
        b.Entity<AuditEntry>().HasIndex(x => x.Timestamp);
        b.Entity<WorkTask>().Ignore(x => x.IsOpen);
        b.Entity<WorkTask>().Ignore(x => x.IsOverdueNow);
    }
}
