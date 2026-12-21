using Merchello.Core.Seo.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Seo.Mapping;

public class UrlRedirectDbMapping : IEntityTypeConfiguration<UrlRedirect>
{
    public void Configure(EntityTypeBuilder<UrlRedirect> builder)
    {
        builder.ToTable("merchelloUrlRedirects");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.Property(x => x.StoreId).IsRequired(false);
        builder.Property(x => x.Culture).HasMaxLength(20).IsRequired(false);
        builder.Property(x => x.CultureKey).IsRequired().HasMaxLength(20).HasDefaultValue("");
        builder.Property(x => x.SourcePath).IsRequired().HasMaxLength(800);
        builder.Property(x => x.TargetPath).IsRequired().HasMaxLength(800);
        builder.Property(x => x.StatusCode).IsRequired().HasDefaultValue(301);
        builder.Property(x => x.ProductRootId).IsRequired(false);
        builder.Property(x => x.IsFromHistory).IsRequired().HasDefaultValue(false);
        builder.Property(x => x.CreatedBy).HasMaxLength(255).IsRequired(false);

        builder.Property(x => x.DateCreatedUtc)
            .IsRequired()
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
        builder.Property(x => x.DateUpdatedUtc)
            .IsRequired()
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasOne(x => x.ProductRoot)
            .WithMany()
            .HasForeignKey(x => x.ProductRootId)
            .OnDelete(DeleteBehavior.SetNull);

        builder.HasIndex(x => x.StoreId);
        builder.HasIndex(x => x.ProductRootId);
        builder.HasIndex(x => x.TargetPath);

        // Paired filtered unique indexes for nullable StoreId (SQLite + SQL Server parity)
        builder.HasIndex(x => new { x.CultureKey, x.SourcePath })
            .IsUnique()
            .HasFilter("[StoreId] IS NULL")
            .HasDatabaseName("IX_merchelloUrlRedirects_CultureKey_SourcePath_Global");

        builder.HasIndex(x => new { x.StoreId, x.CultureKey, x.SourcePath })
            .IsUnique()
            .HasFilter("[StoreId] IS NOT NULL")
            .HasDatabaseName("IX_merchelloUrlRedirects_StoreId_CultureKey_SourcePath");
    }
}
