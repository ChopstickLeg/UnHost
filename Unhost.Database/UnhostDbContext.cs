using Microsoft.EntityFrameworkCore;
using Unhost.Application.Models.Database;

namespace Unhost.Database;

public sealed class UnhostDbContext(DbContextOptions<UnhostDbContext> options) : DbContext(options)
{
    public const string DefaultConnectionString = "Data Source=unhost.db;Foreign Keys=True";

    public DbSet<OperatorUser> Operators => Set<OperatorUser>();
    public DbSet<InstallationSetup> InstallationSetups => Set<InstallationSetup>();
    public DbSet<LocalSwarm> LocalSwarms => Set<LocalSwarm>();
    public DbSet<SwarmApplication> SwarmApplications => Set<SwarmApplication>();
    public DbSet<SwarmRestart> SwarmRestarts => Set<SwarmRestart>();
    public DbSet<AgentJoinToken> AgentJoinTokens => Set<AgentJoinToken>();
    public DbSet<RemoteAgent> RemoteAgents => Set<RemoteAgent>();
    public DbSet<RegistryCredential> RegistryCredentials => Set<RegistryCredential>();
    public DbSet<ApplicationGitSource> ApplicationGitSources => Set<ApplicationGitSource>();
    public DbSet<GitBuild> GitBuilds => Set<GitBuild>();
    public DbSet<ApplicationDeployment> ApplicationDeployments => Set<ApplicationDeployment>();
    public DbSet<SwarmVolume> SwarmVolumes => Set<SwarmVolume>();
    public DbSet<BackupLocation> BackupLocations => Set<BackupLocation>();
    public DbSet<OperatorUserApiKey> OperatorUserApiKeys => Set<OperatorUserApiKey>();
    public DbSet<GitHubAppConnection> GitHubApps => Set<GitHubAppConnection>();
    public DbSet<GitHubAppInstallation> GitHubAppInstallations => Set<GitHubAppInstallation>();
    public DbSet<GitHubManifestSession> GitHubManifestSessions => Set<GitHubManifestSession>();
    public DbSet<GitHubWebhookDelivery> GitHubWebhookDeliveries => Set<GitHubWebhookDelivery>();
    public DbSet<GitHubWebhookDeliveryDispatch> GitHubWebhookDeliveryDispatches => Set<GitHubWebhookDeliveryDispatch>();
    public DbSet<InternalRegistryConfig> InternalRegistrySettings => Set<InternalRegistryConfig>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<LocalSwarm>(swarm =>
        {
            swarm.ToTable("LocalSwarms");
            swarm.Property(x => x.Id).ValueGeneratedNever();
            swarm.Property(x => x.IsRemote).HasDefaultValue(false);
        });

