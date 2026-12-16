using Merchello.Core.Returns.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Returns.Mapping;

public class ReturnReasonDbMapping : IEntityTypeConfiguration<ReturnReason>
{
    public void Configure(EntityTypeBuilder<ReturnReason> builder)
    {
        builder.ToTable("merchelloReturnReasons");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.Property(x => x.StoreId).IsRequired(false);
        builder.Property(x => x.Name).IsRequired().HasMaxLength(200);
        builder.Property(x => x.Description).HasMaxLength(1000);
        builder.Property(x => x.IsActive).HasDefaultValue(true).ValueGeneratedNever();

        builder.HasIndex(x => x.StoreId);
        builder.HasIndex(x => x.Name)
            .IsUnique()
            .HasFilter("[StoreId] IS NULL")
            .HasDatabaseName("IX_merchelloReturnReasons_Name_Global");
        builder.HasIndex(x => new { x.StoreId, x.Name })
            .IsUnique()
            .HasFilter("[StoreId] IS NOT NULL")
            .HasDatabaseName("IX_merchelloReturnReasons_StoreId_Name");
        builder.HasIndex(x => new { x.IsActive, x.SortOrder });
    }
}
