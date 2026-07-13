using Microsoft.EntityFrameworkCore;

namespace PerfLab.Core.Data;

/// <summary>
/// v3 context. Registered as a <b>pooled</b> DbContext factory over a tuned connection string
/// (server-side auto-prepared statements). A separate type on purpose, so the baseline/v2
/// path keeps using the plain, un-pooled <see cref="AppDbContext"/> and the comparison stays honest.
///
/// It also maps the keyless <see cref="Contracts.EventDto"/> read model, so v3 can run a raw
/// joined + tag-aggregated row-value keyset query straight into DTOs.
/// </summary>
public sealed class TunedDbContext(DbContextOptions<TunedDbContext> options) : DbContext(options)
{
    public DbSet<Event> Events => Set<Event>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        EventModelConfig.Apply(modelBuilder);
        EventModelConfig.ApplyReadModel(modelBuilder);
    }
}
