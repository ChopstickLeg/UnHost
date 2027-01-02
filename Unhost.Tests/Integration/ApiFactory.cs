using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Unhost.Application;
using Unhost.Git;
using Unhost.GitHub;
using Unhost.Registry;
using Unhost.S3;

namespace Unhost.Tests.Integration;

public sealed class ApiFactory : WebApplicationFactory<Program>
{
    private bool cleanedUp;
    private readonly bool ownsDirectory;
    public string DataDirectory { get; }
    public string? DockerSocketPath { get; init; }
    public string? BuilderDockerHost { get; init; }
    public bool? BuilderEnabled { get; init; }
    public string? CaddyAdminSocketPath { get; init; }
    public IRegistryValidator? RegistryValidator { get; init; }
    public IInternalRegistryProvisioner? InternalRegistryProvisioner { get; init; }
    public IInternalRegistryClient? InternalRegistryClient { get; init; }
    public int InternalRegistryGcCheckIntervalSeconds { get; init; } = 0;
    public IS3BackupStorage? S3BackupStorage { get; init; }
    public IGitHubClient? GitHubClient { get; init; }
    public IGitRepositoryCloner? GitRepositoryCloner { get; init; }
    public IImageBuilder? ImageBuilder { get; init; }
    public int? DeploymentPollIntervalMs { get; init; } = 60_000;
    public int? DeploymentMinFailureAgeMs { get; init; }
    public int? DeploymentRolloutTimeoutSeconds { get; init; }
    public int? DeploymentRecoveryTimeoutSeconds { get; init; }
    public const string BootstrapSecret = "test-only-bootstrap-secret-with-enough-entropy";

    public ApiFactory(string? dataDirectory = null)
    {
        ownsDirectory = dataDirectory is null;
        DataDirectory = dataDirectory ?? Path.Combine(Path.GetTempPath(), "unhost-tests", Guid.NewGuid().ToString("N"));
        if (!ownsDirectory)
            return;

        Directory.CreateDirectory(DataDirectory);
        File.WriteAllText(Path.Combine(DataDirectory, "bootstrap.txt"), BootstrapSecret + "\r\n");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        builder.UseSetting("UnHost:DataDirectory", DataDirectory);
        builder.UseSetting("UnHost:BootstrapSecretFile", Path.Combine(DataDirectory, "bootstrap.txt"));
        if (DockerSocketPath is not null) builder.UseSetting("UnHost:DockerSocketPath", DockerSocketPath);
        if (BuilderDockerHost is not null) builder.UseSetting("UnHost:Builder:DockerHost", BuilderDockerHost);
        if (BuilderEnabled is { } enabled) builder.UseSetting("UnHost:Builder:Enabled", enabled ? "true" : "false");
        if ((CaddyAdminSocketPath ?? DockerSocketPath) is { } caddySocket)
            builder.UseSetting("UnHost:CaddyAdminSocket", caddySocket);
        if (DeploymentPollIntervalMs is { } pollMs)
            builder.UseSetting("UnHost:Deployments:PollIntervalMs", pollMs.ToString());
        if (DeploymentMinFailureAgeMs is { } minFailureAgeMs)
            builder.UseSetting("UnHost:Deployments:MinFailureAgeMs", minFailureAgeMs.ToString());
        if (DeploymentRolloutTimeoutSeconds is { } rolloutSec)
            builder.UseSetting("UnHost:Deployments:RolloutTimeoutSeconds", rolloutSec.ToString());
        if (DeploymentRecoveryTimeoutSeconds is { } recoverySec)
            builder.UseSetting("UnHost:Deployments:RecoveryTimeoutSeconds", recoverySec.ToString());
        builder.UseSetting("UnHost:InternalRegistry:GcCheckIntervalSeconds", InternalRegistryGcCheckIntervalSeconds.ToString());
        if (RegistryValidator is not null)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IRegistryValidator>();
                services.AddSingleton(RegistryValidator);
            });
        }
        if (InternalRegistryProvisioner is not null)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IInternalRegistryProvisioner>();
                services.AddSingleton(InternalRegistryProvisioner);
            });
        }
        if (InternalRegistryClient is not null)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IInternalRegistryClient>();
                services.AddSingleton(InternalRegistryClient);
            });
        }
        if (S3BackupStorage is not null)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IS3BackupStorage>();
                services.AddSingleton(S3BackupStorage);
            });
        }
        if (GitHubClient is not null)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IGitHubClient>();
                services.AddSingleton(GitHubClient);
            });
        }
        if (GitRepositoryCloner is not null)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IGitRepositoryCloner>();
                services.AddSingleton(GitRepositoryCloner);
            });
        }
        if (ImageBuilder is not null)
        {
            builder.ConfigureServices(services =>
            {
                services.RemoveAll<IImageBuilder>();
                services.AddSingleton(ImageBuilder);
            });
        }
    }

    public HttpClient NewClient() => CreateClient(new WebApplicationFactoryClientOptions
    {
        BaseAddress = new Uri("https://localhost"),
        AllowAutoRedirect = false
    });

    protected override void Dispose(bool disposing)
    {
        base.Dispose(disposing);
        if (disposing && ownsDirectory && !cleanedUp)
        {
            cleanedUp = true;
            SqliteConnection.ClearAllPools();
            Directory.Delete(DataDirectory, recursive: true);
        }
    }
}
