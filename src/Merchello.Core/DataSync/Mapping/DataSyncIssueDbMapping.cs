using Merchello.Core.DataSync.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.DataSync.Mapping;

public class DataSyncIssueDbMapping : IEntityTypeConfiguration<DataSyncIssue>
{
    public void Configure(EntityTypeBuilder<DataSyncIssue> builder)
    {
        builder.ToTable("merchelloDataSyncIssues");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();
        builder.Property(x => x.RunId).IsRequired();
        builder.Property(x => x.Code).IsRequired().HasMaxLength(100);
        builder.Property(x => x.Message).IsRequired().HasMaxLength(2000);
        builder.Property(x => x.EntityKey).HasMaxLength(300);
        builder.Property(x => x.Field).HasMaxLength(200);
        builder.Property(x => x.RawValue).HasMaxLength(1000);
        builder.Property(x => x.SuggestedValue).HasMaxLength(1000);
        builder.Property(x => x.AutoFixCode).HasMaxLength(100);
        builder.Property(x => x.DateCreatedUtc).IsRequired();

        builder.HasIndex(x => x.RunId);
        builder.HasIndex(x => new { x.RunId, x.Severity });
        builder.HasIndex(x => new { x.RunId, x.Code });
    }
}
