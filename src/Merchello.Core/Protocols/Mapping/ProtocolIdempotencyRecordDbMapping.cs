using Merchello.Core.Protocols.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Protocols.Mapping;

/// <summary>
/// EF Core configuration for <see cref="ProtocolIdempotencyRecord"/>.
/// </summary>
public class ProtocolIdempotencyRecordDbMapping : IEntityTypeConfiguration<ProtocolIdempotencyRecord>
{
    public void Configure(EntityTypeBuilder<ProtocolIdempotencyRecord> builder)
    {
        builder.ToTable("merchelloProtocolIdempotencyRecords");

        builder.HasKey(x => x.Id);

        builder.Property(x => x.StoreId).IsRequired(false);
        builder.HasIndex(x => x.StoreId);

        builder.Property(x => x.CompositeKeyHash)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(x => x.Protocol)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(x => x.AgentId)
            .IsRequired()
            .HasMaxLength(512);

        builder.Property(x => x.HttpMethod)
            .IsRequired()
            .HasMaxLength(16);

        builder.Property(x => x.RequestPath)
            .IsRequired()
            .HasMaxLength(512);

        builder.Property(x => x.IdempotencyKey)
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(x => x.RequestBodyHash)
            .IsRequired()
            .HasMaxLength(64);

        builder.Property(x => x.State)
            .IsRequired()
            .HasMaxLength(16);

        builder.Property(x => x.ResponseContentType)
            .HasMaxLength(128);

        builder.HasIndex(x => x.CompositeKeyHash)
            .IsUnique()
            .HasFilter("[StoreId] IS NULL")
            .HasDatabaseName("IX_merchelloProtocolIdempotencyRecords_CompositeKeyHash_Global");

        builder.HasIndex(x => new { x.StoreId, x.CompositeKeyHash })
            .IsUnique()
            .HasFilter("[StoreId] IS NOT NULL")
            .HasDatabaseName("IX_merchelloProtocolIdempotencyRecords_StoreId_CompositeKeyHash");

        builder.HasIndex(x => x.ExpiresAtUtc)
            .HasDatabaseName("IX_merchelloProtocolIdempotencyRecords_ExpiresAtUtc");
    }
}