        modelBuilder.Entity<SwarmApplication>(application =>
        {
            application.ToTable("SwarmApplications");
            application.HasKey(x => new { x.SwarmId, x.Name });
            application.HasOne<LocalSwarm>().WithMany().HasForeignKey(x => x.SwarmId).OnDelete(DeleteBehavior.NoAction);
            application.HasOne<RegistryCredential>().WithMany().HasForeignKey(x => x.RegistryCredentialId).OnDelete(DeleteBehavior.Restrict);
            application.HasOne<RegistryCredential>().WithMany().HasForeignKey(x => x.PreviousRegistryCredentialId).OnDelete(DeleteBehavior.Restrict);
            application.HasOne<RegistryCredential>().WithMany().HasForeignKey(x => x.PendingRegistryCredentialId).OnDelete(DeleteBehavior.Restrict);
            application.HasIndex(x => x.RegistryCredentialId);
            application.HasIndex(x => x.PreviousRegistryCredentialId);
            application.HasIndex(x => x.PendingRegistryCredentialId);
            application.HasIndex(x => new { x.SwarmId, x.IntentId });
            application.HasIndex(x => new { x.SwarmId, x.ServiceId });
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

        modelBuilder.Entity<AgentJoinToken>(token =>
        {
            token.ToTable("AgentJoinTokens");
            token.HasKey(x => x.TokenHash);
            token.Property(x => x.TokenHash).ValueGeneratedNever();
            token.HasIndex(x => x.ClusterId);
        });

        modelBuilder.Entity<RemoteAgent>(agent =>
        {
            agent.ToTable("RemoteAgents");
            agent.HasKey(x => x.ClusterId);
            agent.Property(x => x.ClusterId).ValueGeneratedNever();
            agent.HasIndex(x => x.SwarmId)
                .IsUnique()
                .HasFilter("\"SwarmId\" IS NOT NULL AND \"RevokedAt\" IS NULL");
        });

        modelBuilder.Entity<RegistryCredential>(credential =>
        {
            credential.ToTable("RegistryCredentials");
            credential.HasKey(x => x.Id);
            credential.Property(x => x.Id).ValueGeneratedNever();
            credential.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<ApplicationGitSource>(source =>
        {
            source.ToTable("ApplicationGitSources");
            source.HasKey(x => new { x.SwarmId, x.ApplicationName });
            source.HasOne<LocalSwarm>().WithMany().HasForeignKey(x => x.SwarmId).OnDelete(DeleteBehavior.NoAction);
            source.HasOne<SwarmApplication>().WithOne().HasForeignKey<ApplicationGitSource>(x => new { x.SwarmId, x.ApplicationName }).OnDelete(DeleteBehavior.Cascade);
            source.HasOne<RegistryCredential>().WithMany().HasForeignKey(x => x.RegistryCredentialId).OnDelete(DeleteBehavior.Restrict);
            source.HasOne<GitHubAppConnection>().WithMany().HasForeignKey(x => x.GitHubAppId).OnDelete(DeleteBehavior.Restrict);
            source.Property(x => x.AutoDeployEnabled).HasDefaultValue(false);
            source.Property(x => x.UseInternalRegistry).HasDefaultValue(false);
            source.HasIndex(x => x.RegistryCredentialId);
            source.HasIndex(x => x.GitHubAppId);
            source.HasIndex(x => new { x.GitHubAppId, x.GitHubRepositoryId, x.AutoDeployEnabled });
        });

        modelBuilder.Entity<GitBuild>(build =>
        {
            build.ToTable("GitBuilds");
            build.HasKey(x => x.Id);
            build.Property(x => x.Id).ValueGeneratedNever();
            build.Property(x => x.Trigger).HasDefaultValue("git_deploy");
            build.HasIndex(x => new { x.SwarmId, x.ApplicationName, x.CreatedAt });
            build.HasIndex(x => x.Status);
        });

        modelBuilder.Entity<ApplicationDeployment>(deployment =>
        {
            deployment.ToTable("ApplicationDeployments");
            deployment.HasKey(x => x.Id);
            deployment.Property(x => x.Id).ValueGeneratedNever();
            deployment.HasOne<LocalSwarm>().WithMany().HasForeignKey(x => x.SwarmId).OnDelete(DeleteBehavior.NoAction);
            deployment.HasIndex(x => new { x.SwarmId, x.ApplicationName, x.ConfigVersion }).IsUnique();
            deployment.HasIndex(x => new { x.SwarmId, x.ApplicationName, x.Status, x.ConfigVersion });
            deployment.HasIndex(x => new { x.Status, x.RecoveryStatus });
        });

        modelBuilder.Entity<SwarmVolume>(volume =>
        {
            volume.ToTable("SwarmVolumes");
            volume.HasKey(x => new { x.SwarmId, x.Name });
            volume.HasOne<LocalSwarm>().WithMany().HasForeignKey(x => x.SwarmId).OnDelete(DeleteBehavior.NoAction);
            volume.HasIndex(x => new { x.SwarmId, x.StorageNodeId });
        });

        modelBuilder.Entity<BackupLocation>(location =>
        {
            location.ToTable("BackupLocations");
            location.HasKey(x => x.Id);
            location.Property(x => x.Id).ValueGeneratedNever();
            location.Property(x => x.ForcePathStyle).HasDefaultValue(false);
            location.HasIndex(x => x.Name).IsUnique();
        });

        modelBuilder.Entity<OperatorUserApiKey>(apiKey =>
        {
            apiKey.ToTable("OperatorUserApiKeys");
            apiKey.HasKey(x => x.Id);
            apiKey.Property(x => x.Id).ValueGeneratedNever();
            apiKey.HasOne<OperatorUser>().WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
            apiKey.HasIndex(x => x.KeyHash).IsUnique();
            apiKey.HasIndex(x => x.UserId);
        });

        modelBuilder.Entity<GitHubAppConnection>(app =>
        {
            app.ToTable("GitHubApps");
            app.HasKey(x => x.Id);
            app.Property(x => x.Id).ValueGeneratedNever();
            app.HasIndex(x => x.GitHubAppId).IsUnique();
        });

        modelBuilder.Entity<GitHubAppInstallation>(installation =>
        {
            installation.ToTable("GitHubAppInstallations");
            installation.HasKey(x => x.InstallationId);
            installation.Property(x => x.InstallationId).ValueGeneratedNever();
            installation.HasOne<GitHubAppConnection>()
                .WithMany()
                .HasForeignKey(x => x.GitHubAppConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
            installation.HasIndex(x => x.GitHubAppConnectionId);
        });

        modelBuilder.Entity<GitHubManifestSession>(session =>
        {
            session.ToTable("GitHubManifestSessions");
            session.HasKey(x => x.State);
            session.Property(x => x.State).ValueGeneratedNever();
            session.HasIndex(x => x.ExpiresAt);
        });

        modelBuilder.Entity<GitHubWebhookDelivery>(delivery =>
        {
            delivery.ToTable("GitHubWebhookDeliveries");
            delivery.HasKey(x => x.Id);
            delivery.Property(x => x.Id).ValueGeneratedNever();
            delivery.HasOne<GitHubAppConnection>()
                .WithMany()
                .HasForeignKey(x => x.GitHubAppConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
            delivery.HasIndex(x => new { x.GitHubAppConnectionId, x.DeliveryId }).IsUnique();
            delivery.HasIndex(x => new { x.GitHubAppConnectionId, x.ReceivedAt });
        });

        modelBuilder.Entity<GitHubWebhookDeliveryDispatch>(dispatch =>
        {
            dispatch.ToTable("GitHubWebhookDeliveryDispatches");
            dispatch.HasKey(x => new { x.GitHubAppConnectionId, x.DeliveryId, x.SwarmId, x.ApplicationName });
            dispatch.HasOne<GitHubAppConnection>()
                .WithMany()
                .HasForeignKey(x => x.GitHubAppConnectionId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<InternalRegistryConfig>(settings =>
        {
            settings.ToTable("InternalRegistrySettings", table => table.HasCheckConstraint("CK_InternalRegistrySettings_SingleRow", "Id = 1"));
            settings.HasKey(x => x.Id);
            settings.Property(x => x.Id).ValueGeneratedNever();
            settings.Property(x => x.Enabled).HasDefaultValue(true);
            settings.Property(x => x.LocalPort).HasDefaultValue(5050);
            settings.Property(x => x.ManageCaddyRoute).HasDefaultValue(true);
            settings.Property(x => x.RetentionKeepCount).HasDefaultValue(5);
            settings.Property(x => x.AutoGcEnabled).HasDefaultValue(true);
            settings.Property(x => x.GcIntervalHours).HasDefaultValue(24);
        });
    }
}
