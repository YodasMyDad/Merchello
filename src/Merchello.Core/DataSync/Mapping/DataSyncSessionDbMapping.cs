using Merchello.Core.DataSync.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.DataSync.Mapping;

public class DataSyncSessionDbMapping : IEntityTypeConfiguration<DataSyncSession>
{
    public void Configure(EntityTypeBuilder<DataSyncSession> builder)
    {
        builder.ToTable("merchelloDataSyncSessions");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();
        builder.Property(x => x.StoreId).IsRequired(false);
        builder.Property(x => x.EntityType).IsRequired();
        builder.Property(x => x.SourceAdapterAlias).IsRequired().HasMaxLength(100);
        builder.Property(x => x.Status).HasDefaultValue(DataSyncSessionStatus.Uploaded);
        builder.Property(x => x.OriginalFileName).HasMaxLength(500);
        builder.Property(x => x.ArtifactFilePath).HasMaxLength(2000);
        builder.Property(x => x.DetectedEncoding).IsRequired().HasMaxLength(50);
        builder.Property(x => x.DetectedDelimiter).IsRequired().HasMaxLength(10);
        builder.Property(x => x.RequestedByUserId).HasMaxLength(100);
        builder.Property(x => x.RequestedByUserName).HasMaxLength(256);
        builder.Property(x => x.DateCreatedUtc).IsRequired();
        builder.Property(x => x.DateUpdatedUtc).IsRequired();

        builder.HasIndex(x => x.StoreId);
        builder.HasIndex(x => x.Status);
        builder.HasIndex(x => x.EntityType);
        builder.HasIndex(x => x.DateCreatedUtc);
    }
}
