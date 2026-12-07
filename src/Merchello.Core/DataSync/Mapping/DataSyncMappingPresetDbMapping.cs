using Merchello.Core.DataSync.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.DataSync.Mapping;

public class DataSyncMappingPresetDbMapping : IEntityTypeConfiguration<DataSyncMappingPreset>
{
    public void Configure(EntityTypeBuilder<DataSyncMappingPreset> builder)
    {
        builder.ToTable("merchelloDataSyncMappingPresets");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();
        builder.Property(x => x.Name).IsRequired().HasMaxLength(200);
        builder.Property(x => x.EntityType).IsRequired();
        builder.Property(x => x.SourceAdapterAlias).IsRequired().HasMaxLength(100);
        builder.Property(x => x.ColumnMappingsJson).IsRequired();
        builder.Property(x => x.DateCreatedUtc).IsRequired();
        builder.Property(x => x.DateUpdatedUtc).IsRequired();

        builder.HasIndex(x => new { x.EntityType, x.Name }).IsUnique();
    }
}
