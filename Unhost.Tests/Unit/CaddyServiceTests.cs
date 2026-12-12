using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using Unhost.Infrastructure.Caddy;
using Unhost.Infrastructure.Caddy.Models;

namespace Unhost.Tests.Unit;

[Trait("Category", "Unit")]
public sealed class CaddyServiceTests
{
    private const string RoutesPath = "/config/apps/http/servers/edge/routes";
    private const string EmptyRoutes = """{"apps":{"http":{"servers":{"edge":{"listen":[":443"],"routes":[]}}}}}""";
    private const string RouteJson = """
        {"@id":"app-1","match":[{"host":["app.example.com"]}],"handle":[
            {"@id":"app-1-proxy","handler":"reverse_proxy","upstreams":[{"dial":"app:8080"}]}
        ]}
        """;

    private static readonly CaddyRoute Route = new("app-1", [new(["app.example.com"])],
        [CaddyHandler.ReverseProxy([new("app:8080")], "app-1-proxy")]);

    [Fact]
    public async Task RouteOperations_UseCaddySchemaAndTargetTheManagedObject()
    {
        using var caddy = CreateClient(
            new("GET", "/config/", Response: EmptyRoutes, ETag: "\"/config/ 123\""),
            new("POST", RoutesPath, Body: RouteJson, IfMatch: "\"/config/ 123\""),
            new("GET", "/id/app-1", Response: RouteJson),
            new("PATCH", "/id/app-1", Body: RouteJson),
            new("PATCH", "/id/app-1-proxy/upstreams", Body: """[{"dial":"wake:8080"}]"""),
            new("DELETE", "/id/app-1"));

        await caddy.AddRouteAsync("edge", Route);
        var route = await caddy.GetRouteAsync("app-1");
        Assert.Equal("app-1", route.Id);
        Assert.Equal("app.example.com", Assert.Single(Assert.Single(route.Match).Host));
        var proxy = Assert.Single(route.Handle);
        Assert.Equal("app-1-proxy", proxy.Id);
        Assert.Equal("reverse_proxy", proxy.Handler);
        Assert.Equal("app:8080", Assert.Single(proxy.Upstreams!).Dial);
        await caddy.UpdateRouteAsync(route);
        await caddy.SwapUpstreamsAsync("app-1-proxy", [new("wake:8080")]);
        await caddy.DeleteRouteAsync(route.Id);
    }

    [Fact]
    public async Task UpsertRoute_RechecksBeforeRetryingAConflictingCreate()
    {
        var populated = EmptyRoutes.Replace("[]",
            $$"""[{"@id":42,"match":[{"host":["other.example.com"]}],"handle":[{"handler":"static_response"}]},{{RouteJson}}]""");
        using var caddy = CreateClient(
            new("GET", "/config/", Response: EmptyRoutes, ETag: "\"/config/ old\""),
            new("POST", RoutesPath, Body: RouteJson, IfMatch: "\"/config/ old\"",
                Status: HttpStatusCode.PreconditionFailed),
            new("GET", "/config/", Response: populated, ETag: "\"/config/ new\""),
            new("PATCH", "/id/app-1", Body: RouteJson, IfMatch: "\"/config/ new\""));

        await caddy.UpsertRouteAsync("edge", Route);
    }

