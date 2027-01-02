using System.Net;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Unhost.API;
using Unhost.API.Agents;
using Unhost.API.Auth;
using Unhost.API.Endpoints;
using Unhost.API.Mcp;
using Unhost.API.Recovery;
using Unhost.Application;
using Unhost.Application.Models.Database;
using Unhost.Caddy;
using Unhost.Database;
using Unhost.Docker;
using Unhost.Git;
using Unhost.GitHub;
using Unhost.Registry;
using Unhost.S3;

var builder = WebApplication.CreateSlimBuilder(args);
var dataDirectory = Path.GetFullPath(builder.Configuration["UnHost:DataDirectory"] ?? ".");
Directory.CreateDirectory(dataDirectory);
ControlPlaneBackupApplier.ApplyPendingRestoreIfPresent(dataDirectory);

var extraGrpcHostnames = (builder.Configuration["UnHost:AgentGrpcHostnames"] ?? string.Empty)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var agentPkiOptions = new AgentPkiOptions
{
    RotationCheckInterval = int.TryParse(builder.Configuration["UnHost:AgentPki:CheckIntervalSeconds"], out var checkSec) && checkSec > 0
        ? TimeSpan.FromSeconds(checkSec)
        : TimeSpan.FromHours(24)
};
var agentCa = new AgentCertificateAuthority(dataDirectory, extraGrpcHostnames, agentPkiOptions);
builder.Services.AddSingleton(agentPkiOptions);
builder.Services.AddSingleton(agentCa);
builder.Services.AddSingleton<AgentSessionRegistry>();
builder.Services.AddSingleton<AgentPkiCoordinator>();
builder.Services.AddGrpc(options =>
{
    options.MaxReceiveMessageSize = 16 * 1024 * 1024;
});

int? configuredAgentGrpcPort = int.TryParse(builder.Configuration["UnHost:AgentGrpcPort"], out var parsedAgentGrpcPort) && parsedAgentGrpcPort >= 0
    ? parsedAgentGrpcPort
    : null;

var envHttpPorts = (Environment.GetEnvironmentVariable("ASPNETCORE_HTTP_PORTS") ?? string.Empty)
    .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
    .Select(portText => int.TryParse(portText, out var parsed) && parsed > 0 ? parsed : (int?)null)
    .Where(port => port.HasValue)
    .Select(port => port!.Value)
    .ToArray();

int? configuredHttpPort = int.TryParse(builder.Configuration["UnHost:HttpPort"], out var parsedHttpPort) && parsedHttpPort >= 0
    ? parsedHttpPort
    : null;

var configuredHttpListeners = envHttpPorts.Length + (configuredHttpPort.HasValue ? 1 : 0);

if (configuredAgentGrpcPort is { } agentGrpcPort)
{
    var listenIp = IPAddress.TryParse(builder.Configuration["UnHost:AgentGrpcListenAddress"], out var configuredIp)
        ? configuredIp
        : IPAddress.Any;

    builder.WebHost.ConfigureKestrel(kestrel =>
    {
        kestrel.Limits.Http2.KeepAlivePingDelay = TimeSpan.FromSeconds(30);
        kestrel.Limits.Http2.KeepAlivePingTimeout = TimeSpan.FromSeconds(10);

        foreach (var httpPort in envHttpPorts)
        {
            kestrel.ListenAnyIP(httpPort, listen => listen.Protocols = HttpProtocols.Http1);
        }

        if (configuredHttpPort is { } explicitHttpPort)
        {
            kestrel.Listen(listenIp, explicitHttpPort, listen => listen.Protocols = HttpProtocols.Http1);
        }

        kestrel.Listen(listenIp, agentGrpcPort, listen =>
        {
            listen.Protocols = HttpProtocols.Http2;
            listen.UseHttps(https =>
            {
                https.ServerCertificateSelector = (_, _) => agentCa.ServerCertificate;
                https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                // Validate client certificates explicitly against AgentCertificateAuthority in Connect() / Renew()
                // so Enroll() works without a client cert and Connect() returns clear gRPC status codes.
                https.ClientCertificateValidation = (_, _, _) => true;
            });
        });
    });
}

