using DockerPanel.API.Models;
using Docker.DotNet;
using Microsoft.Extensions.DependencyInjection;
using TinyDb;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using DockerPanel.API.Data;
using DockerPanel.API.Serialization;

namespace DockerPanel.API.Services;

/// <summary>
/// 基于 FluentDocker 的容器服务实现
/// </summary>
public class ContainerService : IContainerService
{
    private readonly IContainerEngine _engine;
    private readonly ILogger<ContainerService> _logger;
    private readonly IServiceProvider _serviceProvider;

    public ContainerService(
        IContainerEngine engine, 
        ILogger<ContainerService> logger,
        IServiceProvider serviceProvider)
    {
        _engine = engine;
        _logger = logger;
        _serviceProvider = serviceProvider;
    }

    private async Task<DockerClient> GetDockerClientAsync()
    {
        if (_engine is DockerEngine dockerEngine)
        {
            return await dockerEngine.GetClientAsync();
        }

        throw new NotSupportedException("当前容器引擎不支持该 Docker 原生操作");
    }

    public async Task<IEnumerable<ContainerInfo>> GetContainersAsync(string? nodeId = null, bool all = true, int limit = 100)
    {
        var containers = await _engine.ListContainersAsync(all, nodeId);
        return containers.Take(limit);
    }

    public async Task<ContainerInfo?> GetContainerAsync(string id, string? nodeId = null)
    {
        return await _engine.GetContainerAsync(id, nodeId);
    }

