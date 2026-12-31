using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Godwoven.Persistence;

public sealed class GodwovenDb : DbContext
{
    public GodwovenDb(DbContextOptions<GodwovenDb> options) : base(options) { }

    public DbSet<PlayerRow> Players => Set<PlayerRow>();
    public DbSet<MatchRow> Matches => Set<MatchRow>();
    public DbSet<MatchEventRow> MatchEvents => Set<MatchEventRow>();
    public DbSet<DeckRow> Decks => Set<DeckRow>();
    public DbSet<LoginRow> Logins => Set<LoginRow>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<PlayerRow>(entity =>
        {
            entity.ToTable("players");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(64);
            entity.Property(row => row.DisplayName).HasMaxLength(64).IsRequired();
            entity.Property(row => row.Rating).IsRequired();
            entity.Property(row => row.CreatedAt).IsRequired();
            entity.Property(row => row.UpdatedAt).IsRequired();
        });

        modelBuilder.Entity<MatchRow>(entity =>
        {
            entity.ToTable("matches");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(64);
            entity.Property(row => row.Mode).HasMaxLength(16).IsRequired();
            entity.Property(row => row.PlayerAId).HasMaxLength(64).IsRequired();
            entity.Property(row => row.PlayerBId).HasMaxLength(64).IsRequired();
            entity.Property(row => row.PlayerAName).HasMaxLength(64).IsRequired();
            entity.Property(row => row.PlayerBName).HasMaxLength(64).IsRequired();
            entity.Property(row => row.Catalog).HasMaxLength(64).IsRequired();
            entity.Property(row => row.FactionA).HasMaxLength(32).IsRequired();
            entity.Property(row => row.FactionB).HasMaxLength(32).IsRequired();
            entity.Property(row => row.Outcome).HasMaxLength(32).IsRequired();
            entity.Property(row => row.WinnerSeat).HasMaxLength(8);
            entity.Property(row => row.Reason).HasMaxLength(128).IsRequired();
            entity.HasIndex(row => new { row.PlayerAId, row.StartedAt });
            entity.HasIndex(row => new { row.PlayerBId, row.StartedAt });
            entity.HasIndex(row => new { row.Mode, row.StartedAt });
            entity.HasIndex(row => row.EndedAt);
            entity.HasOne<PlayerRow>().WithMany().HasForeignKey(row => row.PlayerAId).OnDelete(DeleteBehavior.Restrict);
            entity.HasOne<PlayerRow>().WithMany().HasForeignKey(row => row.PlayerBId).OnDelete(DeleteBehavior.Restrict);
        });

        modelBuilder.Entity<MatchEventRow>(entity =>
        {
            entity.ToTable("match_events");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).UseIdentityAlwaysColumn();
            entity.Property(row => row.MatchId).HasMaxLength(64).IsRequired();
            entity.Property(row => row.Type).HasMaxLength(64).IsRequired();
            entity.Property(row => row.PayloadJson).HasColumnType("jsonb").IsRequired();
            entity.HasIndex(row => new { row.MatchId, row.Seq }).IsUnique();
            entity.HasOne<MatchRow>().WithMany().HasForeignKey(row => row.MatchId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<DeckRow>(entity =>
        {
            entity.ToTable("decks");
            entity.HasKey(row => row.Id);
            entity.Property(row => row.Id).HasMaxLength(32);
            entity.Property(row => row.PlayerId).HasMaxLength(64).IsRequired();
            entity.Property(row => row.Name).HasMaxLength(64).IsRequired();
            entity.Property(row => row.Faction).HasMaxLength(32).IsRequired();
            entity.Property(row => row.Offense).HasMaxLength(32).IsRequired();
            entity.Property(row => row.Defense).HasMaxLength(32).IsRequired();
            entity.Property(row => row.Cards).IsRequired();
            entity.Property(row => row.CreatedAt).IsRequired();
            entity.Property(row => row.UpdatedAt).IsRequired();
            entity.HasIndex(row => new { row.PlayerId, row.CreatedAt });
            entity.HasOne<PlayerRow>().WithMany().HasForeignKey(row => row.PlayerId).OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<LoginRow>(entity =>
        {
            entity.ToTable("logins");
            entity.HasKey(row => new { row.Provider, row.Subject });
            entity.Property(row => row.Provider).HasMaxLength(16);
            entity.Property(row => row.Subject).HasMaxLength(255);
            entity.Property(row => row.PlayerId).HasMaxLength(64).IsRequired();
            entity.Property(row => row.CreatedAt).IsRequired();
            entity.HasIndex(row => new { row.PlayerId, row.Provider }).IsUnique();
            entity.HasOne<PlayerRow>().WithMany().HasForeignKey(row => row.PlayerId).OnDelete(DeleteBehavior.Cascade);
        });
    }
}

public sealed class GodwovenDbFactory : IDesignTimeDbContextFactory<GodwovenDb>
{
    public GodwovenDb CreateDbContext(string[] args)
    {
        var options = new DbContextOptionsBuilder<GodwovenDb>()
            .UseNpgsql("Host=localhost;Port=5432;Database=godwoven;Username=godwoven;Password=godwoven")
            .Options;
        return new GodwovenDb(options);
    }
}