var connectionString = builder.Services.AddUnhostDatabase(dataDirectory);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolverChain.Insert(0, AppJsonSerializerContext.Default);
});

builder.Services.AddIdentityCore<OperatorUser>(options =>
    {
        options.User.RequireUniqueEmail = true;
    })
    .AddUserStore<EfOperatorStore>()
    .AddUserManager<AspNetUserManager<OperatorUser>>()
    .AddSignInManager();

builder.Services.AddAuthentication(IdentityConstants.ApplicationScheme)
    .AddScheme<AuthenticationSchemeOptions, ApiKeyAuthenticationHandler>(
        ApiKeyAuthenticationHandler.SchemeName,
        configureOptions: null)
    .AddIdentityCookies();


builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Lax;
});

builder.Services.AddAuthorization(options =>
{
    options.AddPolicy(McpPolicies.Read, policy => policy
        .AddAuthenticationSchemes(ApiKeyAuthenticationHandler.SchemeName)
        .RequireAuthenticatedUser());
    options.AddPolicy(McpPolicies.Write, policy => policy
        .AddAuthenticationSchemes(ApiKeyAuthenticationHandler.SchemeName)
        .RequireAuthenticatedUser()
        .RequireClaim(ApiKeyAuthenticationHandler.ScopeClaimType, OperatorApiKeys.WriteScope));
});
builder.Services.AddProblemDetails();
builder.Services.AddHttpContextAccessor();

builder.Services.AddMcpServer(options =>
    {
        options.ServerInfo = new() { Name = "UnHost", Version = "1.0.0" };
    })
    .WithHttpTransport(options =>
    {
        options.Stateless = true;
    })
    .AddAuthorizationFilters()
    .WithRequestFilters(filters =>
    {
        filters.AddCallToolFilter(McpAuditFilter.Filter);
    })
    .WithTools<ClusterMcpTools>(McpToolExecution.SerializerOptions)
    .WithTools<ApplicationMcpTools>(McpToolExecution.SerializerOptions)
    .WithTools<VolumeMcpTools>(McpToolExecution.SerializerOptions)
    .WithTools<IngressMcpTools>(McpToolExecution.SerializerOptions)
    .WithTools<GitBuildMcpTools>(McpToolExecution.SerializerOptions)
    .WithTools<GitHubMcpTools>(McpToolExecution.SerializerOptions)
    .WithTools<RegistryMcpTools>(McpToolExecution.SerializerOptions)
    .WithTools<BackupMcpTools>(McpToolExecution.SerializerOptions);

builder.Services.AddValidation();

builder.Services.AddDataProtection()
    .SetApplicationName("UnHost")
    .PersistKeysToFileSystem(new DirectoryInfo(Path.Combine(dataDirectory, "DataProtection-Keys")));

var dockerSocketPath = builder.Configuration["UnHost:DockerSocketPath"];
builder.Services.AddSingleton(_ => string.IsNullOrWhiteSpace(dockerSocketPath)
    ? new DockerService()
    : new DockerService(dockerSocketPath));
var caddyAdminAddress = builder.Configuration["UnHost:CaddyAdminAddress"];
builder.Services.AddSingleton(_ => string.IsNullOrWhiteSpace(caddyAdminAddress)
    ? CaddyService.ConnectToSocket(builder.Configuration["UnHost:CaddyAdminSocket"] ?? CaddyService.AdminSocket)
    : new CaddyService(caddyAdminAddress));
