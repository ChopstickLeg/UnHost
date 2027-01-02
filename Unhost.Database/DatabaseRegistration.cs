using System.Data.Common;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Unhost.Application;

namespace Unhost.Database;

public static class DatabaseRegistration
{
    private static readonly SqliteConnectionPragmaInterceptor PragmaInterceptor = new();

    public static string AddUnhostDatabase(this IServiceCollection services, string dataDirectory)
    {
        var connectionString = new SqliteConnectionStringBuilder(UnhostDbContext.DefaultConnectionString)
        {
            DataSource = Path.Combine(dataDirectory, "unhost.db"),
            DefaultTimeout = 5
        }.ToString();

        services.AddDbContextPool<UnhostDbContext>(options => options
            .UseSqlite(connectionString)
            .AddInterceptors(PragmaInterceptor));
        services.AddScoped<FirstRunSetup>();
        services.AddScoped<EfOperatorStore>();
        services.AddScoped<ILocalSwarmStore, LocalSwarmStore>();
        services.AddScoped<ISwarmApplicationStore, SwarmApplicationStore>();
        services.AddScoped<IAgentEnrollmentStore, AgentEnrollmentStore>();
        services.AddScoped<IRegistryCredentialStore, RegistryCredentialStore>();
        services.AddScoped<IInternalRegistryStore, InternalRegistryStore>();
        services.AddScoped<IGitBuildStore, GitBuildStore>();
        services.AddScoped<IGitHubStore, GitHubStore>();
        services.AddScoped<IApplicationDeploymentStore, ApplicationDeploymentStore>();
        services.AddScoped<ISwarmVolumeStore, SwarmVolumeStore>();
        services.AddScoped<IBackupLocationStore, BackupLocationStore>();
        services.AddScoped<IOperatorApiKeyStore, OperatorApiKeyStore>();
        return connectionString;
    }

    private sealed class SqliteConnectionPragmaInterceptor : DbConnectionInterceptor
    {
        public override void ConnectionOpened(DbConnection connection, ConnectionEndEventData eventData)
        {
            ApplyPragmas(connection);
        }

        public override async Task ConnectionOpenedAsync(
            DbConnection connection,
            ConnectionEndEventData eventData,
            CancellationToken cancellationToken = default)
        {
            await ApplyPragmasAsync(connection, cancellationToken);
        }

        private static void ApplyPragmas(DbConnection connection)
        {
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = FULL;";
            command.ExecuteNonQuery();
        }

        private static async Task ApplyPragmasAsync(DbConnection connection, CancellationToken cancellationToken)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA busy_timeout = 5000; PRAGMA synchronous = FULL;";
            await command.ExecuteNonQueryAsync(cancellationToken);
        }
    }
}
