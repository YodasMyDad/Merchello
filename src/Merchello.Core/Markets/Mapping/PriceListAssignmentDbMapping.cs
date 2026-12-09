using Merchello.Core.Markets.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Markets.Mapping;

public class PriceListAssignmentDbMapping : IEntityTypeConfiguration<PriceListAssignment>
{
    public void Configure(EntityTypeBuilder<PriceListAssignment> builder)
    {
        builder.ToTable("merchelloPriceListAssignments");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.AssignmentType).HasDefaultValue(PriceListAssignmentType.Market);
        builder.Property(x => x.MemberGroupName).HasMaxLength(200);

        builder.HasIndex(x => x.PriceListId);
        builder.HasIndex(x => x.MarketId).HasFilter("[MarketId] IS NOT NULL");
        builder.HasIndex(x => x.CustomerSegmentId).HasFilter("[CustomerSegmentId] IS NOT NULL");
        builder.HasIndex(x => x.MemberGroupKey).HasFilter("[MemberGroupKey] IS NOT NULL");

        builder.HasOne(x => x.PriceList)
            .WithMany(pl => pl.Assignments)
            .HasForeignKey(x => x.PriceListId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
