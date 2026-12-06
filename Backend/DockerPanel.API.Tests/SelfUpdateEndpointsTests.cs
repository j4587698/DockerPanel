using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading.Tasks;
using Docker.DotNet.Models;
using DockerPanel.API.Services;
using Xunit;

namespace DockerPanel.API.Tests;

public sealed class SelfUpdateEndpointsTests : IClassFixture<TestWebApplicationFactory>
{
    private readonly TestWebApplicationFactory _factory;

    public SelfUpdateEndpointsTests(TestWebApplicationFactory factory) => _factory = factory;

    private async Task<TestApiClient> CreateAuthorizedClientAsync()
    {
        var api = new TestApiClient(_factory.CreateClient());
        await api.EnsureSetupAsync();
        return api;
    }

    [Fact]
    public async Task CheckUpdate_AsAdmin_ReturnsOk()
    {
        var api = await CreateAuthorizedClientAsync();
        var response = await api.GetAsync("/api/system/update/check");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var content = await response.Content.ReadAsStringAsync();
        using var doc = JsonDocument.Parse(content);
        Assert.True(doc.RootElement.TryGetProperty("currentVersion", out var currentVer));
        Assert.False(string.IsNullOrWhiteSpace(currentVer.GetString()));
    }

    [Fact]
    public async Task ExecuteUpgrade_WithoutAuth_Fails()
    {
        var client = _factory.CreateClient();
        var response = await client.PostAsync("/api/system/update/upgrade", null);
        Assert.True(response.StatusCode == HttpStatusCode.Unauthorized || response.StatusCode == HttpStatusCode.Forbidden);
    }

    [Fact]
    public void BuildDockerRunArguments_PreservesExtraHostsWithoutDuplicatingHostGateway()
    {
        var inspect = new ContainerInspectResponse
        {
            HostConfig = new HostConfig
            {
                NetworkMode = "dockerpanel-network",
                ExtraHosts = new List<string>
                {
                    "host.docker.internal:host-gateway",
                    "internal.local:10.0.0.5"
                }
            }
        };

        var args = SelfUpdateService.BuildDockerRunArguments(inspect, "j4587698/dockerpanel:latest", "dockerpanel");

        Assert.Contains("--add-host \"host.docker.internal:host-gateway\"", args);
        Assert.Contains("--add-host \"internal.local:10.0.0.5\"", args);
        Assert.Equal(
            args.IndexOf("host.docker.internal:host-gateway", System.StringComparison.Ordinal),
            args.LastIndexOf("host.docker.internal:host-gateway", System.StringComparison.Ordinal));
    }

    [Fact]
    public void BuildDockerRunArguments_BridgeWithoutExtraHosts_InjectsHostGateway()
    {
        var inspect = new ContainerInspectResponse
        {
            HostConfig = new HostConfig
            {
                NetworkMode = "dockerpanel-network"
            }
        };

        var args = SelfUpdateService.BuildDockerRunArguments(inspect, "j4587698/dockerpanel:latest", "dockerpanel");

        Assert.Contains("--add-host \"host.docker.internal:host-gateway\"", args);
    }

    [Fact]
    public void BuildDockerRunArguments_HostNetwork_DoesNotInjectHostGatewayButPreservesCustomExtraHosts()
    {
        var inspect = new ContainerInspectResponse
        {
            HostConfig = new HostConfig
            {
                NetworkMode = "host",
                ExtraHosts = new List<string> { "custom.local:10.0.0.8" }
            }
        };

        var args = SelfUpdateService.BuildDockerRunArguments(inspect, "j4587698/dockerpanel:latest", "dockerpanel");

        Assert.Contains("--net host", args);
        Assert.Contains("--add-host \"custom.local:10.0.0.8\"", args);
        Assert.DoesNotContain("host.docker.internal", args);
    }

    [Fact]
    public void BuildDockerRunArguments_PreservesMountsFallbackWithoutDuplicatingBinds()
    {
        var inspect = new ContainerInspectResponse
        {
            HostConfig = new HostConfig
            {
                NetworkMode = "dockerpanel-network",
                Binds = new List<string>
                {
                    "/var/run/docker.sock:/var/run/docker.sock",
                    "dockerpanel_data:/app/Data:rw"
                }
            },
            Mounts = new List<MountPoint>
            {
                new()
                {
                    Type = "bind",
                    Source = "/var/run/docker.sock",
                    Destination = "/var/run/docker.sock",
                    RW = true
                },
                new()
                {
                    Type = "volume",
                    Name = "dockerpanel_data",
                    Source = "/var/lib/docker/volumes/dockerpanel_data/_data",
                    Destination = "/app/Data",
                    RW = true
                },
                new()
                {
                    Type = "volume",
                    Name = "dockerpanel_logs",
                    Source = "/var/lib/docker/volumes/dockerpanel_logs/_data",
                    Destination = "/app/Logs",
                    RW = true
                },
                new()
                {
                    Type = "bind",
                    Source = "/proc",
                    Destination = "/host/proc",
                    RW = false
                }
            }
        };

        var args = SelfUpdateService.BuildDockerRunArguments(inspect, "j4587698/dockerpanel:latest", "dockerpanel");

        Assert.Contains("-v \"/var/run/docker.sock:/var/run/docker.sock\"", args);
        Assert.Contains("-v \"dockerpanel_data:/app/Data:rw\"", args);
        Assert.Contains("-v \"dockerpanel_logs:/app/Logs\"", args);
        Assert.Contains("-v \"/proc:/host/proc:ro\"", args);
        // 已被 Binds 覆盖的 /app/Data 不应重复输出
        Assert.Equal(
            args.IndexOf("/app/Data", System.StringComparison.Ordinal),
            args.LastIndexOf("/app/Data", System.StringComparison.Ordinal));
    }
}
