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
        b.Entity<User>().HasIndex(x => x.UserName).IsUnique();
        b.Entity<Setting>().HasKey(x => x.Key);
        b.Entity<NumberCounter>().HasIndex(x => new { x.Direction, x.Year }).IsUnique();
        b.Entity<AuditEntry>().HasIndex(x => x.Timestamp);
        b.Entity<WorkTask>().Ignore(x => x.IsOpen);
        b.Entity<WorkTask>().Ignore(x => x.IsOverdueNow);
    }
}
