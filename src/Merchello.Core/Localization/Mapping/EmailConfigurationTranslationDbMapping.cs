using Merchello.Core.Localization.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Localization.Mapping;

public class EmailConfigurationTranslationDbMapping : IEntityTypeConfiguration<EmailConfigurationTranslation>
{
    public void Configure(EntityTypeBuilder<EmailConfigurationTranslation> builder)
    {
        builder.ToTable("merchelloEmailConfigurationTranslations");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.Culture).IsRequired().HasMaxLength(20);
        builder.Property(x => x.SubjectExpression).HasMaxLength(500);
        builder.Property(x => x.TemplatePath).HasMaxLength(500);
        builder.Property(x => x.DateUpdatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(x => new { x.EmailConfigurationId, x.Culture }).IsUnique();

        builder.HasOne(x => x.EmailConfiguration)
            .WithMany()
            .HasForeignKey(x => x.EmailConfigurationId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
