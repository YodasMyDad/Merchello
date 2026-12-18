using Merchello.Core.Seo.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Seo.Mapping;

public class ProductUrlHistoryDbMapping : IEntityTypeConfiguration<ProductUrlHistory>
{
    public void Configure(EntityTypeBuilder<ProductUrlHistory> builder)
    {
        builder.ToTable("merchelloProductUrlHistory");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.Property(x => x.ProductRootId).IsRequired();
        builder.Property(x => x.ProductId).IsRequired(false);
        builder.Property(x => x.Culture).HasMaxLength(20).IsRequired(false);
        builder.Property(x => x.PreviousPath).IsRequired().HasMaxLength(800);
        builder.Property(x => x.NewPath).IsRequired().HasMaxLength(800);

        builder.Property(x => x.ChangeKind)
            .IsRequired()
            .HasDefaultValue(ProductUrlChangeKind.RootUrl)
            .HasSentinel((ProductUrlChangeKind)(-1));

        builder.Property(x => x.Resolution)
            .IsRequired()
            .HasDefaultValue(ProductUrlChangeResolution.Pending)
            .HasSentinel((ProductUrlChangeResolution)(-1));

        builder.Property(x => x.UrlRedirectId).IsRequired(false);
        builder.Property(x => x.ChangedBy).HasMaxLength(255).IsRequired(false);
        builder.Property(x => x.ResolvedBy).HasMaxLength(255).IsRequired(false);

        builder.Property(x => x.DateChangedUtc)
            .IsRequired()
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.Property(x => x.ResolvedAtUtc)
            .IsRequired(false)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.HasOne(x => x.ProductRoot)
            .WithMany()
            .HasForeignKey(x => x.ProductRootId)
            .OnDelete(DeleteBehavior.Cascade);

        // Use NoAction (instead of SetNull) to avoid SQL Server Msg 1785 multiple cascade paths
        // alongside ProductRoot -> ProductUrlHistory (Cascade) and ProductRoot -> UrlRedirect (SetNull).
        // UrlRedirectService.DeleteRedirectAsync clears UrlRedirectId explicitly before deleting a redirect.
        builder.HasOne(x => x.UrlRedirect)
            .WithMany()
            .HasForeignKey(x => x.UrlRedirectId)
            .OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(x => x.ProductRootId);
        builder.HasIndex(x => new { x.ProductRootId, x.Resolution });
        builder.HasIndex(x => x.Resolution);
        builder.HasIndex(x => x.UrlRedirectId);
        builder.HasIndex(x => x.DateChangedUtc);
    }
}
