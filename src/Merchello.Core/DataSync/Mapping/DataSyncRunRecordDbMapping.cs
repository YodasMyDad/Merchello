using Merchello.Core.DataSync.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.DataSync.Mapping;

public class DataSyncRunRecordDbMapping : IEntityTypeConfiguration<DataSyncRunRecord>
{
    public void Configure(EntityTypeBuilder<DataSyncRunRecord> builder)
    {
        builder.ToTable("merchelloDataSyncRunRecords");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();
        builder.Property(x => x.RunId).IsRequired();
        builder.Property(x => x.EntityKind).IsRequired().HasMaxLength(50);
        builder.Property(x => x.EntityId).IsRequired();
        builder.Property(x => x.ExternalKey).HasMaxLength(300);
        builder.Property(x => x.DateCreatedUtc).IsRequired();

        builder.HasIndex(x => x.RunId);
        builder.HasIndex(x => new { x.RunId, x.EntityKind });
    }
}