builder.Services.AddSingleton<SwarmInitialization>();
builder.Services.AddSingleton<ServiceLogStreams>();
builder.Services.AddSingleton<IRegistrySecretProtector, DataProtectionRegistrySecretProtector>();
builder.Services.AddSingleton<IInternalRegistrySecretProtector, DataProtectionInternalRegistrySecretProtector>();
builder.Services.AddSingleton<IGitSecretProtector, DataProtectionGitSecretProtector>();
builder.Services.AddSingleton<IGitHubSecretProtector, DataProtectionGitHubSecretProtector>();
builder.Services.AddSingleton<IBackupSecretProtector, DataProtectionBackupSecretProtector>();
builder.Services.AddSingleton<IS3BackupStorage, AwsS3BackupStorage>();
builder.Services.AddSingleton<IControlPlaneBackupArchive>(sp =>
    new ControlPlaneBackupEngine(
        dataDirectory,
        sp.GetRequiredService<ApplicationMutationGate>(),
        sp.GetRequiredService<AgentCertificateAuthority>()));
builder.Services.AddSingleton<IBackupRestartTrigger, BackupRestartTrigger>();
builder.Services.AddSingleton<IGitRepositoryCloner, ProcessGitRepositoryCloner>();
builder.Services.AddSingleton<ISwarmApplicationsResolver, SwarmApplicationsResolver>();
builder.Services.AddSingleton<IImageBuilder>(_ =>
{
    var builderEnabled = !string.Equals(builder.Configuration["UnHost:Builder:Enabled"], "false", StringComparison.OrdinalIgnoreCase);
    var dedicatedHost = builder.Configuration["UnHost:Builder:DockerHost"]
        ?? builder.Configuration["UnHost:Builder:DockerSocketPath"];
    if (!builderEnabled)
        return new DockerImageBuilder(enabled: false, mode: "disabled", endpointOptions: null);

    var effectiveHost = !string.IsNullOrWhiteSpace(dedicatedHost)
        ? dedicatedHost
        : (!string.IsNullOrWhiteSpace(dockerSocketPath) ? dockerSocketPath : "/var/run/docker.sock");
    var mode = !string.IsNullOrWhiteSpace(dedicatedHost) ? "dedicated-docker" : "local-docker";
    return new DockerImageBuilder(
        enabled: true,
        mode: mode,
        endpointOptions: new DockerBuilderEndpointOptions(
            effectiveHost,
            builder.Configuration["UnHost:Builder:TlsCaFile"],
            builder.Configuration["UnHost:Builder:TlsCertFile"],
            builder.Configuration["UnHost:Builder:TlsKeyFile"]));
});
var buildWorkspaceHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(dataDirectory)))[..16].ToLowerInvariant();
var buildWorkspaceRoot = Path.Combine(Path.GetTempPath(), "unhost-git-builds", buildWorkspaceHash);
builder.Services.AddSingleton(sp => new GitBuildCoordinator(
    sp.GetRequiredService<IServiceScopeFactory>(),
    sp.GetRequiredService<IGitRepositoryCloner>(),
    sp.GetRequiredService<IImageBuilder>(),
    sp.GetRequiredService<ISwarmApplicationsResolver>(),
    sp.GetRequiredService<ILogger<GitBuildCoordinator>>(),
    workspaceRoot: buildWorkspaceRoot));
