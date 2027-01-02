using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;

namespace Herrick.Dev.Data;

/// <summary>Everything the dashboard shows, in one SQLite file. The user's keys are kept apart, in the settings file.</summary>
public sealed class AppDb(DbContextOptions<AppDb> options) : DbContext(options)
{
    public DbSet<Connection> Connections => Set<Connection>();

    public DbSet<DailyCost> DailyCosts => Set<DailyCost>();

    public DbSet<BalanceReading> Balances => Set<BalanceReading>();

    public DbSet<ReleaseChange> ReleaseChanges => Set<ReleaseChange>();

    public DbSet<DismissedAlert> DismissedAlerts => Set<DismissedAlert>();

    public DbSet<SeenAlert> SeenAlerts => Set<SeenAlert>();

    public DbSet<DismissedResource> DismissedResources => Set<DismissedResource>();

    public DbSet<ClosedCard> ClosedCards => Set<ClosedCard>();

    protected override void ConfigureConventions(ModelConfigurationBuilder builder)
    {
        // SQLite can't compare or sort a DateTimeOffset, so times are stored as numbers that sort.
        builder.Properties<DateTimeOffset>().HaveConversion<DateTimeOffsetToBinaryConverter>();
        builder.Properties<Enum>().HaveConversion<string>();
    }

    protected override void OnModelCreating(ModelBuilder model)
    {
        model.Entity<Connection>(connection =>
        {
            // Settings are always replaced as a whole, so comparing the dictionary itself is enough.
            connection.Property(c => c.Settings).HasConversion(new Json<Dictionary<string, string>>(),
                new ValueComparer<Dictionary<string, string>>(favorStructuralComparisons: false));
            connection.HasIndex(c => new { c.Provider, c.AccountId }).IsUnique();
            // Clearing an account's history deletes its row, which takes everything recorded for it along.
            connection.HasMany<DailyCost>().WithOne().HasForeignKey(c => c.ConnectionId);
            connection.HasMany<BalanceReading>().WithOne().HasForeignKey(b => b.ConnectionId);
            connection.HasMany<ReleaseChange>().WithOne().HasForeignKey(r => r.ConnectionId);
        });
        model.Entity<Snapshot>(snapshot =>
        {
            snapshot.Property(s => s.Data).HasConversion(new Json<SourceData>());
            snapshot.HasIndex(s => new { s.ConnectionId, s.Source }).IsUnique();
        });
        model.Entity<DailyCost>().HasIndex(c => new { c.ConnectionId, c.Date });
        model.Entity<BalanceReading>().HasIndex(b => new { b.ConnectionId, b.At });
        model.Entity<DismissedAlert>().HasKey(dismissed => dismissed.Key);
        model.Entity<SeenAlert>().HasKey(seen => seen.Key);
        // Azure isn't particular about capitals in its IDs.
        model.Entity<DismissedResource>().Property(resource => resource.Id).UseCollation("NOCASE");
        model.Entity<ClosedCard>().HasKey(card => card.Title);
    }

    // States are saved by name, so that adding one later can't change what's stored.
    static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };

    sealed class Json<T>() : ValueConverter<T, string>(
        value => JsonSerializer.Serialize(value, Options), json => JsonSerializer.Deserialize<T>(json, Options));
}
