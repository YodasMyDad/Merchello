using Merchello.Core.Reviews.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Merchello.Core.Reviews.Mapping;

public class ReviewVoteDbMapping : IEntityTypeConfiguration<ReviewVote>
{
    public void Configure(EntityTypeBuilder<ReviewVote> builder)
    {
        builder.ToTable("merchelloReviewVotes");
        builder.HasKey(x => x.Id);

        builder.Property(x => x.ReviewId).IsRequired();
        builder.Property(x => x.VoterHash).IsRequired().HasMaxLength(128);
        builder.Property(x => x.IsHelpful).IsRequired();
        builder.Property(x => x.DateCreatedUtc)
            .HasConversion(v => v, v => DateTime.SpecifyKind(v, DateTimeKind.Utc));

        builder.HasOne(x => x.Review)
            .WithMany(r => r.Votes)
            .HasForeignKey(x => x.ReviewId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(x => new { x.ReviewId, x.VoterHash })
            .IsUnique()
            .HasDatabaseName("IX_merchelloReviewVotes_ReviewId_VoterHash");
    }
}
