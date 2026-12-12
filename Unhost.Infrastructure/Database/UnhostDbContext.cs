using Microsoft.EntityFrameworkCore;
using Unhost.Application.Models.Database;

namespace Unhost.Infrastructure.Database;

public sealed class UnhostDbContext(DbContextOptions<UnhostDbContext> options) : DbContext(options)
{
    public const string DefaultConnectionString = "Data Source=unhost.db;Foreign Keys=True";

    public DbSet<OperatorUser> Operators => Set<OperatorUser>();
    public DbSet<InstallationSetup> InstallationSetups => Set<InstallationSetup>();
    public DbSet<LocalSwarm> LocalSwarms => Set<LocalSwarm>();
    public DbSet<SwarmApplication> SwarmApplications => Set<SwarmApplication>();
    public DbSet<SwarmRestart> SwarmRestarts => Set<SwarmRestart>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LocalSwarm>(swarm =>
        {
            swarm.ToTable("LocalSwarms");
            swarm.Property(x => x.Id).ValueGeneratedNever();
        });

        modelBuilder.Entity<SwarmApplication>(application =>
        {
            application.ToTable("SwarmApplications");
            application.HasKey(x => new { x.SwarmId, x.Name });
            application.HasOne<LocalSwarm>().WithMany().HasForeignKey(x => x.SwarmId).OnDelete(DeleteBehavior.NoAction);
        });

        modelBuilder.Entity<SwarmRestart>(restart =>
        {
            restart.ToTable("SwarmRestarts");
            restart.HasKey(x => new { x.SwarmId, x.ServiceId, x.RequestKey });
            restart.Property(x => x.ForceUpdate).HasConversion<string>();
        });

        modelBuilder.Entity<OperatorUser>(user =>
        {
            user.ToTable("AspNetUsers");
            // Public properties avoid invalid generated field accessor names for IdentityUser<string>.
            user.UsePropertyAccessMode(PropertyAccessMode.Property);
            user.HasIndex(x => x.NormalizedUserName).IsUnique().HasDatabaseName("UserNameIndex");
            user.HasIndex(x => x.NormalizedEmail).IsUnique().HasDatabaseName("EmailIndex");
            user.Property(x => x.ConcurrencyStamp).IsConcurrencyToken();
        });

        modelBuilder.Entity<InstallationSetup>(setup =>
        {
            setup.ToTable("InstallationSetup", table => table.HasCheckConstraint("CK_InstallationSetup_SingleRow", "Id = 1"));
            setup.Property(x => x.Id).ValueGeneratedNever();
        });
    }
}
