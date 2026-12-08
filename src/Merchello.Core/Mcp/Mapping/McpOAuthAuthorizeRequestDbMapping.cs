using Merchello.Core.Mcp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Mcp.Mapping;

public class McpOAuthAuthorizeRequestDbMapping : IEntityTypeConfiguration<McpOAuthAuthorizeRequest>
{
    public void Configure(EntityTypeBuilder<McpOAuthAuthorizeRequest> builder)
    {
        builder.ToTable("merchelloMcpOAuthAuthorizeRequests");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.Property(x => x.ClientId)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(x => x.ClientName)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(x => x.RedirectUri)
            .IsRequired()
            .HasMaxLength(2000);

        builder.Property(x => x.CodeChallenge)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(x => x.CodeChallengeMethod)
            .IsRequired()
            .HasMaxLength(16)
            .HasDefaultValue("S256");

        builder.Property(x => x.State)
            .HasMaxLength(1024);

        builder.Property(x => x.RequestedScopesJson)
            .IsRequired();

        builder.Property(x => x.IncludeWriteProposals)
            .HasDefaultValue(false);

        builder.Property(x => x.ExpiresAtUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.Property(x => x.ConsumedAtUtc)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.DateCreatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(x => x.ClientId);
        builder.HasIndex(x => x.ExpiresAtUtc);
    }
}