builder.Services.AddSingleton<IRegistryValidator>(_ => new RegistryValidator(new HttpClient(new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    PooledConnectionLifetime = TimeSpan.FromMinutes(2)
})
{
    Timeout = TimeSpan.FromSeconds(15)
}));
builder.Services.AddSingleton<IGitHubClient>(_ =>
{
    var options = new GitHubClientOptions
    {
        ApiBaseUrl = string.IsNullOrWhiteSpace(builder.Configuration["UnHost:GitHub:ApiBaseUrl"])
            ? GitHubConstants.DefaultApiBaseUrl
            : builder.Configuration["UnHost:GitHub:ApiBaseUrl"]!,
        WebBaseUrl = string.IsNullOrWhiteSpace(builder.Configuration["UnHost:GitHub:WebBaseUrl"])
            ? GitHubConstants.DefaultWebBaseUrl
            : builder.Configuration["UnHost:GitHub:WebBaseUrl"]!
    };
    return new GitHubClient(new HttpClient(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        UseCookies = false,
        PooledConnectionLifetime = TimeSpan.FromMinutes(2)
    })
    {
        Timeout = options.RequestTimeout
    }, options);
});
builder.Services.AddScoped<OperatorApiKeys>();
builder.Services.AddScoped<AgentOperations>();
builder.Services.AddScoped<McpClusterResolver>();
builder.Services.AddSingleton(_ =>
{
    var defaultPort = int.TryParse(builder.Configuration["UnHost:InternalRegistry:LocalPort"], out var parsedPort) &&
                      parsedPort is >= 1024 and <= 65535
        ? parsedPort
        : InternalRegistryNaming.DefaultLocalPort;
    var image = string.IsNullOrWhiteSpace(builder.Configuration["UnHost:InternalRegistry:Image"])
        ? InternalRegistryManager.DefaultImage
        : builder.Configuration["UnHost:InternalRegistry:Image"]!.Trim();
    var gcCheckSeconds = int.TryParse(builder.Configuration["UnHost:InternalRegistry:GcCheckIntervalSeconds"], out var parsedGcSec)
        ? parsedGcSec
        : 900;
    return new InternalRegistryOptions
    {
        DefaultLocalPort = defaultPort,
        Image = image,
        GcCheckInterval = gcCheckSeconds <= 0 ? TimeSpan.Zero : TimeSpan.FromSeconds(gcCheckSeconds)
    };
});
builder.Services.AddSingleton<InternalRegistryCoordinator>();
builder.Services.AddSingleton<IInternalRegistryClient, InternalRegistryClient>();
builder.Services.AddSingleton<IInternalRegistryProvisioner>(sp =>
{
    Uri? explicitEndpoint = null;
    var rawEndpoint = builder.Configuration["UnHost:InternalRegistry:InternalEndpoint"];
    if (!string.IsNullOrWhiteSpace(rawEndpoint) && Uri.TryCreate(rawEndpoint.Trim(), UriKind.Absolute, out var parsed))
        explicitEndpoint = parsed;
    return new DockerInternalRegistryProvisioner(
        new InternalRegistryManager(sp.GetRequiredService<DockerService>(), explicitEndpoint));
});
builder.Services.AddScoped<IInternalRegistryAgentAccessProvider, AgentInternalRegistryAccessProvider>();
builder.Services.AddScoped<InternalRegistryService>();
builder.Services.AddScoped<RegistryCredentials>();
builder.Services.AddScoped<BackupLocations>();
builder.Services.AddScoped<GitHubApps>();
builder.Services.AddScoped<GitHubWebhookProcessor>();
builder.Services.AddScoped<GitBuilds>();
builder.Services.AddScoped<ClusterOperations>();
builder.Services.AddScoped<IngressRoutes>();
builder.Services.AddSingleton(_ => new DeploymentTrackingOptions
{
    PollIntervalMs = int.TryParse(builder.Configuration["UnHost:Deployments:PollIntervalMs"], out var pollMs) ? pollMs : 2000,
    MinFailureAgeMs = int.TryParse(builder.Configuration["UnHost:Deployments:MinFailureAgeMs"], out var minAgeMs) ? minAgeMs : 1000,
    RolloutTimeoutSeconds = int.TryParse(builder.Configuration["UnHost:Deployments:RolloutTimeoutSeconds"], out var rolloutSec) ? rolloutSec : 120,
    RecoveryTimeoutSeconds = int.TryParse(builder.Configuration["UnHost:Deployments:RecoveryTimeoutSeconds"], out var recoverySec) ? recoverySec : 120
});
builder.Services.AddScoped(sp => new SwarmApplications(
    sp.GetRequiredService<DockerService>(),
    sp.GetRequiredService<ILocalSwarmStore>(),
    sp.GetRequiredService<ISwarmApplicationStore>(),
    sp.GetRequiredService<ApplicationMutationGate>(),
    sp.GetRequiredService<CaddyService>(),
    isRemote: false,
    registries: sp.GetRequiredService<RegistryCredentials>(),
    gitBuildStore: sp.GetRequiredService<IGitBuildStore>(),
    hasActiveGitBuild: sp.GetRequiredService<GitBuildCoordinator>().HasActiveBuild,
    deploymentStore: sp.GetRequiredService<IApplicationDeploymentStore>(),
    clusterId: null,
    deploymentOptions: sp.GetRequiredService<DeploymentTrackingOptions>(),
    volumeStore: sp.GetRequiredService<ISwarmVolumeStore>()));
