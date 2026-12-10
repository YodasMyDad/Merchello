using Merchello.Core.Protocols.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Protocols.Mapping;

/// <summary>
/// EF Core configuration for <see cref="ProtocolSession"/>.
/// </summary>
public class ProtocolSessionDbMapping : IEntityTypeConfiguration<ProtocolSession>
{
    public void Configure(EntityTypeBuilder<ProtocolSession> builder)
    {
        builder.ToTable("merchelloProtocolSessions");

        builder.HasKey(x => x.Id);

        builder.Property(x => x.StoreId)
            .IsRequired(false);

        builder.Property(x => x.Protocol)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(x => x.SessionType)
            .IsRequired()
            .HasMaxLength(16);

        builder.Property(x => x.AgentId)
            .IsRequired()
            .HasMaxLength(512);

        builder.Property(x => x.ProfileUri)
            .HasMaxLength(2048);

        builder.Property(x => x.Status)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(x => x.StateJson)
            .IsRequired();

        builder.Property(x => x.ConcurrencyStamp)
            .IsRequired()
            .HasMaxLength(36)
            .IsConcurrencyToken();

        builder.HasIndex(x => x.StoreId)
            .HasDatabaseName("IX_merchelloProtocolSessions_StoreId");

        builder.HasIndex(x => x.AgentId)
            .HasDatabaseName("IX_merchelloProtocolSessions_AgentId");

        builder.HasIndex(x => x.LinkedCartId)
            .HasDatabaseName("IX_merchelloProtocolSessions_LinkedCartId");

        builder.HasIndex(x => x.InvoiceId)
            .HasDatabaseName("IX_merchelloProtocolSessions_InvoiceId");

        builder.HasIndex(x => x.ExpiresAtUtc)
            .HasDatabaseName("IX_merchelloProtocolSessions_ExpiresAtUtc");
    }
}
