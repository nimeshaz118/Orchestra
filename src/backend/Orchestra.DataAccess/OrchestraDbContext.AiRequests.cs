using Microsoft.EntityFrameworkCore;
using Orchestra.Api.Models.Entities;

namespace Orchestra.Api.Data;

public partial class OrchestraDbContext
{
    private static void ConfigureAiRequestCancellation(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<AiRequest>()
            .Property(x => x.CancellationRequestedAt).HasColumnName("cancellation_requested_at");
    }
}
