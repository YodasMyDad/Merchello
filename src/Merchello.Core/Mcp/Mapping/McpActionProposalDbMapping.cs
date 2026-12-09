using Merchello.Core.Mcp.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Mcp.Mapping;

public class McpActionProposalDbMapping : IEntityTypeConfiguration<McpActionProposal>
{
    public void Configure(EntityTypeBuilder<McpActionProposal> builder)
    {
        builder.ToTable("merchelloMcpActionProposals");
        builder.HasKey(x => x.Id);
        builder.Property(x => x.Id).IsRequired();
        builder.Property(x => x.StoreId).IsRequired(false);
        builder.HasIndex(x => x.StoreId);

        builder.Property(x => x.ActionKind)
            .IsRequired();

        builder.Property(x => x.Mode)
            .HasDefaultValue(McpProposalMode.DirectExecute);

        builder.Property(x => x.Status)
            .HasDefaultValue(McpProposalStatus.Pending);

        builder.Property(x => x.Title)
            .IsRequired()
            .HasMaxLength(300);

        builder.Property(x => x.Summary)
            .IsRequired()
            .HasMaxLength(2000);

        builder.Property(x => x.PayloadJson);

        builder.Property(x => x.PreviewJson);

        builder.Property(x => x.TargetIdsJson)
            .IsRequired()
            .HasDefaultValue("[]");

        builder.Property(x => x.AffectedCount)
            .HasDefaultValue(0);

        builder.Property(x => x.SnapshotHash)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(x => x.ConfirmationPhrase)
            .HasMaxLength(200);

        builder.Property(x => x.RequiresTypedConfirm)
            .HasDefaultValue(false);

        builder.Property(x => x.RequiredPermissionsJson)
            .IsRequired()
            .HasDefaultValue("[]");

        builder.Property(x => x.ReviewPath)
            .IsRequired()
            .HasMaxLength(500);

        builder.Property(x => x.CredentialKind)
            .IsRequired()
            .HasMaxLength(32);

        builder.Property(x => x.CredentialId)
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(x => x.CreatedByUserName)
            .HasMaxLength(255);

        builder.Property(x => x.ConfirmedByUserName)
            .HasMaxLength(255);

        builder.Property(x => x.ConfirmedAtUtc)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.ExecutedAtUtc)
            .HasConversion(
                v => v,
                v => v.HasValue ? DateTime.SpecifyKind(v.Value, DateTimeKind.Utc) : null);

        builder.Property(x => x.ResultJson);

        builder.Property(x => x.ErrorCode)
            .HasMaxLength(100);

        builder.Property(x => x.ExpiresAtUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.Property(x => x.DateCreatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.Property(x => x.DateUpdatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasIndex(x => x.Status);
        builder.HasIndex(x => x.ExpiresAtUtc);
        builder.HasIndex(x => new { x.Status, x.ExpiresAtUtc });
        builder.HasIndex(x => x.ActionKind);
        builder.HasIndex(x => x.DateCreatedUtc);
        builder.HasIndex(x => x.ExecutedAtUtc);
    }
}
