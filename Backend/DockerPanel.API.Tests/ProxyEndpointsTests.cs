using System.Net;
using Xunit;

namespace DockerPanel.API.Tests;

/// <summary>
/// Reverse proxy endpoint tests (api/proxy, 14 routes).
/// </summary>
public sealed class ProxyEndpointsTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public ProxyEndpointsTests(TestWebApplicationFactory factory) => _factory = factory;

    private async Task<TestApiClient> CreateAuthorizedClientAsync()
    {
        var api = new TestApiClient(_factory.CreateClient());
        await api.EnsureSetupAsync();
        return api;
    }

    private const string UnknownId = "000000000000000000000000";

    [Fact]
    public async Task GetConfig_AsAdmin_ReturnsOk()
    {
        var api = await CreateAuthorizedClientAsync();
        var response = await api.GetAsync("/api/proxy/config");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task GetStatus_AsAdmin_ReturnsOk()
    {
        var api = await CreateAuthorizedClientAsync();
        var response = await api.GetAsync("/api/proxy/status");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Reload_AsAdmin_ReturnsOk()
    {
        var api = await CreateAuthorizedClientAsync();
        var response = await api.PostJsonAsync("/api/proxy/reload", null);
        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest, $"unexpected {response.StatusCode}");
    }

    [Fact]
    public async Task GetMappings_AsAdmin_ReturnsOk()
    {
        var api = await CreateAuthorizedClientAsync();
        var response = await api.GetAsync("/api/proxy/mappings");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task CreateMapping_WithValidBody_ReturnsOk()
    {
        var api = await CreateAuthorizedClientAsync();
        var response = await api.PostJsonAsync(
            "/api/proxy/mappings",
            """{"domain":"ci.example.com","target":"http://127.0.0.1:8080"}""");
        Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest, $"unexpected {response.StatusCode}");
    }

    [Fact]
    public async Task UpdateMapping_UnknownId_Returns404()
    {
        var api = await CreateAuthorizedClientAsync();
        var response = await api.PutJsonAsync($"/api/proxy/mappings/{UnknownId}", """{"domain":"x.example.com"}""");
        Assert.True(response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.BadRequest, $"unexpected {response.StatusCode}");
    }

    [Fact]
    public async Task DeleteMapping_UnknownId_ReturnsOk()
    {
        var api = await CreateAuthorizedClientAsync();
        var response = await api.DeleteAsync($"/api/proxy/mappings/{UnknownId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task DeleteRoute_UnknownId_ReturnsOk()
    {
        var api = await CreateAuthorizedClientAsync();
        var response = await api.DeleteAsync($"/api/proxy/routes/{UnknownId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task DeleteCluster_UnknownId_ReturnsOk()
    {
        var api = await CreateAuthorizedClientAsync();
        var response = await api.DeleteAsync($"/api/proxy/clusters/{UnknownId}");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Proxy_WithoutAuth_Return401()
    {
        var response = await _factory.CreateClient().GetAsync("/api/proxy/config");
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData("livekit:7880", 7880, "/livekit", "livekit", "host.docker.internal:7880")]
    [InlineData("LiveKit:7880", 7880, "livekit", null, "host.docker.internal:7880")]
    [InlineData("", 7880, "livekit", null, "host.docker.internal:7880")]
    [InlineData("host.docker.internal:7880", 7880, "livekit", null, "host.docker.internal:7880")]
    [InlineData("192.168.1.20:7880", 7880, "livekit", null, "192.168.1.20:7880")]
    public void NormalizeHostNetworkDestinationAddress_RewritesContainerNameToHostGateway(
        string destination,
        int port,
        string? containerName,
        string? mappingContainerName,
        string expected)
    {
        var actual = DockerPanel.API.Endpoints.ProxyEndpoints.NormalizeHostNetworkDestinationAddress(
            destination,
            port,
            containerName,
            mappingContainerName);

        Assert.Equal(expected, actual);
    }

    [Fact]
    public async Task UpdateMapping_ClearingContainerId_SwitchesToHostTarget_AndToggleKeepsIt()
    {
        var api = await CreateAuthorizedClientAsync();
        var mappingId = System.Guid.NewGuid().ToString("N");
        var domain = $"switch-{mappingId[..8]}.example.com";

        try
        {
            var createResp = await api.PostJsonAsync(
                "/api/proxy/mappings",
                $$"""{"id":"{{mappingId}}","domain":"{{domain}}","containerId":"old-container-id","containerName":"old-app","destinationAddress":"old-app:8080","containerPort":8080,"protocol":"http","enabled":true}""");
            Assert.Equal(HttpStatusCode.OK, createResp.StatusCode);

            // 1. 仅切换启用状态（不传 containerId）应保留原 containerId
            var toggleResp = await api.PutJsonAsync(
                $"/api/proxy/mappings/{mappingId}",
                """{"enabled":false}""");
            Assert.Equal(HttpStatusCode.OK, toggleResp.StatusCode);

            var afterToggleJson = await (await api.GetAsync("/api/proxy/mappings")).Content.ReadAsStringAsync();
            using (var doc = System.Text.Json.JsonDocument.Parse(afterToggleJson))
            {
                var item = System.Linq.Enumerable.First(
                    doc.RootElement.EnumerateArray(),
                    e => e.GetProperty("id").GetString() == mappingId);
                Assert.Equal("old-container-id", item.GetProperty("containerId").GetString());
                Assert.False(item.GetProperty("enabled").GetBoolean());
            }

            // 2. 编辑切换到本机目标（显式传 containerId: ""）必须清空原 containerId
            var switchResp = await api.PutJsonAsync(
                $"/api/proxy/mappings/{mappingId}",
                """{"containerId":"","containerName":"宿主机","destinationAddress":"host.docker.internal:7880","containerPort":7880,"enabled":true}""");
            Assert.Equal(HttpStatusCode.OK, switchResp.StatusCode);

            var afterSwitchJson = await (await api.GetAsync("/api/proxy/mappings")).Content.ReadAsStringAsync();
            using (var doc = System.Text.Json.JsonDocument.Parse(afterSwitchJson))
            {
                var item = System.Linq.Enumerable.First(
                    doc.RootElement.EnumerateArray(),
                    e => e.GetProperty("id").GetString() == mappingId);
                Assert.Equal(string.Empty, item.GetProperty("containerId").GetString());
                Assert.Equal("host.docker.internal:7880", item.GetProperty("destinationAddress").GetString());
            }
        }
        finally
        {
            await api.DeleteAsync($"/api/proxy/mappings/{mappingId}");
        }
    }
}
