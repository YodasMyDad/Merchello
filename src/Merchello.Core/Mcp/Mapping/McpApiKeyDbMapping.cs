using Merchello.Core.Mcp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Mcp.Mapping;

public class McpApiKeyDbMapping : IEntityTypeConfiguration<McpApiKey>
{
    public void Configure(EntityTypeBuilder<McpApiKey> builder)
    {
        builder.ToTable("merchelloMcpApiKeys");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();
        builder.Property(x => x.StoreId).IsRequired(false);
        builder.HasIndex(x => x.StoreId);

        builder.Property(x => x.Name)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(x => x.KeyPrefix)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(x => x.KeyHash)
            .IsRequired()
            .HasMaxLength(128);

        builder.HasIndex(x => x.KeyHash).IsUnique();

        builder.Property(x => x.UserKey)
            .IsRequired();

        builder.Property(x => x.UserName)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(x => x.ScopesJson)
            .IsRequired();

        builder.Property(x => x.RateLimitPerMinute)
            .HasDefaultValue(60);

        builder.Property(x => x.ExpiresAtUtc)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.LastUsedAtUtc)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.LastUsedIpHash)
            .HasMaxLength(128);

        builder.Property(x => x.RevokedAtUtc)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.DateCreatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(x => x.UserKey);
        builder.HasIndex(x => x.RevokedAtUtc);
    }
}