    public async Task<ContainerInfo> CreateContainerAsync(CreateContainerRequest request, IProgress<ImagePullProgress>? progress = null)
    {
        try
        {
            // 检查镜像是否存在
            var requestImage = request.Image ?? string.Empty;
            if (requestImage.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                requestImage = requestImage.Substring(8);
            else if (requestImage.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
                requestImage = requestImage.Substring(7);
            
            request.Image = requestImage;
            
            var localImage = await _engine.GetImageAsync(requestImage);
            if (localImage == null)
            {
                throw new InvalidOperationException($"镜像 {request.Image} 不存在，请先拉取镜像");
            }

            // 创建容器
            var containerId = await _engine.CreateContainerAsync(request);
            var container = await _engine.GetContainerAsync(containerId);
            
            if (container == null)
            {
                throw new InvalidOperationException("创建容器后无法获取容器信息");
            }
            return container;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "创建容器流程失败");
            throw;
        }
    }

    public async Task PullImageAsync(string name, string? tag = null, string? nodeId = null, IProgress<ImagePullProgress>? progress = null, string? registryId = null)
    {
        await _engine.PullImageAsync(name, tag, progress, registryId, nodeId);
    }

    public async Task<ContainerInfo> RecreateContainerAsync(string id, bool pullLatest = false, bool autoStart = true, string? overrideImage = null, IProgress<ImagePullProgress>? progress = null, CreateContainerRequest? configOverride = null)
    {
        var container = await GetContainerAsync(id);
        if (container == null)
        {
            throw new InvalidOperationException("容器未找到");
        }

        // 镜像引用可能是 sha256:<摘要>（容器以镜像 ID 启动）或 repo@sha256:...（以 digest 启动）。
        // 这两种形式继续用于 docker run 会把「ID 启动」这个状态一代代传下去，且后续 pull 无从下手。
        // 能解析出 repo:tag 就换掉，解析不出则保持原值（Docker 仍可重建，只是无法 pull 更新）。
        var effectiveImage = overrideImage ?? container.Image;
        if (!string.IsNullOrEmpty(effectiveImage) &&
            (ImageReferenceResolver.IsBareImageId(effectiveImage) || ImageReferenceResolver.IsDigestReference(effectiveImage)))
        {
            var resolvedImage = await ResolvePullableImageNameAsync(effectiveImage);
            if (!string.IsNullOrWhiteSpace(resolvedImage))
            {
                _logger.LogInformation("容器 {Id} 的镜像引用 {Original} 已解析为 {Resolved}", id, effectiveImage, resolvedImage);
                effectiveImage = resolvedImage;
            }
        }

        // Docker 在未显式指定 --hostname 时，会把「容器短 ID」写进 Config.Hostname。
        // 重建容器如果原样把它复制给新容器，新容器就会永远背着上一代容器的短 ID 当 hostname，
        // 并且一代代传下去 —— 于是容器内 `hostname` 与面板显示的真实容器 ID 永远对不上。
        // 这里识别出「自动生成的 hostname」（恰好 12 位小写十六进制）并丢弃，交回 Docker 重新分配。
        var inheritedHostname = container.HostName;
        if (!string.IsNullOrEmpty(inheritedHostname) &&
            System.Text.RegularExpressions.Regex.IsMatch(inheritedHostname, "^[0-9a-f]{12}$"))
        {
            _logger.LogInformation("容器 {Id} 的 hostname {Hostname} 是 Docker 自动生成的短 ID，重建时不再继承", id, inheritedHostname);
            inheritedHostname = null;
        }

        // 主网络：Docker 的 NetworkMode 只对 host/none 有语义，自定义网络必须通过 Network 传。
        // 否则 DockerEngine 会回落到面板默认网络，容器重建后网络隔离、静态 IP、别名全部丢失。
        const string DefaultNetworkName = "dockerpanel-network";
        string? primaryNetwork = null;
        List<string>? primaryNetworkAliases = null;
        var extraEndpoints = new List<NetworkEndpointConfig>();

        var networks = container.NetworkSettings?.Networks;
        if (networks != null && networks.Count > 0)
        {
            // 优先保留非面板默认网络：自定义网络通常承载服务发现与隔离，比默认网络更重要
            primaryNetwork = networks.Keys
                .FirstOrDefault(n => !string.Equals(n, DefaultNetworkName, StringComparison.OrdinalIgnoreCase))
                ?? networks.Keys.First();

            primaryNetworkAliases = FilterNetworkAliases(networks[primaryNetwork], id, container.Name);

            // 其余网络一并还原，否则多网络容器重建后会掉回单网络
            foreach (var networkName in networks.Keys)
            {
                if (string.Equals(networkName, primaryNetwork, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                extraEndpoints.Add(new NetworkEndpointConfig
                {
                    NetworkName = networkName,
                    Aliases = FilterNetworkAliases(networks[networkName], id, container.Name)
                });
            }
        }

        var resolvedNetworkMode = primaryNetwork ?? container.HostConfig?.NetworkMode ?? "bridge";
        if (string.Equals(resolvedNetworkMode, "host", StringComparison.OrdinalIgnoreCase))
        {
            // Docker 禁止 host 网络模式传入自定义 Hostname
            inheritedHostname = null;
        }

        // 构建创建请求。
        // 原则：原容器有的运行时配置必须全部带过去，漏一项就是重建后静默丢配置。
        var createRequest = new CreateContainerRequest
        {
            Name = container.Name?.TrimStart('/'),
            Image = effectiveImage,
            Entrypoint = container.Entrypoint,
            Command = container.Command,
            WorkingDir = container.WorkingDir,
            Hostname = inheritedHostname,
            NetworkMode = resolvedNetworkMode,
            Labels = container.Labels,
            User = container.User,
            Tty = container.Tty,
            Interactive = container.OpenStdin,
            AutoRemove = container.HostConfig?.AutoRemove ?? false,
            Privileged = container.HostConfig?.Privileged ?? false,
            ReadOnlyRootfs = container.HostConfig?.ReadOnlyRootfs ?? false,
            HostPid = string.Equals(container.HostConfig?.PidMode, "host", StringComparison.OrdinalIgnoreCase),
            Init = container.HostConfig?.Init ?? false,
            StopSignal = container.StopSignal,
            StopTimeout = container.StopTimeout,
            Runtime = container.HostConfig?.Runtime,
            Dns = container.HostConfig?.Dns,
            DnsSearch = container.HostConfig?.DnsSearch,
            ExtraHosts = container.HostConfig?.ExtraHosts,
            CapAdd = container.HostConfig?.CapAdd,
            CapDrop = container.HostConfig?.CapDrop,
            Devices = container.HostConfig?.Devices,
            Tmpfs = container.HostConfig?.Tmpfs?
                .Select(t => new TmpfsMount { ContainerPath = t.Key, Options = t.Value })
                .ToList(),
            Ulimits = container.HostConfig?.Ulimits,
            Resources = container.Resources,
            LogConfig = container.LogConfig
        };

        // 自定义网络需要显式带上网络名与别名。
        // host / none / bridge / default 交给 DockerEngine 走既有分支，保持与面板创建时一致。
        if (!string.IsNullOrEmpty(primaryNetwork) &&
            !string.Equals(primaryNetwork, "host", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(primaryNetwork, "none", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(primaryNetwork, "bridge", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(primaryNetwork, "default", StringComparison.OrdinalIgnoreCase))
        {
            createRequest.Network = new ContainerNetworkConfig
            {
                NetworkId = primaryNetwork,
                Aliases = primaryNetworkAliases,
                AdditionalEndpoints = extraEndpoints.Count > 0 ? extraEndpoints : null
            };
        }

        if (container.Environment != null && container.Environment.Count > 0)
        {
            createRequest.Environment = new Dictionary<string, string>();
            foreach (var env in container.Environment)
            {
                var idx = env.IndexOf('=');
                if (idx > 0)
                {
                    createRequest.Environment[env.Substring(0, idx)] = env.Substring(idx + 1);
                }
            }
        }

        if (container.Ports != null && container.Ports.Count > 0)
        {
            createRequest.Ports = container.Ports
                .Where(p => p.PublicPort > 0)
                .Select(p => new PortMapping
                {
                    ContainerPort = p.PrivatePort.ToString(),
                    HostPort = p.PublicPort.ToString(),
                    Protocol = p.Type ?? "tcp",
                    // 绑定 IP 必须保留：原本只绑 127.0.0.1 的端口，一旦丢成 0.0.0.0 等于把内网服务暴露到公网
                    HostIp = string.IsNullOrWhiteSpace(p.Ip) ? null : p.Ip
                }).ToList();
        }

        if (container.Mounts != null && container.Mounts.Count > 0)
        {
            createRequest.Volumes = container.Mounts
                .Select(m => new VolumeMapping
                {
                    HostPath = m.Source ?? "",
                    ContainerPath = m.Destination ?? "",
                    ReadOnly = !m.Rw
                }).ToList();
        }

        if (container.RestartPolicy != null)
        {
            createRequest.RestartPolicy = new RestartPolicy
            {
                Name = container.RestartPolicy.Name ?? "no",
                MaximumRetryCount = container.RestartPolicy.MaximumRetryCount
            };
        }

        // 健康检查：ContainerInfo 里存的是 Docker 原始数组形式，这里还原成创建请求的字符串形式
        if (container.Health?.Test is { Count: > 0 } healthTest &&
            !string.Equals(healthTest[0], "NONE", StringComparison.OrdinalIgnoreCase))
        {
            createRequest.HealthCheck = new HealthCheckConfig
            {
                Test = healthTest[0] switch
                {
                    "CMD" => "CMD " + string.Join(' ', healthTest.Skip(1)),
                    "CMD-SHELL" => "CMD-SHELL " + string.Join(' ', healthTest.Skip(1)),
                    _ => string.Join(' ', healthTest)
                },
                Interval = (int)container.Health.Interval,
                Timeout = (int)container.Health.Timeout,
                Retries = container.Health.Retries,
                StartPeriod = (int)container.Health.StartPeriod
            };
        }

        // 编辑容器场景：前端传入用户修改后的完整创建配置时优先使用，
        // 否则沿用上面从原容器推导的配置（镜像更新等纯重建场景）。
        if (configOverride != null)
        {
            createRequest = configOverride;

            // 防止把上一代容器自动生成的短 ID hostname 继续传下去（与推导路径同一规则）
            if (!string.IsNullOrEmpty(createRequest.Hostname) &&
                System.Text.RegularExpressions.Regex.IsMatch(createRequest.Hostname, "^[0-9a-f]{12}$"))
            {
                createRequest.Hostname = null;
            }
        }

        // 拉取最新镜像
        if (pullLatest && !string.IsNullOrEmpty(container.Image))
        {
            // 拉取失败会在此之前中断，容器尚未删除，不会造成不可恢复的状态
            var (pullName, pullTag) = ImageReferenceResolver.Split(effectiveImage ?? container.Image);
            await PullImageAsync(pullName, pullTag, progress: progress);
        }

        // 备份原容器域名映射
        // 注意：容器可能已被外部（如 docker compose up -d）重建过，导致映射里存的 ContainerId 早已失效，
        // 因此除按 ID 匹配外，还要按容器名匹配，否则映射会在重建后彻底丢失。
        var dbContext = _serviceProvider.GetRequiredService<TinyDbContext>();
        var mappingsCollection = dbContext.GetCollection<DomainMapping>("domain_mappings");
        var oldMappings = mappingsCollection.Find(m => m.ContainerId == id).ToList();

        var containerName = container.Name?.TrimStart('/');
        if (!string.IsNullOrEmpty(containerName))
        {
            var byName = mappingsCollection.Find(m => m.ContainerName == containerName).ToList();
            foreach (var mapping in byName)
            {
                if (oldMappings.All(m => m.Id != mapping.Id))
                {
                    _logger.LogWarning("域名映射 {Domain} 记录的 ContainerId({Stale}) 与当前容器 {Id} 不一致，按容器名 {Name} 恢复",
                        mapping.Domain, mapping.ContainerId, id, containerName);
                    oldMappings.Add(mapping);
                }
            }
        }

        // 删除旧容器。
        // 这里刻意不走 RemoveContainerAsync：那个方法会顺手把 domain_mappings 记录删掉，
        // 一旦紧接着创建新容器失败，域名映射就永久丢失（YARP 路由与 HTTPS 一起没）。
        // 重建场景下映射必须原地保留，等新容器起来后只更新 ContainerId 即可。
        await _engine.RemoveContainerAsync(id, force: true);

        // 创建新容器
        ContainerInfo newContainer;
        try
        {
            newContainer = await CreateContainerAsync(createRequest);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "重建容器 {Id} 失败，新容器未创建。域名映射已保留原记录（ContainerId 仍指向已删除的旧容器），待同名容器重建后会自动修复",
                id);
            throw;
        }

        // 恢复域名映射：映射记录一直在库里，这里只做原地更新
        if (oldMappings.Count > 0)
        {
            var reverseProxyFactory = _serviceProvider.GetRequiredService<IReverseProxyFactory>();
            foreach (var mapping in oldMappings)
            {
                mapping.ContainerId = newContainer.Id;
                mapping.ContainerName = newContainer.Name ?? "unknown";

                // DestinationAddress 存的是「容器名:端口」，若历史记录里残留旧名字，一并纠正，
                // 否则反代会一直指向一个不存在的容器名
                if (!string.IsNullOrEmpty(containerName) &&
                    mapping.DestinationAddress.StartsWith($"{containerName}:", StringComparison.Ordinal))
                {
                    mapping.DestinationAddress = $"{mapping.ContainerName}:{mapping.ContainerPort}";
                }

                mapping.UpdatedAt = DateTime.UtcNow;

                // 记录可能已被外部清理，Update 会失败，需要回落到 Insert
                var updated = await reverseProxyFactory.UpdateDomainMappingAsync(mapping);
                if (!updated)
                {
                    await reverseProxyFactory.AddDomainMappingAsync(mapping);
                }
            }
        }

        // 启动新容器
        if (container.State == "running" || autoStart)
        {
            await StartContainerAsync(newContainer.Id);
        }

        return newContainer;
    }

    /// <summary>
    /// 把容器上的镜像引用解析成可拉取的 <c>repo:tag</c>。
    /// 镜像以 ID 启动时 <c>Image</c> 字段是 <c>sha256:...</c>，以 digest 启动时是
    /// <c>repo@sha256:...</c>，直接切分会拼出「sha256」这种不存在的仓库。
    /// </summary>
    private Task<string?> ResolvePullableImageNameAsync(string? reference)
        => ImageReferenceResolver.ResolvePullableAsync(reference, async imageId =>
        {
            var image = await _engine.GetImageAsync(imageId);
            return image?.RepoTags;
        });

    /// <summary>
    /// 过滤网络别名：去掉 Docker 自动生成的短 ID 与容器名，只保留用户自定义的别名。
    /// </summary>
    private static List<string>? FilterNetworkAliases(NetworkEndpoint? endpoint, string containerId, string? containerName)
    {
        var aliases = endpoint?.Aliases?
            .Where(a => !string.IsNullOrWhiteSpace(a) && !IsAutoGeneratedAlias(a, containerId, containerName))
            .Distinct(StringComparer.Ordinal)
            .ToList();

        return aliases is { Count: > 0 } ? aliases : null;
    }

    /// <summary>
    /// 判断网络别名是否由 Docker 自动生成（容器短 ID 或容器名）。
    /// 这类别名不能继承，否则新容器会一直背着上一代容器的短 ID。
    /// </summary>
    private static bool IsAutoGeneratedAlias(string alias, string containerId, string? containerName)
    {
        if (alias.Length == 12 && alias.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f'))
        {
            return true;
        }

        var shortId = containerId.Length > 12 ? containerId[..12] : containerId;
        if (string.Equals(alias, shortId, StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        var plainName = containerName?.TrimStart('/');
        return !string.IsNullOrEmpty(plainName) && string.Equals(alias, plainName, StringComparison.Ordinal);
    }

    public async Task StartContainerAsync(string id, string? nodeId = null)
    {
        try
        {
            await _engine.StartContainerAsync(id, nodeId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "启动容器 {Id} 失败", id);
            throw;
        }
    }

    public async Task StopContainerAsync(string id, int timeout = 30, string? nodeId = null)
    {
        try
        {
            await _engine.StopContainerAsync(id, timeout, nodeId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "停止容器 {Id} 失败", id);
            throw;
        }
    }

    public async Task RestartContainerAsync(string id, int timeout = 30, string? nodeId = null)
    {
        try
        {
            await _engine.RestartContainerAsync(id, timeout, nodeId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "重启容器 {Id} 失败", id);
            throw;
        }
    }

    public async Task RemoveContainerAsync(string id, bool force = false, bool removeVolumes = false, string? nodeId = null)
    {
        // 先清理域名映射（使用延迟解析避免循环依赖）
        try
        {
            var domainMappingService = _serviceProvider.GetService<DomainMappingService>();
            if (domainMappingService != null)
            {
                await domainMappingService.RemoveDomainMappingAsync(id);
                _logger.LogInformation("已清理容器 {Id} 的域名映射", id);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "清理容器 {Id} 的域名映射失败，继续删除容器", id);
        }

        // 删除容器
        await _engine.RemoveContainerAsync(id, force, nodeId);
    }

    public async Task<ContainerLogs> GetContainerLogsAsync(string id, DateTime? since = null, DateTime? until = null, int tail = 100, bool follow = false, string? nodeId = null)
    {
        try
        {
            return await _engine.GetContainerLogsAsync(id, since, until, tail, follow, nodeId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取容器 {Id} 日志失败", id);
            throw;
        }
    }

    public async Task<ContainerStats> GetContainerStatsAsync(string id, string? nodeId = null)
    {
        try
        {
            return await _engine.GetContainerStatsAsync(id, nodeId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取容器 {Id} 统计信息失败", id);
            throw;
        }
    }

    public async Task<ExecResult> ExecuteCommandAsync(string id, ExecCommandRequest command, string? nodeId = null)
    {
        try
        {
            return await _engine.ExecuteCommandAsync(id, command, nodeId);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "在容器 {Id} 中执行命令失败", id);
            throw;
        }
    }

    public async Task UpdateContainerResourcesAsync(string id, UpdateContainerResourcesRequest request)
    {
        try
        {
            await _engine.UpdateContainerResourcesAsync(id, request);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "更新容器 {Id} 资源配置失败", id);
            throw;
        }
    }

    public async Task<ResourceLimits?> GetContainerResourcesAsync(string id)
    {
        try
        {
            return await _engine.GetContainerResourcesAsync(id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取容器 {Id} 资源配置失败", id);
            return null;
        }
    }

    public async Task<HealthCheckStatus?> GetContainerHealthStatusAsync(string id)
    {
        try
        {
            return await _engine.GetContainerHealthStatusAsync(id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取容器 {Id} 健康检查状态失败", id);
            return null;
        }
    }

    public async Task<IEnumerable<HealthCheckLog>> GetContainerHealthLogsAsync(string id, DateTime? since = null, DateTime? until = null, int limit = 100)
    {
        try
        {
            return await _engine.GetContainerHealthLogsAsync(id, since, until, limit);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取容器 {Id} 健康检查日志失败", id);
            throw;
        }
    }

    public async Task<HealthCheckStats?> GetContainerHealthStatsAsync(string id)
    {
        try
        {
            return await _engine.GetContainerHealthStatsAsync(id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取容器 {Id} 健康检查统计失败", id);
            return null;
        }
    }

    public async Task UpdateContainerHealthCheckAsync(string id, HealthCheckConfig config)
    {
        try
        {
            await _engine.UpdateContainerHealthCheckAsync(id, config);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "更新容器 {Id} 健康检查配置失败", id);
            throw;
        }
    }

    public async Task RemoveContainerHealthCheckAsync(string id)
    {
        try
        {
            await _engine.RemoveContainerHealthCheckAsync(id);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "移除容器 {Id} 健康检查配置失败", id);
            throw;
        }
    }

    public async Task<ContainerEngineHealthStatus> GetEngineHealthStatusAsync()
    {
        try
        {
            var isAvailable = await _engine.IsAvailableAsync();
            var engineName = _engine.EngineName;
            return new ContainerEngineHealthStatus
            {
                IsHealthy = isAvailable,
                TotalEngines = 1,
                AvailableEngines = isAvailable ? 1 : 0,
                EngineStatuses = new Dictionary<string, bool> { [engineName] = isAvailable },
                DefaultEngine = engineName,
                DefaultEngineAvailable = isAvailable
            };
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取容器引擎健康状态失败");
            return new ContainerEngineHealthStatus
            {
                IsHealthy = false,
                TotalEngines = 1,
                AvailableEngines = 0,
                EngineStatuses = new Dictionary<string, bool> { ["unknown"] = false },
                DefaultEngine = "unknown",
                DefaultEngineAvailable = false
            };
        }
    }

    public async Task PauseContainerAsync(string id)
    {
        _logger.LogInformation("暂停容器 {Id}", id);
        var client = await GetDockerClientAsync();
        await client.Containers.PauseContainerAsync(id);
    }

    public async Task UnpauseContainerAsync(string id)
    {
        _logger.LogInformation("恢复容器 {Id}", id);
        var client = await GetDockerClientAsync();
        await client.Containers.UnpauseContainerAsync(id);
    }

    public async Task RenameContainerAsync(string id, string newName)
    {
        _logger.LogInformation("重命名容器 {Id} 为 {Name}", id, newName);

        // 改名之前先取旧名字：域名映射的 DestinationAddress 存的是「容器名:端口」，
        // 改名后如果不跟着改，Docker DNS 解析不到旧名字，该域名的反向代理会立刻 502。
        var container = await GetContainerAsync(id);
        var oldName = container?.Name?.TrimStart('/');
        var normalizedName = newName.TrimStart('/');

        var client = await GetDockerClientAsync();
        await client.Containers.RenameContainerAsync(id, new Docker.DotNet.Models.ContainerRenameParameters
        {
            NewName = newName
        }, CancellationToken.None);

        await SyncDomainMappingsAfterRenameAsync(id, oldName, normalizedName);
    }

    /// <summary>
    /// 容器改名后同步域名映射：更新 ContainerName 与 DestinationAddress。
    /// </summary>
    private async Task SyncDomainMappingsAfterRenameAsync(string containerId, string? oldName, string newName)
    {
        try
        {
            var dbContext = _serviceProvider.GetRequiredService<TinyDbContext>();
            var collection = dbContext.GetCollection<DomainMapping>("domain_mappings");

            // 按 ID 找；同时按旧名字兜底（历史记录里 ContainerId 可能已失效）
            var mappings = collection.Find(m => m.ContainerId == containerId).ToList();
            if (!string.IsNullOrEmpty(oldName) && !string.Equals(oldName, newName, StringComparison.Ordinal))
            {
                foreach (var byName in collection.Find(m => m.ContainerName == oldName).ToList())
                {
                    if (mappings.All(m => m.Id != byName.Id))
                    {
                        mappings.Add(byName);
                    }
                }
            }

            if (mappings.Count == 0)
            {
                return;
            }

            var reverseProxyFactory = _serviceProvider.GetRequiredService<IReverseProxyFactory>();
            var changed = 0;

            foreach (var mapping in mappings)
            {
                var addressChanged = false;

                // 只替换以旧容器名开头的目标地址；host.docker.internal 这类不需要动
                if (!string.IsNullOrEmpty(oldName) &&
                    mapping.DestinationAddress.StartsWith($"{oldName}:", StringComparison.Ordinal))
                {
                    mapping.DestinationAddress = $"{newName}:{mapping.ContainerPort}";
                    addressChanged = true;
                }

                if (addressChanged || !string.Equals(mapping.ContainerName, newName, StringComparison.Ordinal))
                {
                    mapping.ContainerName = newName;
                    mapping.ContainerId = containerId;
                    mapping.UpdatedAt = DateTime.UtcNow;
                    await reverseProxyFactory.UpdateDomainMappingAsync(mapping);
                    changed++;
                }
            }

            if (changed > 0)
            {
                _logger.LogInformation("容器 {Id} 改名 {Old} -> {New}，已同步 {Count} 条域名映射的目标地址",
                    containerId, oldName, newName, changed);
            }
        }
        catch (Exception ex)
        {
            // 改名本身已经成功，这里失败不能反向报错，但必须留下明确日志，
            // 否则线上只会看到反代 502 而查不到原因
            _logger.LogError(ex, "容器 {Id} 改名后同步域名映射失败，反代可能指向旧容器名", containerId);
        }
    }

    public async Task<IEnumerable<ContainerProcess>> GetContainerProcessesAsync(string id)
    {
        _logger.LogInformation("获取容器 {Id} 进程列表", id);
        var top = await GetContainerTopAsync(id, "aux");
        return top.Processes.Select(process => new ContainerProcess
        {
            User = GetProcessColumn(top.Titles, process, "UID", "USER"),
            Pid = GetProcessColumn(top.Titles, process, "PID"),
            CpuTime = GetProcessColumn(top.Titles, process, "TIME"),
            Command = process.Count > 0 ? process[^1] : string.Empty
        }).ToList();
    }

    public async Task<IEnumerable<FileSystemChange>> GetContainerChangesAsync(string id)
    {
        _logger.LogInformation("获取容器 {Id} 文件变更", id);
        
        var changes = await _engine.GetContainerChangesAsync(id);
        
        return changes.Select(c => new FileSystemChange
        {
            Path = c.Key,
            Kind = c.Value, // A=新增, C=修改, D=删除
            Timestamp = DateTime.UtcNow
        }).ToList();
    }

    public async Task<byte[]> ExportContainerAsync(string id)
    {
        _logger.LogInformation("导出容器 {Id}", id);
        var client = await GetDockerClientAsync();
        await using var stream = await client.Containers.ExportContainerAsync(id);
        using var memoryStream = new MemoryStream();
        await stream.CopyToAsync(memoryStream);
        return memoryStream.ToArray();
    }

    public async Task UpdateContainerAsync(string id, UpdateContainerRequest request)
    {
        _logger.LogInformation("更新容器 {Id}", id);
        await UpdateContainerResourcesAsync(id, new UpdateContainerResourcesRequest
        {
            RestartPolicy = ToRestartPolicyRequest(request.RestartPolicy),
            Memory = ParseNullableLong(request.Resources?.MemoryLimit),
            MemoryReservation = ParseNullableLong(request.Resources?.MemoryReservation),
            MemorySwap = ParseNullableLong(request.Resources?.MemorySwap),
            CpuShares = ParseNullableLong(request.Resources?.CpuShares),
            CpuQuota = ParseNullableLong(request.Resources?.CpuQuota),
            CpuPeriod = ParseNullableLong(request.Resources?.CpuPeriod),
            CpusetCpus = request.Resources?.CpusetCpus
        });
    }

    public async Task<ContainerResourceUsage> GetContainerResourceUsageAsync(string id)
    {
        _logger.LogInformation("获取容器 {Id} 资源使用情况", id);
        var stats = await GetContainerStatsAsync(id);
        return new ContainerResourceUsage
        {
            ContainerId = id,
            ContainerName = stats.ContainerName,
            CpuUsagePercent = stats.CpuStats.PercentCpu,
            MemoryUsage = stats.MemoryStats.Usage,
            MemoryLimit = stats.MemoryStats.Limit,
            MemoryUsagePercent = stats.MemoryStats.PercentMemory,
            NetworkRxBytes = stats.Networks.Sum(n => n.RxBytes),
            NetworkTxBytes = stats.Networks.Sum(n => n.TxBytes),
            DiskReadBytes = stats.BlockIo.Sum(b => b.ReadBytes),
            DiskWriteBytes = stats.BlockIo.Sum(b => b.WriteBytes)
        };
    }

    public async Task<ContainerTop> GetContainerTopAsync(string id, string? psArgs = null)
    {
        _logger.LogInformation("获取容器 {Id} 进程信息", id);
        var client = await GetDockerClientAsync();
        var response = await client.Containers.ListProcessesAsync(id, new Docker.DotNet.Models.ContainerListProcessesParameters
        {
            PsArgs = psArgs ?? "aux"
        });
        return new ContainerTop
        {
            ContainerId = id,
            Titles = response.Titles?.ToList() ?? new List<string>(),
            Processes = response.Processes?.Select(p => p.ToList()).ToList() ?? new List<List<string>>()
        };
    }

    public async Task<ContainerInspect> InspectContainerAsync(string id)
    {
        _logger.LogInformation("检查容器 {Id}", id);
        var client = await GetDockerClientAsync();
        var response = await client.Containers.InspectContainerAsync(id);
        return new ContainerInspect
        {
            Id = response.ID,
            Created = response.Created,
            Path = response.Path ?? string.Empty,
            Args = response.Args?.ToList() ?? new List<string>(),
            State = response.State?.Status ?? string.Empty,
            Image = response.Image ?? string.Empty,
            Name = response.Name ?? string.Empty,
            Config = ToObjectDictionary(response.Config),
            HostConfig = ToObjectDictionary(response.HostConfig),
            NetworkSettings = ToObjectDictionary(response.NetworkSettings)
        };
    }

    public async Task<ContainerStatsSummary> GetContainerStatsSummaryAsync(string id)
    {
        _logger.LogInformation("获取容器 {Id} 统计摘要", id);
        var stats = await GetContainerStatsAsync(id);
        return new ContainerStatsSummary
        {
            ContainerId = id,
            ContainerName = stats.ContainerName,
            CpuUsage = stats.CpuStats.PercentCpu,
            MemoryUsage = stats.MemoryStats.Usage,
            MemoryLimit = stats.MemoryStats.Limit,
            NetworkRx = stats.Networks.Sum(n => n.RxBytes),
            NetworkTx = stats.Networks.Sum(n => n.TxBytes),
            BlockRead = stats.BlockIo.Sum(b => b.ReadBytes),
            BlockWrite = stats.BlockIo.Sum(b => b.WriteBytes),
            Timestamp = stats.Timestamp
        };
    }

    public async Task<IEnumerable<ContainerEvent>> GetContainerEventsAsync(DateTime? since = null, DateTime? until = null, string? filters = null)
    {
        _logger.LogInformation("获取容器事件");
        return new List<ContainerEvent>();
    }

    public async Task<ContainerStatsHistory> GetContainerStatsHistoryAsync(string id, DateTime? since = null, DateTime? until = null)
    {
        _logger.LogInformation("获取容器 {Id} 历史统计", id);
        var current = await GetContainerStatsAsync(id);
        return new ContainerStatsHistory
        {
            ContainerId = id,
            Stats = new List<ContainerStats> { current },
            StartTime = since ?? current.Timestamp,
            EndTime = until ?? current.Timestamp
        };
    }

    public async Task<bool> ContainerExistsAsync(string id)
    {
        var container = await GetContainerAsync(id);
        return container != null;
    }

    public async Task<IEnumerable<ContainerPortBinding>> GetContainerPortBindingsAsync(string id)
    {
        _logger.LogInformation("获取容器 {Id} 端口绑定", id);
        var client = await GetDockerClientAsync();
        var container = await client.Containers.InspectContainerAsync(id);
        var ports = container.NetworkSettings?.Ports ?? new Dictionary<string, IList<Docker.DotNet.Models.PortBinding>>();
        return ports.SelectMany(kv => (kv.Value ?? new List<Docker.DotNet.Models.PortBinding>()).Select(binding =>
        {
            var parts = kv.Key.Split('/');
            return new ContainerPortBinding
            {
                ContainerPort = parts[0],
                Protocol = parts.Length > 1 ? parts[1] : "tcp",
                HostIp = binding.HostIP ?? string.Empty,
                HostPort = binding.HostPort ?? string.Empty
            };
        })).ToList();
    }

    public async Task UpdateContainerRestartPolicyAsync(string id, RestartPolicy policy)
    {
        _logger.LogInformation("更新容器 {Id} 重启策略", id);
        await UpdateContainerResourcesAsync(id, new UpdateContainerResourcesRequest { RestartPolicy = ToRestartPolicyRequest(policy) });
    }

    public async Task UpdateContainerLabelsAsync(string id, Dictionary<string, string> labels)
    {
        _logger.LogInformation("更新容器 {Id} 标签", id);
        await CommitContainerAsync(id, new ContainerCommitRequest { ContainerId = id, Labels = labels });
    }

    public async Task UpdateContainerEnvironmentAsync(string id, Dictionary<string, string> environment)
    {
        _logger.LogInformation("更新容器 {Id} 环境变量", id);
        throw new NotSupportedException("Docker 不支持对已创建容器热更新环境变量，请重建容器应用新环境变量。");
    }

    public async Task<ContainerDiff> DiffContainerAsync(string id)
    {
        _logger.LogInformation("比较容器 {Id} 文件系统差异", id);
        var changes = await GetContainerChangesAsync(id);
        return new ContainerDiff
        {
            ContainerId = id,
            Additions = changes.Where(c => c.Kind == "A").Select(c => c.Path).ToList(),
            Deletions = changes.Where(c => c.Kind == "D").Select(c => c.Path).ToList(),
            Modifications = changes.Where(c => c.Kind == "C").Select(c => c.Path).ToList()
        };
    }

    public async Task<ContainerCommitResult> CommitContainerAsync(string id, ContainerCommitRequest request)
    {
        _logger.LogInformation("提交容器 {Id} 为镜像", id);
        var client = await GetDockerClientAsync();
        var response = await client.Images.CommitContainerChangesAsync(new Docker.DotNet.Models.CommitContainerChangesParameters
        {
            ContainerID = id,
            RepositoryName = request.Repository!,
            Tag = request.Tag!,
            Comment = request.Message!,
            Author = request.Author!,
            Pause = request.Pause,
            Labels = request.Labels!
        });
        return new ContainerCommitResult
        {
            ImageId = response.ID,
            Repository = request.Repository ?? string.Empty,
            Tag = request.Tag ?? string.Empty,
            CreatedAt = DateTime.UtcNow
        };
    }

    public async Task<ContainerBatchOperationResult> BatchOperationAsync(BatchContainerOperationRequest request)
    {
        _logger.LogInformation("批量容器操作");
        var result = new ContainerBatchOperationResult { TotalCount = request.ContainerIds.Count };
        foreach (var containerId in request.ContainerIds)
        {
            try
            {
                switch (request.Operation.ToLowerInvariant())
                {
                    case "start":
                        await StartContainerAsync(containerId);
                        break;
                    case "stop":
                        await StopContainerAsync(containerId, request.Timeout ?? 30);
                        break;
                    case "restart":
                        await RestartContainerAsync(containerId, request.Timeout ?? 30);
                        break;
                    case "remove":
                    case "delete":
                        await RemoveContainerAsync(containerId, request.Force ?? false);
                        break;
                    case "pause":
                        await PauseContainerAsync(containerId);
                        break;
                    case "unpause":
                        await UnpauseContainerAsync(containerId);
                        break;
                    default:
                        throw new NotSupportedException($"不支持的批量操作: {request.Operation}");
                }

                result.SuccessCount++;
                result.SuccessfulCount++;
                result.Successful.Add(containerId);
                result.Results.Add(new ContainerBatchOperationItem { ContainerId = containerId, Success = true });
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "批量操作失败: {Operation} {ContainerId}", request.Operation, containerId);
                result.FailureCount++;
                result.FailedCount++;
                result.Failed.Add(new BatchOperationError { ContainerId = containerId, Error = ex.Message, Message = ex.Message });
                result.Errors.Add($"{containerId}: {ex.Message}");
                result.Results.Add(new ContainerBatchOperationItem { ContainerId = containerId, Success = false, Error = ex.Message });
            }
        }

        result.Success = result.FailureCount == 0;
        return result;
    }

    private static string GetProcessColumn(IReadOnlyList<string> titles, IReadOnlyList<string> row, params string[] names)
    {
        var index = titles.Select((title, i) => new { title, i })
            .FirstOrDefault(x => names.Any(n => string.Equals(x.title, n, StringComparison.OrdinalIgnoreCase)))?.i ?? -1;
        return index >= 0 && index < row.Count ? row[index] : string.Empty;
    }

    private static Dictionary<string, object> ToObjectDictionary(Docker.DotNet.Models.ContainerConfig? value) =>
        ToObjectDictionaryCore(value, DockerPanelJsonContext.Default.ContainerConfig);

    private static Dictionary<string, object> ToObjectDictionary(Docker.DotNet.Models.HostConfig? value) =>
        ToObjectDictionaryCore(value, DockerPanelJsonContext.Default.HostConfig);

    private static Dictionary<string, object> ToObjectDictionary(Docker.DotNet.Models.NetworkSettings? value) =>
        ToObjectDictionaryCore(value, DockerPanelJsonContext.Default.NetworkSettings);

    private static Dictionary<string, object> ToObjectDictionaryCore<T>(T? value, JsonTypeInfo<T> typeInfo)
    {
        if (value == null) return new Dictionary<string, object>();
        // 静态 JsonTypeInfo 分派：运行时类型必须是 DockerPanelJsonContext 中注册的类型，
        // 避免 AOT 下无元数据崩溃；反序列化直接复用 DictionaryObjectConverter（AOT 安全，不经过反射解析器）。
        var json = JsonSerializer.Serialize(value, typeInfo);
        var reader = new Utf8JsonReader(System.Text.Encoding.UTF8.GetBytes(json));
        return DictionaryObjectConverter.ReadInstance(ref reader, JsonSerializers.Options) ?? new Dictionary<string, object>();
    }

    private static long? ParseNullableLong(string? value)
    {
        return long.TryParse(value, out var parsed) ? parsed : null;
    }

    private static RestartPolicyRequest? ToRestartPolicyRequest(RestartPolicy? policy)
    {
        return policy == null
            ? null
            : new RestartPolicyRequest
            {
                Name = policy.Name,
                MaximumRetryCount = policy.MaximumRetryCount ?? 0
            };
    }

    public async Task<ContainerFileListResponse> GetContainerFilesAsync(string id, string path, string? nodeId = null)
    {
        // 直接调用 engine 的实现，使用 stat 命令获取文件信息
        return await _engine.GetContainerFilesAsync(id, path, nodeId);
    }

    private ContainerFileInfo? ParseLsLine(string line, string basePath)
    {
        // 解析 ls -la --full-time 输出
        // 格式: drwxr-xr-x  2 root root 4096 2026-01-27 21:19:34 +0000 dirname
        // 格式: -rw-r--r--  1 root root 1234 2026-01-27 21:19:34 +0000 filename
        // 格式: lrwxrwxrwx  1 root root   12 2026-01-27 21:19:34 +0000 link -> target
        var parts = line.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries);
        // --full-time 格式至少需要 9 列: 权限 链接 用户 组 大小 日期 时间 时区 文件名
        if (parts.Length < 9) return null;

        var permissions = parts[0];
        var isDir = permissions.StartsWith('d');
        var isLink = permissions.StartsWith('l');
        
        // 获取文件名（可能包含空格，从第8列开始）
        var name = string.Join(" ", parts.Skip(8));
        
        // 跳过 . 和 ..
        if (name == "." || name == "..") return null;

        // 解析大小
        long size = 0;
        if (long.TryParse(parts[4], out var parsedSize))
        {
            size = parsedSize;
        }

        // 解析 --full-time 格式的修改时间: parts[5]=日期(YYYY-MM-DD), parts[6]=时间(HH:MM:SS)
        DateTime? modified = ParseDateTimeFull(parts[5], parts[6]);

        return new ContainerFileInfo
        {
            Name = name,
            Path = basePath.TrimEnd('/') + "/" + name,
            Type = isDir ? "directory" : "file",
            Size = size,
            Permissions = permissions,
            Owner = parts[2],
            Group = parts[3],
            Modified = modified
        };
    }
    
    /// <summary>
    /// 解析 --full-time 格式的日期时间 (YYYY-MM-DD HH:MM:SS)
    /// </summary>
    private static DateTime? ParseDateTimeFull(string date, string time)
    {
        try
        {
            // 日期格式: YYYY-MM-DD
            var dateParts = date.Split('-');
            if (dateParts.Length != 3) return null;
            
            if (!int.TryParse(dateParts[0], out var year)) return null;
            if (!int.TryParse(dateParts[1], out var month)) return null;
            if (!int.TryParse(dateParts[2], out var day)) return null;
            
            // 时间格式: HH:MM:SS
            var timeParts = time.Split(':');
            if (timeParts.Length < 3) return null;
            
            if (!int.TryParse(timeParts[0], out var hour)) return null;
            if (!int.TryParse(timeParts[1], out var minute)) return null;
            if (!int.TryParse(timeParts[2], out var second)) return null;
            
            return new DateTime(year, month, day, hour, minute, second);
        }
        catch { }
        return null;
    }

    public async Task<byte[]> DownloadContainerFileAsync(string id, string path, string? nodeId = null)
    {
        _logger.LogInformation("下载容器 {Id} 文件: {Path}", id, path);
        return await _engine.DownloadContainerFileAsync(id, path, nodeId);
    }

    public async Task UploadContainerFileAsync(string id, string path, string fileName, byte[] content, string? nodeId = null)
    {
        _logger.LogInformation("上传文件到容器 {Id}: {Path}/{FileName}", id, path, fileName);
        await _engine.UploadContainerFileAsync(id, path, fileName, content, nodeId);
    }

    public async Task CreateContainerFolderAsync(string id, string path, string name, string? nodeId = null)
    {
        _logger.LogInformation("在容器 {Id} 创建文件夹: {Path}/{Name}", id, path, name);
        await _engine.CreateContainerFolderAsync(id, path, name, nodeId);
    }

    public async Task RenameContainerFileAsync(string id, string path, string oldName, string newName, string? nodeId = null)
    {
        _logger.LogInformation("重命名容器 {Id} 文件: {Path}/{OldName} -> {NewName}", id, path, oldName, newName);
        await _engine.RenameContainerFileAsync(id, path, oldName, newName, nodeId);
    }

    public async Task DeleteContainerFileAsync(string id, string path, bool recursive = false, string? nodeId = null)
    {
        _logger.LogInformation("删除容器 {Id} 文件: {Path}", id, path);
        await _engine.DeleteContainerFileAsync(id, path, recursive, nodeId);
    }

    public async Task<List<ContainerMountInfo>> GetContainerMountsAsync(string id, string? nodeId = null)
    {
        _logger.LogInformation("获取容器 {Id} 挂载点信息", id);
        
        var mounts = new List<ContainerMountInfo>();
        
        try
        {
            var container = await GetContainerAsync(id, nodeId);
            if (container?.Mounts != null)
            {
                foreach (var mount in container.Mounts)
                {
                    mounts.Add(new ContainerMountInfo
                    {
                        Destination = mount.Destination ?? "",
                        Source = mount.Source,
                        Type = mount.Type ?? "volume",
                        Name = mount.Name,
                        Rw = mount.Rw,
                        Driver = mount.Driver
                    });
                }
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "获取容器挂载点信息失败");
        }

        return mounts;
    }

    public async Task<string> GetContainerFileContentAsync(string id, string path, string? nodeId = null)
    {
        _logger.LogInformation("获取容器 {Id} 文件内容: {Path}", id, path);
        return await _engine.GetContainerFileContentAsync(id, path, nodeId);
    }

    public async Task WriteContainerFileContentAsync(string id, string path, string content, string? nodeId = null)
    {
        _logger.LogInformation("写入容器 {Id} 文件内容: {Path}", id, path);
        await _engine.WriteContainerFileContentAsync(id, path, content, nodeId);
    }

    public async Task ChangeContainerFilePermissionsAsync(string id, string path, string permissions, string? nodeId = null)
    {
        _logger.LogInformation("修改容器 {Id} 文件权限: {Path} -> {Permissions}", id, path, permissions);
        await _engine.ChangeContainerFilePermissionsAsync(id, path, permissions, nodeId);
    }
}