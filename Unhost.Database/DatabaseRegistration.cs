using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Unhost.Application;

namespace Unhost.Database;

public static class DatabaseRegistration
{
    public static string AddUnhostDatabase(this IServiceCollection services, string dataDirectory)
    {
        var connectionString = new SqliteConnectionStringBuilder(UnhostDbContext.DefaultConnectionString)
        {
            DataSource = Path.Combine(dataDirectory, "unhost.db")
        }.ToString();

        services.AddDbContext<UnhostDbContext>(options => options.UseSqlite(connectionString));
        services.AddScoped<FirstRunSetup>();
        services.AddScoped<EfOperatorStore>();
        services.AddScoped<ILocalSwarmStore, LocalSwarmStore>();
        services.AddScoped<ISwarmApplicationStore, SwarmApplicationStore>();
        services.AddScoped<IAgentEnrollmentStore, AgentEnrollmentStore>();
        services.AddScoped<IRegistryCredentialStore, RegistryCredentialStore>();
        services.AddScoped<IGitBuildStore, GitBuildStore>();
        services.AddScoped<IApplicationDeploymentStore, ApplicationDeploymentStore>();
        services.AddScoped<ISwarmVolumeStore, SwarmVolumeStore>();
        services.AddScoped<IBackupLocationStore, BackupLocationStore>();
        return connectionString;
    }
}
