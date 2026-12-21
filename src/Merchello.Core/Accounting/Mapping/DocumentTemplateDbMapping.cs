using Merchello.Core.Accounting.Models;
using Merchello.Core.Shared.Extensions;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Accounting.Mapping;

public class DocumentTemplateDbMapping : IEntityTypeConfiguration<DocumentTemplate>
{
    public void Configure(EntityTypeBuilder<DocumentTemplate> builder)
    {
        builder.ToTable("merchelloDocumentTemplates");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.Property(x => x.StoreId).IsRequired(false);

        builder.Property(x => x.TemplateType)
            .IsRequired()
            .HasDefaultValue(DocumentTemplateType.Print);

        builder.Property(x => x.EntityType)
            .IsRequired()
            .HasDefaultValue(DocumentEntityType.Invoice);

        builder.Property(x => x.Alias)
            .IsRequired()
            .HasMaxLength(100);

        builder.HasIndex(x => x.Alias)
            .IsUnique()
            .HasFilter("[StoreId] IS NULL")
            .HasDatabaseName("IX_merchelloDocumentTemplates_Alias_Global");

        builder.HasIndex(x => new { x.StoreId, x.Alias })
            .IsUnique()
            .HasFilter("[StoreId] IS NOT NULL")
            .HasDatabaseName("IX_merchelloDocumentTemplates_StoreId_Alias");

        builder.Property(x => x.Name)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(x => x.Description)
            .HasMaxLength(500);

        builder.Property(x => x.ViewPath)
            .HasMaxLength(500);

        builder.Property(x => x.TemplateContent);

        builder.Property(x => x.PdfSettings)
            .HasColumnName("PdfSettingsJson")
            .IsRequired(false)
            .ToNullableJsonConversion(null);

        builder.Property(x => x.OutputFormat)
            .IsRequired()
            .HasDefaultValue(DocumentOutputFormat.Pdf);

        builder.Property(x => x.IsDefault)
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(x => x.IsEnabled)
            .IsRequired()
            .HasDefaultValue(true)
            .ValueGeneratedNever();

        builder.Property(x => x.SortOrder)
            .IsRequired()
            .HasDefaultValue(0);

        builder.Property(x => x.DateCreated)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.Property(x => x.DateUpdated)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(x => x.StoreId);
        builder.HasIndex(x => new { x.TemplateType, x.EntityType, x.IsEnabled, x.SortOrder });
    }
}
