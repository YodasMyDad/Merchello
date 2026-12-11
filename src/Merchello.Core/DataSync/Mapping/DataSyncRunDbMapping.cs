using Merchello.Core.DataSync.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.DataSync.Mapping;

public class DataSyncRunDbMapping : IEntityTypeConfiguration<DataSyncRun>
{
    public void Configure(EntityTypeBuilder<DataSyncRun> builder)
    {
        builder.ToTable("merchelloDataSyncRuns");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();
        builder.Property(x => x.StoreId).IsRequired(false);
        builder.Property(x => x.Direction).IsRequired();
        builder.Property(x => x.EntityType).IsRequired();
        builder.Property(x => x.SourceAdapterAlias).IsRequired().HasMaxLength(100);
        builder.Property(x => x.Status).HasDefaultValue(DataSyncRunStatus.Queued);

        builder.Property(x => x.RequestedByUserId).HasMaxLength(100);
        builder.Property(x => x.RequestedByUserName).HasMaxLength(256);
        builder.Property(x => x.InputFileName).HasMaxLength(500);
        builder.Property(x => x.InputFilePath).HasMaxLength(2000);
        builder.Property(x => x.OutputFileName).HasMaxLength(500);
        builder.Property(x => x.OutputFilePath).HasMaxLength(2000);
        builder.Property(x => x.ErrorReportFilePath).HasMaxLength(2000);
        builder.Property(x => x.RedirectMapFilePath).HasMaxLength(2000);
        builder.Property(x => x.StageMessage).HasMaxLength(500);

        builder.Property(x => x.DateCreatedUtc).IsRequired();

        builder.HasMany(x => x.Issues)
            .WithOne(x => x.Run)
            .HasForeignKey(x => x.RunId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasMany(x => x.Records)
            .WithOne(x => x.Run)
            .HasForeignKey(x => x.RunId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => x.StoreId);
        builder.HasIndex(x => x.Status);
        builder.HasIndex(x => x.EntityType);
        builder.HasIndex(x => x.Direction);
        builder.HasIndex(x => x.DateCreatedUtc);
        builder.HasIndex(x => x.StartedAtUtc);
    }
}