builder.Services.AddSingleton<ApplicationMutationGate>();
builder.Services.AddHostedService<SwarmApplicationReconciler>();
builder.Services.AddHostedService<DeploymentRolloutMonitor>();
builder.Services.AddHostedService<AgentPkiRotationService>();
builder.Services.AddHostedService<InternalRegistryGcHostedService>();

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

var app = builder.Build();
app.Lifetime.ApplicationStopped.Register(agentCa.Dispose);

SqliteMigrations.Apply(connectionString);
await app.Services.GetRequiredService<GitBuildCoordinator>().RecoverInterruptedBuildsAsync(CancellationToken.None);

if (configuredAgentGrpcPort is { } isolatedGrpcPort)
{
    if (configuredHttpListeners == 0)
    {
        app.Logger.LogWarning(
            "UnHost:AgentGrpcPort is configured without ASPNETCORE_HTTP_PORTS or UnHost:HttpPort; no HTTP/1.1 dashboard listener will be started.");
    }

    // Isolate the agent gRPC listener from the dashboard/API HTTP listener so publishing 8443
    // does not expose browser auth or static assets, and gRPC is unreachable on the HTTP port.
    app.Use(async (context, next) =>
    {
        var isGrpcPath = context.Request.Path.StartsWithSegments("/unhost.agent.v1.AgentControl", StringComparison.OrdinalIgnoreCase);
        var isAgentPort = isolatedGrpcPort == 0
            ? context.Request.IsHttps
            : context.Connection.LocalPort == isolatedGrpcPort;

        if (isAgentPort && (!context.Request.IsHttps || !isGrpcPath))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        if (!isAgentPort && isGrpcPath)
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }

        await next(context);
    });
}

app.UseDefaultFiles();
app.UseStaticFiles();

var apiEndpoints = app.MapGroup("/api")
    .AddEndpointFilter(ValidateCsrfToken)
    .DisableCookieRedirect();

apiEndpoints.MapIdentityEndpoints();
apiEndpoints.MapApiKeyEndpoints();
apiEndpoints.MapStatusEndpoints();
apiEndpoints.MapDockerEndpoints();
apiEndpoints.MapCaddyEndpoints();
apiEndpoints.MapAgentEndpoints();
apiEndpoints.MapRegistryEndpoints();
apiEndpoints.MapBackupEndpoints();
apiEndpoints.MapBuilderEndpoints();
apiEndpoints.MapGitHubEndpoints();

app.MapGitHubWebhookAndCallbackEndpoints();

if (configuredAgentGrpcPort is not null)
{
    app.MapGrpcService<AgentControlGrpcService>();
}

app.MapMcp("/mcp")
    .RequireAuthorization(McpPolicies.Read);

app.MapFallback("/api/{**path}", () => Results.NotFound());
app.MapFallbackToFile("index.html");

if (app.Environment.IsDevelopment())
{
    app.MapOpenApi();
}

app.Run();

static async ValueTask<object?> ValidateCsrfToken(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
{
    var httpContext = context.HttpContext;
    var csrfProtection = httpContext.RequestServices.GetRequiredService<ICsrfProtection>();
    var result = await csrfProtection.ValidateAsync(httpContext);

    if (!result.IsAllowed)
    {
        return TypedResults.Forbid();
    }
    return await next(context);
}

public partial class Program;
