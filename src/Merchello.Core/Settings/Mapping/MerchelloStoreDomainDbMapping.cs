using Merchello.Core.Settings.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Settings.Mapping;

public class MerchelloStoreDomainDbMapping : IEntityTypeConfiguration<MerchelloStoreDomain>
{
    public void Configure(EntityTypeBuilder<MerchelloStoreDomain> builder)
    {
        builder.ToTable("merchelloStoreDomains");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.StoreId).IsRequired();
        builder.Property(x => x.UmbracoRootKey);
        builder.Property(x => x.Hostname).HasMaxLength(255);
        builder.Property(x => x.PathPrefix).HasMaxLength(128);
        builder.Property(x => x.Culture).HasMaxLength(20);
        builder.Property(x => x.IsPrimary).HasDefaultValue(false);

        builder.Property(x => x.DateCreatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        builder.Property(x => x.DateUpdatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasOne(x => x.Store)
            .WithMany(s => s.Domains)
            .HasForeignKey(x => x.StoreId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => x.StoreId);
        builder.HasIndex(x => x.UmbracoRootKey)
            .HasFilter("[UmbracoRootKey] IS NOT NULL");
        builder.HasIndex(x => x.Hostname)
            .HasFilter("[Hostname] IS NOT NULL");
    }
}
