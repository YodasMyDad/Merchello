using Merchello.Core.Accounting.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Accounting.Mapping;

public class CustomOrderStatusDbMapping : IEntityTypeConfiguration<CustomOrderStatus>
{
    public void Configure(EntityTypeBuilder<CustomOrderStatus> builder)
    {
        builder.ToTable("merchelloCustomOrderStatuses");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.Property(x => x.StoreId).IsRequired(false);
        builder.HasIndex(x => x.StoreId);

        builder.Property(x => x.Alias)
            .IsRequired()
            .HasMaxLength(100);

        builder.HasIndex(x => x.Alias)
            .IsUnique()
            .HasFilter("[StoreId] IS NULL")
            .HasDatabaseName("IX_merchelloCustomOrderStatuses_Alias_Global");

        builder.HasIndex(x => new { x.StoreId, x.Alias })
            .IsUnique()
            .HasFilter("[StoreId] IS NOT NULL")
            .HasDatabaseName("IX_merchelloCustomOrderStatuses_StoreId_Alias");

        builder.Property(x => x.Name)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(x => x.ColorHex)
            .IsRequired()
            .HasMaxLength(20)
            .HasDefaultValue("#3544B1");

        builder.Property(x => x.MappedOrderStatus)
            .IsRequired()
            .HasDefaultValue(OrderStatus.Pending);

        builder.Property(x => x.SortOrder)
            .IsRequired()
            .HasDefaultValue(0);

        builder.Property(x => x.IsActive)
            .IsRequired()
            .HasDefaultValue(true)
            .ValueGeneratedNever();

        builder.Property(x => x.TriggerEmailTopic)
            .HasMaxLength(100);

        builder.Property(x => x.TriggerWebhookTopic)
            .HasMaxLength(100);

        builder.Property(x => x.DateCreated)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.Property(x => x.DateUpdated)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(x => x.MappedOrderStatus);
        builder.HasIndex(x => new { x.IsActive, x.SortOrder });
    }
}
