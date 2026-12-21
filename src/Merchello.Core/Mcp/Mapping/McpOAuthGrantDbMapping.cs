using Merchello.Core.Mcp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Mcp.Mapping;

public class McpOAuthGrantDbMapping : IEntityTypeConfiguration<McpOAuthGrant>
{
    public void Configure(EntityTypeBuilder<McpOAuthGrant> builder)
    {
        builder.ToTable("merchelloMcpOAuthGrants");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();
        builder.Property(x => x.StoreId).IsRequired(false);
        builder.HasIndex(x => x.StoreId);

        builder.Property(x => x.ClientId)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(x => x.ClientName)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(x => x.UserKey)
            .IsRequired();

        builder.Property(x => x.UserName)
            .IsRequired()
            .HasMaxLength(255);

        builder.Property(x => x.ScopesJson)
            .IsRequired();

        builder.Property(x => x.AccessTokenPrefix)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(x => x.AccessTokenHash)
            .IsRequired()
            .HasMaxLength(128);

        builder.HasIndex(x => x.AccessTokenHash).IsUnique();

        builder.Property(x => x.AccessTokenExpiresAtUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.Property(x => x.RefreshTokenHash)
            .IsRequired()
            .HasMaxLength(128);

        builder.HasIndex(x => x.RefreshTokenHash).IsUnique();

        builder.Property(x => x.PreviousRefreshTokenHash)
            .HasMaxLength(128);

        builder.HasIndex(x => x.PreviousRefreshTokenHash);

        builder.Property(x => x.RotatedRefreshTokenHashesJson)
            .IsRequired(false);

        builder.Property(x => x.RefreshTokenExpiresAtUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.Property(x => x.RateLimitPerMinute)
            .HasDefaultValue(60);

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

        builder.Property(x => x.RevokedReason)
            .HasMaxLength(256);

        builder.Property(x => x.DateCreatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.Property(x => x.DateUpdatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(x => x.ClientId);
        builder.HasIndex(x => x.UserKey);
        builder.HasIndex(x => x.RevokedAtUtc);
    }
}
