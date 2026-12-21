using Merchello.Core.ApiKeys.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.ApiKeys.Mapping;

public class CommerceApiKeyDbMapping : IEntityTypeConfiguration<CommerceApiKey>
{
    public void Configure(EntityTypeBuilder<CommerceApiKey> builder)
    {
        builder.ToTable("merchelloCommerceApiKeys");

        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.Property(x => x.StoreId).IsRequired(false);
        builder.HasIndex(x => x.StoreId);

        builder.Property(x => x.Name)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(x => x.Description)
            .HasMaxLength(500);

        builder.Property(x => x.KeyPrefix)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(x => x.KeySalt)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(x => x.KeyHash)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(x => x.PermissionsJson)
            .IsRequired();

        builder.Property(x => x.RateLimitPerMinute)
            .IsRequired()
            .HasDefaultValue(120);

        builder.Property(x => x.AllowedIpCidrsJson)
            .HasMaxLength(2000);

        builder.Property(x => x.LastUsedIpHash)
            .HasMaxLength(64);

        builder.Property(x => x.IsRevoked)
            .IsRequired()
            .HasDefaultValue(false);

        builder.Property(x => x.RevokedByUserName)
            .HasMaxLength(255);

        builder.Property(x => x.CreatedByUserName)
            .HasMaxLength(255);

        builder.Property(x => x.ExpiresAtUtc)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.LastUsedAtUtc)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.RevokedAtUtc)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.DateCreatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.Property(x => x.DateUpdatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(x => x.KeyPrefix).IsUnique();
        builder.HasIndex(x => x.KeyHash).IsUnique();
        builder.HasIndex(x => new { x.IsRevoked, x.ExpiresAtUtc });
    }
}
