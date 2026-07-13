using Microsoft.EntityFrameworkCore;
using PerfLab.Core.Contracts;

namespace PerfLab.Core.Data;

/// <summary>Shared mapping so every DbContext variant models the schema identically.</summary>
internal static class EventModelConfig
{
    public static void Apply(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<User>(e =>
        {
            e.ToTable("users");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Name).HasColumnName("name");
            e.Property(x => x.Email).HasColumnName("email");
            e.Property(x => x.SignupDate).HasColumnName("signup_date");
        });

        modelBuilder.Entity<EventType>(e =>
        {
            e.ToTable("event_types");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Code).HasColumnName("code");
            e.Property(x => x.Description).HasColumnName("description");
        });

        modelBuilder.Entity<Campaign>(e =>
        {
            e.ToTable("campaigns");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Name).HasColumnName("name");
            e.Property(x => x.Channel).HasColumnName("channel");
            e.Property(x => x.Budget).HasColumnName("budget").HasColumnType("numeric(14,2)");
        });

        modelBuilder.Entity<Device>(e =>
        {
            e.ToTable("devices");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Os).HasColumnName("os");
            e.Property(x => x.Browser).HasColumnName("browser");
            e.Property(x => x.FormFactor).HasColumnName("form_factor");
        });

        modelBuilder.Entity<Tag>(e =>
        {
            e.ToTable("tags");
            e.HasKey(x => x.Id);
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
            e.Property(x => x.Name).HasColumnName("name");
        });

        modelBuilder.Entity<Event>(e =>
        {
            e.ToTable("events");
            e.HasKey(x => x.Id);

            // hot scalar columns
            e.Property(x => x.Id).HasColumnName("id").ValueGeneratedOnAdd();
            e.Property(x => x.UserId).HasColumnName("user_id");
            e.Property(x => x.EventTypeId).HasColumnName("event_type_id");
            e.Property(x => x.CampaignId).HasColumnName("campaign_id");
            e.Property(x => x.DeviceId).HasColumnName("device_id");
            e.Property(x => x.Amount).HasColumnName("amount").HasColumnType("numeric(12,2)");
            e.Property(x => x.Region).HasColumnName("region");
            e.Property(x => x.CreatedAt).HasColumnName("created_at");

            // cold columns
            e.Property(x => x.SessionId).HasColumnName("session_id");
            e.Property(x => x.IpAddress).HasColumnName("ip_address");
            e.Property(x => x.UserAgent).HasColumnName("user_agent");
            e.Property(x => x.Referrer).HasColumnName("referrer");
            e.Property(x => x.Payload).HasColumnName("payload").HasColumnType("jsonb");

            // one-to-many relations
            e.HasOne(x => x.User).WithMany(u => u.Events).HasForeignKey(x => x.UserId);
            e.HasOne(x => x.EventTypeRef).WithMany(t => t.Events).HasForeignKey(x => x.EventTypeId);
            e.HasOne(x => x.Campaign).WithMany(c => c.Events).HasForeignKey(x => x.CampaignId);
            e.HasOne(x => x.Device).WithMany(d => d.Events).HasForeignKey(x => x.DeviceId);

            // many-to-many via event_tags
            e.HasMany(x => x.Tags).WithMany(t => t.Events)
                .UsingEntity(
                    "event_tags",
                    r => r.HasOne(typeof(Tag)).WithMany().HasForeignKey("tag_id").HasPrincipalKey(nameof(Tag.Id)),
                    l => l.HasOne(typeof(Event)).WithMany().HasForeignKey("event_id").HasPrincipalKey(nameof(Event.Id)),
                    j => j.HasKey("event_id", "tag_id"));
        });
    }

    /// <summary>
    /// Registers <see cref="EventDto"/> as a KEYLESS read model so v3 can materialize the joined,
    /// tag-aggregated result of a raw row-value keyset query straight into DTOs — no tracking, no
    /// full-entity loads. Column names match the SQL the repository emits (<c>array_agg</c> aliased
    /// as <c>tags</c>, mapped to <c>string[]</c>).
    /// </summary>
    public static void ApplyReadModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<EventDto>(dto =>
        {
            dto.HasNoKey();
            dto.ToView(null);
            dto.Property(x => x.Id).HasColumnName("id");
            dto.Property(x => x.UserId).HasColumnName("user_id");
            dto.Property(x => x.UserName).HasColumnName("user_name");
            dto.Property(x => x.EventTypeId).HasColumnName("event_type_id");
            dto.Property(x => x.EventTypeCode).HasColumnName("event_type_code");
            dto.Property(x => x.Amount).HasColumnName("amount");
            dto.Property(x => x.Region).HasColumnName("region");
            dto.Property(x => x.CampaignId).HasColumnName("campaign_id");
            dto.Property(x => x.CampaignName).HasColumnName("campaign_name");
            dto.Property(x => x.DeviceOs).HasColumnName("device_os");
            dto.Property(x => x.Tags).HasColumnName("tags");
            dto.Property(x => x.CreatedAt).HasColumnName("created_at");
        });
    }
}
