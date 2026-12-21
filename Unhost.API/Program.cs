using System.Net;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Unhost.API;
using Unhost.API.Agents;
using Unhost.Application;
using Unhost.API.Endpoints;
using Unhost.Application.Models.Database;
using Unhost.Caddy;
using Unhost.Database;
using Unhost.Docker;

var builder = WebApplication.CreateSlimBuilder(args);
var dataDirectory = Path.GetFullPath(builder.Configuration["UnHost:DataDirectory"] ?? ".");
Directory.CreateDirectory(dataDirectory);

var extraGrpcHostnames = (builder.Configuration["UnHost:AgentGrpcHostnames"] ?? string.Empty)
    .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var agentCa = new AgentCertificateAuthority(dataDirectory, extraGrpcHostnames);
builder.Services.AddSingleton(agentCa);
builder.Services.AddSingleton<AgentSessionRegistry>();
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
                https.ServerCertificate = agentCa.ServerCertificate;
                https.OnAuthenticate = (_, sslOptions) =>
                {
                    sslOptions.ServerCertificateContext = agentCa.ServerCertificateContext;
                };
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
    .AddIdentityCookies();

builder.Services.ConfigureApplicationCookie(options =>
{
    options.Cookie.HttpOnly = true;
    options.Cookie.SecurePolicy = CookieSecurePolicy.Always;
    options.Cookie.SameSite = SameSiteMode.Lax;
});

builder.Services.AddAuthorization();
builder.Services.AddProblemDetails();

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
builder.Services.AddSingleton<IRegistryValidator>(_ => new RegistryValidator(new HttpClient(new SocketsHttpHandler
{
    AllowAutoRedirect = false,
    UseCookies = false,
    PooledConnectionLifetime = TimeSpan.FromMinutes(2)
})
{
    Timeout = TimeSpan.FromSeconds(15)
}));
builder.Services.AddScoped<RegistryCredentials>();
builder.Services.AddScoped<ClusterOperations>();
builder.Services.AddScoped<IngressRoutes>();
builder.Services.AddScoped(sp => new SwarmApplications(
    sp.GetRequiredService<DockerService>(),
    sp.GetRequiredService<ILocalSwarmStore>(),
    sp.GetRequiredService<ISwarmApplicationStore>(),
    sp.GetRequiredService<ApplicationMutationGate>(),
    sp.GetRequiredService<CaddyService>(),
    isRemote: false,
    registries: sp.GetRequiredService<RegistryCredentials>()));
builder.Services.AddSingleton<ApplicationMutationGate>();
builder.Services.AddHostedService<SwarmApplicationReconciler>();

// Learn more about configuring OpenAPI at https://aka.ms/aspnet/openapi
builder.Services.AddOpenApi();

var app = builder.Build();
app.Lifetime.ApplicationStopped.Register(agentCa.Dispose);

SqliteMigrations.Apply(connectionString);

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
apiEndpoints.MapStatusEndpoints();
apiEndpoints.MapDockerEndpoints();
apiEndpoints.MapCaddyEndpoints();
apiEndpoints.MapAgentEndpoints();
apiEndpoints.MapRegistryEndpoints();

if (configuredAgentGrpcPort is not null)
{
    app.MapGrpcService<AgentControlGrpcService>();
}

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
