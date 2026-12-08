using Merchello.Core.Mcp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Mcp.Mapping;

public class McpOAuthClientDbMapping : IEntityTypeConfiguration<McpOAuthClient>
{
    public void Configure(EntityTypeBuilder<McpOAuthClient> builder)
    {
        builder.ToTable("merchelloMcpOAuthClients");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();

        builder.Property(x => x.ClientId)
            .IsRequired()
            .HasMaxLength(128);

        builder.HasIndex(x => x.ClientId).IsUnique();

        builder.Property(x => x.ClientSecretHash)
            .HasMaxLength(128);

        builder.Property(x => x.ClientName)
            .IsRequired()
            .HasMaxLength(200);

        builder.Property(x => x.RedirectUrisJson)
            .IsRequired();

        builder.Property(x => x.TokenEndpointAuthMethod)
            .IsRequired()
            .HasMaxLength(64)
            .HasDefaultValue("none");

        builder.Property(x => x.RegisteredIpHash)
            .HasMaxLength(128);

        builder.Property(x => x.DateCreatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));
    }
}