    [Fact]
    public async Task UpsertRoute_RejectsPrecedingCatchAllRoute()
    {
        var withCatchAll = EmptyRoutes.Replace("[]", """[{"@id":"catch-all","handle":[{"handler":"static_response"}]}]""");
        using var caddy = CreateClient(
            new Exchange("GET", "/config/", Response: withCatchAll, ETag: "\"/config/ 1\""));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => caddy.UpsertRouteAsync("edge", Route));
        Assert.Equal(HttpStatusCode.Conflict, error.StatusCode);
    }

    [Fact]
    public async Task EnsureServer_RejectsIncompatibleExistingListenerOrDisabledAutoHttps()
    {
        using var wrongPort = CreateClient(new Exchange("GET", "/config/",
            Response: """{"apps":{"http":{"servers":{"edge":{"listen":[":8080"],"routes":[]}}}}}"""));
        var portError = await Assert.ThrowsAsync<HttpRequestException>(() => wrongPort.EnsureServerAsync("edge", [":443"]));
        Assert.Equal(HttpStatusCode.Conflict, portError.StatusCode);

        using var disabledHttps = CreateClient(new Exchange("GET", "/config/",
            Response: """{"apps":{"http":{"servers":{"edge":{"listen":[":443"],"automatic_https":{"disable":true},"routes":[]}}}}}"""));
        var httpsError = await Assert.ThrowsAsync<HttpRequestException>(() => disabledHttps.EnsureServerAsync("edge", [":443"]));
        Assert.Equal(HttpStatusCode.Conflict, httpsError.StatusCode);

        using var disabledPersist = CreateClient(new Exchange("GET", "/config/",
            Response: """{"admin":{"config":{"persist":false}},"apps":{"http":{"servers":{"edge":{"listen":[":443"],"routes":[]}}}}}"""));
        var persistError = await Assert.ThrowsAsync<HttpRequestException>(() => disabledPersist.EnsureServerAsync("edge", [":443"]));
        Assert.Equal(HttpStatusCode.Conflict, persistError.StatusCode);

        using var skippedHost = CreateClient(new Exchange("GET", "/config/",
            Response: """{"apps":{"http":{"servers":{"edge":{"listen":[":443"],"automatic_https":{"skip":["app.example.com"]},"routes":[]}}}}}"""));
        var skipError = await Assert.ThrowsAsync<HttpRequestException>(() => skippedHost.CheckRouteConflictAsync("edge", Route));
        Assert.Equal(HttpStatusCode.Conflict, skipError.StatusCode);
    }

    [Fact]
    public async Task DeleteAndUpsert_RejectDisabledPersistenceAndCustomizedRoutes()
    {
        var unhostRoute = """{"@id":"unhost-route-1","match":[{"host":["app.example.com"]}],"handle":[{"handler":"reverse_proxy","upstreams":[{"dial":"unhost-route-1:8080"}]}]}""";
        var disabledPersist = "{\"admin\":{\"config\":{\"persist\":false}},\"apps\":{\"http\":{\"servers\":{\"unhost\":{\"listen\":[\":443\"],\"routes\":[" + unhostRoute + "]}}}}}";
        using var persistClient = CreateClient(new Exchange("GET", "/config/", Response: disabledPersist, ETag: "\"/config/ 1\""));
        var persistError = await Assert.ThrowsAsync<HttpRequestException>(() => persistClient.DeleteIngressRouteIfPresentAsync("unhost-route-1", default));
        Assert.Equal(HttpStatusCode.Conflict, persistError.StatusCode);

        var customizedRoute = """{"@id":"unhost-route-1","match":[{"host":["app.example.com","extra.example.com"]}],"handle":[{"handler":"reverse_proxy","upstreams":[{"dial":"unhost-route-1:8080"}]}]}""";
        var customizedConfig = "{\"apps\":{\"http\":{\"servers\":{\"unhost\":{\"listen\":[\":443\"],\"routes\":[" + customizedRoute + "]}}}}}";
        using var deleteClient = CreateClient(new Exchange("GET", "/config/", Response: customizedConfig, ETag: "\"/config/ 1\""));
        var deleteError = await Assert.ThrowsAsync<HttpRequestException>(() => deleteClient.DeleteIngressRouteIfPresentAsync("unhost-route-1", default));
        Assert.Equal(HttpStatusCode.Conflict, deleteError.StatusCode);

        using var upsertClient = CreateClient(new Exchange("GET", "/config/", Response: customizedConfig, ETag: "\"/config/ 1\""));
        var candidate = new CaddyRoute("unhost-route-1", [new(["app.example.com"])], [CaddyHandler.ReverseProxy([new("unhost-route-1:9090")])]);
        var upsertError = await Assert.ThrowsAsync<HttpRequestException>(() => upsertClient.UpsertRouteAsync("unhost", candidate));
        Assert.Equal(HttpStatusCode.Conflict, upsertError.StatusCode);
    }

    [Fact]
    public async Task UpsertRoute_OnImportedServerWithoutRoutes_CreatesAnArray()
    {
        using var caddy = CreateClient(
            new("GET", "/config/", Response: EmptyRoutes.Replace(""","routes":[]""", ""), ETag: "\"/config/ 123\""),
            new("POST", RoutesPath, Body: $"[{RouteJson}]", IfMatch: "\"/config/ 123\""));

        await caddy.UpsertRouteAsync("edge", Route);
    }

    [Fact]
    public async Task EnsureServer_CreatesMissingParentContainersOrServer()
    {
        using var caddy = CreateClient(
            new("GET", "/config/", Response: "null", ETag: "\"/config/ empty\""),
            new("POST", "/config/", Body: """{"apps":{"http":{"servers":{"edge":{"listen":[":443"],"routes":[]}}}}}""",
                IfMatch: "\"/config/ empty\""),
            new("GET", "/config/", Response: """{"apps":{}}""", ETag: "\"/config/ apps\""),
            new("PUT", "/config/apps/http", Body: """{"servers":{"edge":{"listen":[":443"],"routes":[]}}}""",
                IfMatch: "\"/config/ apps\""),
            new("GET", "/config/", Response: """{"apps":{"http":{"servers":{"other":{"listen":[":80"],"routes":[]}}}}}""",
                ETag: "\"/config/ servers\""),
            new("PUT", "/config/apps/http/servers/edge", Body: """{"listen":[":443"],"routes":[]}""",
                IfMatch: "\"/config/ servers\""),
            new("GET", "/config/", Response: EmptyRoutes),
            new("GET", "/config/", Response: EmptyRoutes));

        await caddy.EnsureServerAsync("edge", [":443"]);
        await caddy.EnsureServerAsync("edge", [":443"]);
        await caddy.EnsureServerAsync("edge", [":443"]);
        await caddy.EnsureServerAsync("edge", [":443"]);
        var config = await caddy.GetConfigAsync();
        Assert.Equal(":443", config.GetProperty("apps").GetProperty("http").GetProperty("servers")
            .GetProperty("edge").GetProperty("listen")[0].GetString());
    }

    [Theory]
    [InlineData(HttpStatusCode.NotFound, "unknown object ID")]
    [InlineData(HttpStatusCode.BadRequest, "invalid upstream address")]
    [InlineData(HttpStatusCode.InternalServerError, "configuration reload failed")]
    public async Task ApiErrors_ExposeStatusAndCaddyError(HttpStatusCode status, string message)
    {
        using var caddy = CreateClient(new Exchange("GET", "/id/app-1", Status: status,
            Response: $$"""{"error":"{{message}}"}"""));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => caddy.GetRouteAsync("app-1"));

        Assert.Equal(status, error.StatusCode);
        Assert.Equal(message, error.Message);
    }

    [Fact]
    public async Task UnreachableCaddy_PropagatesTransportErrorWithoutAnHttpStatus()
    {
        using var caddy = CreateClient(new Exchange("GET", "/config/", Unreachable: true));

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => caddy.GetConfigAsync());

        Assert.Null(error.StatusCode);
        Assert.Equal(HttpRequestError.ConnectionError, error.HttpRequestError);
    }

    private static CaddyService CreateClient(params Exchange[] exchanges) =>
        new(new Uri("http://caddy.local:2020"), new StubHandler(exchanges));

    private sealed record Exchange(string Method, string Path, string? Body = null, string? IfMatch = null,
        string? Response = null, string? ETag = null, HttpStatusCode Status = HttpStatusCode.OK, bool Unreachable = false);

    private sealed class StubHandler(Exchange[] exchanges) : HttpMessageHandler
    {
        private readonly Queue<Exchange> _exchanges = new(exchanges);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var exchange = _exchanges.Dequeue();
            Assert.Equal(exchange.Method, request.Method.Method);
            Assert.Equal($"http://caddy.local:2020{exchange.Path}", request.RequestUri!.AbsoluteUri);
            Assert.Equal(exchange.IfMatch, request.Headers.TryGetValues("If-Match", out var values) ? Assert.Single(values) : null);

            if (exchange.Body is null)
            {
                Assert.Null(request.Content);
            }
            else
            {
                Assert.Equal("application/json", request.Content?.Headers.ContentType?.MediaType);
                var actual = await request.Content!.ReadAsStringAsync(cancellationToken);
                Assert.True(JsonNode.DeepEquals(JsonNode.Parse(exchange.Body), JsonNode.Parse(actual)), actual);
            }

            if (exchange.Unreachable)
                throw new HttpRequestException(HttpRequestError.ConnectionError, "Connection refused.");

            var response = new HttpResponseMessage(exchange.Status);
            if (exchange.Response is not null)
                response.Content = new StringContent(exchange.Response, Encoding.UTF8, "application/json");
            if (exchange.ETag is not null)
                response.Headers.TryAddWithoutValidation("ETag", exchange.ETag);
            return response;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing)
                Assert.Empty(_exchanges);
        }
    }
}
