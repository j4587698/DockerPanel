using DockerPanel.API.Extensions;
using DockerPanel.API.Services;
using DockerPanel.API.Services.Acme;
using DockerPanel.API.Serialization;
using DockerPanel.API.Endpoints;
using DockerPanel.API.Utils;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Serilog.Filters;
using Scalar.AspNetCore;
using Yarp.ReverseProxy.Configuration;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using Microsoft.AspNetCore.Http.Json;
using System.Net.Security;
using System.Security.Authentication;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Authorization;
using Microsoft.IdentityModel.Tokens;
using System.Reflection;
using System.Security.Claims;

var builder = WebApplication.CreateBuilder(args);

var jwtSecretProvider = new JwtSecretProvider(builder.Configuration, builder.Environment);
var loggingLevelSwitch = new LoggingLevelSwitch(LogEventLevel.Information);
builder.Services.AddSingleton(loggingLevelSwitch);



// 配置Serilog（AOT/单文件发布：配置驱动的 WriteTo/Enrich 方法查找在
// 无 deps.json 的 native AOT 下不可用，故改为程序化配置（替代原 appsettings
// 的 Serilog 节，行为对齐）；日志级别由 LoggingLevelSwitch 控制）
Serilog.Debugging.SelfLog.Enable(Console.Error);
builder.Host.UseSerilog((context, services, configuration) => configuration
    .MinimumLevel.ControlledBy(services.GetRequiredService<LoggingLevelSwitch>())
    .MinimumLevel.Override("Microsoft", LogEventLevel.Warning)
    .MinimumLevel.Override("System", LogEventLevel.Warning)
    .Enrich.FromLogContext()
    // 控制台输出全部日志（含访问日志），保证 `docker logs` 里始终能看到客户端 IP。
    .WriteTo.Console(outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}")
    // 业务日志：排除访问日志，避免一个文件里混两种格式。
    .WriteTo.Logger(appLog => appLog
        .Filter.ByExcluding(Matching.WithProperty("LogType", "Access"))
        .WriteTo.File("Logs/DockerPanel-.txt",
            outputTemplate: "[{Timestamp:yyyy-MM-dd HH:mm:ss.fff zzz} {Level:u3}] {SourceContext}: {Message:lj}{NewLine}{Exception}",
            rollingInterval: Serilog.RollingInterval.Day,
            retainedFileCountLimit: 30))
    // 访问日志：独立文件 + 纯文本模板（不带时间戳前缀），一行一条，
    // fail2ban / awk / 日志采集器可直接按行解析，无需剥离 Serilog 头。
    .WriteTo.Logger(accessLog => accessLog
        .Filter.ByIncludingOnly(Matching.WithProperty("LogType", "Access"))
        .WriteTo.File("Logs/access-.log",
            outputTemplate: "{Message:lj}{NewLine}",
            rollingInterval: Serilog.RollingInterval.Day,
            retainedFileCountLimit: 30)));

// 添加服务到容器
// Minimal API 全局 JSON：源生成上下文（camelCase + 字符串枚举）+ 字典转换器。
// 非 AOT 模式下叠加反射兜底，未注册类型仍可工作（逐步收敛注册列表）；AOT 下仅使用源生成上下文。
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.TypeInfoResolver = DockerPanel.API.Extensions.AotSafeHelpers.CreateDualModeResolver(
        JsonTypeInfoResolver.Combine(WebJsonContext.Default, DockerPanel.API.Serialization.WebRequestJsonContext.Default,
        new DockerPanel.API.Extensions.BindingFallbackJsonTypeInfoResolver()));
    options.SerializerOptions.Converters.Add(new DictionaryObjectConverter());
});

// 放宽 multipart 表单上传限制（默认仅 128MB，大文件上传会直接断开）
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 10L * 1024 * 1024 * 1024; // 10GB
});

// 添加Swagger/OpenAPI支持
builder.Services.AddEndpointsApiExplorer();
builder.Services.AddDockerPanelOpenApi();

// 添加CORS支持
builder.Services.AddDockerPanelCors(builder.Configuration);

// 添加TinyDB数据库
builder.Services.AddTinyDb(builder.Configuration);

// 添加健康检查
builder.Services.AddDockerPanelHealthChecks(builder.Configuration);

// 添加AutoMapper
builder.Services.AddDockerPanelAutoMapper();

// 添加FluentValidation
builder.Services.AddDockerPanelValidation();

// 添加SignalR
builder.Services.AddDockerPanelSignalR();

// 添加内存缓存
builder.Services.AddMemoryCache();

// 添加登录认证和 JWT 鉴权
builder.Services.AddSingleton(jwtSecretProvider);
builder.Services.AddScoped<IAuthService, AuthService>();
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidateIssuer = true,
            ValidIssuer = jwtSecretProvider.Issuer,
            ValidateAudience = true,
            ValidAudience = jwtSecretProvider.Audience,
            ValidateIssuerSigningKey = true,
            IssuerSigningKey = jwtSecretProvider.CreateSigningKey(),
            ValidateLifetime = true,
            ClockSkew = TimeSpan.FromMinutes(1),
            NameClaimType = ClaimTypes.Name,
            RoleClaimType = ClaimTypes.Role
        };

        options.Events = new JwtBearerEvents
        {
            OnMessageReceived = context =>
            {
                // 首先尝试从 Cookie 中读取
                var cookieToken = context.Request.Cookies["jwt_token"];
                if (!string.IsNullOrWhiteSpace(cookieToken))
                {
                    context.Token = cookieToken;
                }
                else
                {
                    // 用于 WebSocket 的回退机制
                    var accessToken = context.Request.Query["access_token"];
                    var path = context.HttpContext.Request.Path;

                    if (!string.IsNullOrWhiteSpace(accessToken) &&
                        (path.StartsWithSegments("/dockerpanelHub") ||
                         path.StartsWithSegments("/sshTerminalHub") ||
                         path.StartsWithSegments("/containerTerminalHub")))
                    {
                        context.Token = accessToken;
                    }
                }

                return Task.CompletedTask;
            },
            OnTokenValidated = context =>
            {
                var userId = context.Principal?.FindFirst(ClaimTypes.NameIdentifier)?.Value;
                if (string.IsNullOrWhiteSpace(userId))
                {
                    context.Fail("Invalid user token.");
                    return Task.CompletedTask;
                }

                var dbContext = context.HttpContext.RequestServices.GetRequiredService<DockerPanel.API.Data.TinyDbContext>();
                var user = dbContext.UserAccounts.FindById(userId);
                if (user is not { IsActive: true })
                {
                    context.Fail("User is inactive or deleted.");
                    return Task.CompletedTask;
                }

                var tokenRole = context.Principal?.FindFirst(ClaimTypes.Role)?.Value;
                var normalizedRole = DockerPanel.API.Models.AuthRoles.Normalize(user.Role);
                if (!string.Equals(user.Role, normalizedRole, StringComparison.Ordinal))
                {
                    user.Role = normalizedRole;
                    user.UpdatedAt = DateTime.UtcNow;
                    dbContext.UserAccounts.Update(user);
                }

                if (!string.Equals(tokenRole, normalizedRole, StringComparison.Ordinal))
                {
                    context.Fail("User role has changed.");
                    return Task.CompletedTask;
                }

                var path = context.HttpContext.Request.Path;
                if (user.MustChangePassword &&
                    !path.StartsWithSegments("/api/auth/me") &&
                    !path.StartsWithSegments("/api/auth/change-password") &&
                    !path.StartsWithSegments("/api/auth/logout"))
                {
                    context.Fail("Password change required.");
                }

                return Task.CompletedTask;
            }
        };
    });
builder.Services.AddAuthorization();

// 引入速率限制防护 (防止公网被爆破)
builder.Services.AddRateLimiter(options =>
{
    options.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // 返回结构化错误体，避免前端只能看到裸的 429 状态码
    options.OnRejected = async (context, cancellationToken) =>
    {
        context.HttpContext.Response.StatusCode = StatusCodes.Status429TooManyRequests;
        if (context.Lease.TryGetMetadata(System.Threading.RateLimiting.MetadataName.RetryAfter, out var retryAfter))
        {
            context.HttpContext.Response.Headers.RetryAfter =
                ((int)retryAfter.TotalSeconds).ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        context.HttpContext.Response.ContentType = "application/json; charset=utf-8";
        await context.HttpContext.Response.WriteAsync(
            "{\"code\":\"TOO_MANY_REQUESTS\",\"message\":\"尝试过于频繁，请稍后重试。\"}",
            cancellationToken);
    };
    options.AddPolicy("LoginPolicy", context =>
    {
        var ip = context.Connection.RemoteIpAddress?.ToString() ?? context.Request.Headers.Host.ToString();
        return System.Threading.RateLimiting.RateLimitPartition.GetFixedWindowLimiter(ip,
            _ => new System.Threading.RateLimiting.FixedWindowRateLimiterOptions
            {
                Window = TimeSpan.FromMinutes(1),
                PermitLimit = 20, // 每个 IP 每分钟 20 次尝试
                QueueProcessingOrder = System.Threading.RateLimiting.QueueProcessingOrder.OldestFirst,
                QueueLimit = 0
            });
    });
});

// 添加多语言本地化服务
builder.Services.AddLocalizationServices();

// 添加证书配置
builder.Services.Configure<DockerPanel.API.Models.CertificateSettings>(
    builder.Configuration.GetSection("Certificate"));

// 注册 Docker 引擎
builder.Services.AddSingleton<DockerEngine>();
// 将 IContainerEngine 绑定到 DockerEngine
builder.Services.AddSingleton<IContainerEngine>(sp => sp.GetRequiredService<DockerEngine>());

// 注册容器引擎工厂和管理器
builder.Services.AddSingleton<ContainerEngineFactory>();
builder.Services.AddSingleton<ContainerEngineManager>();

// 服务实现
builder.Services.AddScoped<IContainerService, ContainerService>();
builder.Services.AddScoped<INodeService, NodeService>();
builder.Services.AddScoped<IVolumeService, VolumeService>();
builder.Services.AddScoped<IImageService, ImageService>();
builder.Services.AddScoped<INetworkService, NetworkService>();
builder.Services.AddScoped<ISettingsService, SettingsService>();
builder.Services.AddScoped<IOperationAuditService, OperationAuditService>();

// 注册数据库服务
builder.Services.AddSingleton<DataBaseService>();

// 镜像仓库服务
builder.Services.AddScoped<IRegistryService, RegistryService>();

// Compose服务
builder.Services.AddScoped<IComposeService, ComposeService>();

// Compose部署服务 - 使用 Compose.NET 解析，Docker.DotNet 部署
builder.Services.AddScoped<IComposeDeployService, ComposeDeployService>();

// SSH服务
builder.Services.AddScoped<ISshService, SshService>();

// 凭据落盘加密（AES-256-GCM，密钥在数据目录 credential.key）
builder.Services.AddSingleton<DockerPanel.API.Utils.ICredentialProtector, DockerPanel.API.Utils.CredentialProtector>();

// SSH 主机密钥校验（TOFU + 指纹比对）
builder.Services.AddSingleton<SshHostKeyVerifier>();

// 宿主机指标采集器（可选：检测 /host/proc 只读挂载，未启用时返回不可用状态）
builder.Services.AddSingleton<HostMetricsCollector>();

// 节点资源监控服务
builder.Services.AddScoped<INodeResourceService, NodeResourceServiceImpl>();

// 节点分组和标签管理服务
builder.Services.AddScoped<INodeGroupService, NodeGroupServiceImpl>();

// 添加ACME证书管理服务 - 使用包含续期功能的实现
builder.Services.AddScoped<DockerPanel.API.Services.Acme.AcmeJobQueueService>();
builder.Services.AddHostedService<DockerPanel.API.Services.Acme.AcmeJobWorker>();
builder.Services.AddScoped<DockerPanel.API.Services.Acme.IAcmeService, DockerPanel.API.Services.Acme.AcmeForgeAcmeService>();
// 移除重复注册
// builder.Services.AddScoped<DockerPanel.API.Services.Acme.CertesAcmeService>();
// 使用 TinyDb 持久化存储替换内存存储，解决挑战文件丢失问题，使用主数据库
builder.Services.AddSingleton<DockerPanel.API.Services.Acme.IAcmeChallengeStore, DockerPanel.API.Services.Acme.TinyDbAcmeChallengeStore>();

// 添加挑战验证服务
builder.Services.AddScoped<DockerPanel.API.Services.Acme.IChallengeValidationService, DockerPanel.API.Services.Acme.ChallengeValidationService>();

// 添加 TLS-ALPN-01 挑战服务
builder.Services.AddSingleton<DockerPanel.API.Services.Acme.TlsAlpnChallengeService>();

// 添加 SNI 证书选择器（用于 HTTPS 动态证书选择）
builder.Services.AddSingleton<SniCertificateSelector>();

// 添加通配符证书服务
builder.Services.AddScoped<DockerPanel.API.Services.Acme.IWildcardCertificateService, DockerPanel.API.Services.Acme.WildcardCertificateService>();

// 添加证书管理服务
builder.Services.AddScoped<DockerPanel.API.Services.Acme.ICertificateManagementService, DockerPanel.API.Services.Acme.CertificateManagementService>();

// 添加证书自动申请和续期服务（单例，作为HostedService）
builder.Services.AddSingleton<DockerPanel.API.Services.Acme.CertificateAutoService>();
builder.Services.AddSingleton<DockerPanel.API.Services.Acme.ICertificateAutoService>(sp => sp.GetRequiredService<DockerPanel.API.Services.Acme.CertificateAutoService>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<DockerPanel.API.Services.Acme.CertificateAutoService>());

// 添加证书申请进度跟踪服务
builder.Services.AddSingleton<DockerPanel.API.Services.Acme.ICertificateProgressService, DockerPanel.API.Services.Acme.CertificateProgressService>();

// 添加后台任务队列
builder.Services.AddBackgroundTaskQueue();

// 添加后台任务状态管理服务（单例，用于跟踪所有后台任务）
builder.Services.AddSingleton<BackgroundTaskService>();
builder.Services.AddHostedService<BackgroundTaskCleanupService>();

// 启用实时数据推送服务 - 用于推送容器统计信息和系统状态
builder.Services.AddHostedService<RealTimeDataPushService>();

// Docker 事件监听服务 - 监听容器/镜像事件，变化时通过 SignalR 主动推送列表更新
builder.Services.AddSingleton<DockerEventService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<DockerEventService>());

// 日志流推送服务 - 用于实时推送容器日志
builder.Services.AddSingleton<LogStreamingService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<LogStreamingService>());

// 添加网络初始化服务
builder.Services.AddHostedService<NetworkInitializationService>();

// 添加证书超时检查服务
builder.Services.AddHostedService<CertificateTimeoutCheckerService>();

// 添加HttpClient工厂
builder.Services.AddHttpClient();

// 注册DNS提供商服务（来自 AcmeForge 库）
builder.Services.AddSingleton<AcmeForge.Dns.CloudflareDnsProvider>();
builder.Services.AddSingleton<AcmeForge.Dns.AliyunDnsProvider>();
builder.Services.AddSingleton<AcmeForge.Dns.TencentDnsProvider>();
builder.Services.AddSingleton<AcmeForge.Dns.DnsPodDnsProvider>();
builder.Services.AddSingleton<AcmeForge.Dns.DnsPodTraditionalDnsProvider>();
builder.Services.AddSingleton<AcmeForge.Dns.AwsRoute53DnsProvider>();
builder.Services.AddSingleton<AcmeForge.Dns.AzureDnsProvider>();
builder.Services.AddSingleton<AcmeForge.Dns.GoDaddyDnsProvider>();

// 添加DockerPanel核心服务
builder.Services.AddDockerPanelServices();

// 添加DockerPanel HttpClient配置
builder.Services.AddDockerPanelHttpClients();

// 添加操作审计日志保留清理服务
builder.Services.AddHostedService<OperationAuditRetentionService>();

// 应用系统日志设置并清理过期日志文件
builder.Services.AddHostedService<LoggingSettingsApplyService>();
builder.Services.AddHostedService<LogFileRetentionService>();

// 添加YARP反向代理支持 - 仅在非Linux环境下启用HttpSys相关功能
builder.Services.AddReverseProxy()
    .LoadFromConfig(builder.Configuration.GetSection("ReverseProxy"));


// 注册IReverseProxyFactory用于代理服务 - 使用单例模式确保同一实例用于IProxyConfigProvider
builder.Services.AddSingleton<ReverseProxyFactory>();
builder.Services.AddSingleton<IReverseProxyFactory>(sp => sp.GetRequiredService<ReverseProxyFactory>());
builder.Services.AddSingleton<IProxyConfigProvider>(sp => sp.GetRequiredService<ReverseProxyFactory>());

// 注册域名映射服务
builder.Services.AddScoped<DomainMappingService>();

// 注册自动升级服务
builder.Services.AddScoped<IAutoUpdateService, AutoUpdateService>();
builder.Services.AddScoped<ISelfUpdateService, SelfUpdateService>();
// 单例：升级任务要脱离 HTTP 请求生命周期，状态供前端轮询
builder.Services.AddSingleton<ISelfUpgradeJobManager, SelfUpgradeJobManager>();

// 健康检查已在 AddDockerPanelHealthChecks 扩展方法中注册，此处无需重复注册

// 配置 Kestrel HTTP/HTTPS (SNI 证书选择)
// 默认: HTTP 80 + HTTPS 443，从数据库加载证书，支持 TLS-ALPN-01 挑战
builder.WebHost.ConfigureKestrel((context, options) =>
{
    // 请求体大小不设上限：本服务同时充当反向代理（YARP 流式转发，不缓冲进内存），
    // 大请求体只会分块流式透传，不会驻留内存
    options.Limits.MaxRequestBodySize = null;

    // 关闭请求体最小速率限制，避免慢速大文件转发过程中被 Kestrel 中途掐断
    options.Limits.MinRequestBodyDataRate = null;

    // 关闭响应侧最小速率限制：面板是 YARP 网关，需要透传 SSE/流式响应（如 AI 流式、日志流），
    // new-api 等上游的“思考/排队停顿”可能超过 30s 无字节，Kestrel 默认 240B/s×30s 会中途掐断
    options.Limits.MinResponseDataRate = null;

    // HTTP 端口（始终启用）
    var httpPort = context.Configuration.GetInt("HTTP_PORT", 80);
    options.ListenAnyIP(httpPort);
    
    // HTTPS 端口（默认启用）
    var httpsPort = context.Configuration.GetInt("HTTPS_PORT", 443);
    var enableHttps = context.Configuration.GetBool("ENABLE_HTTPS", true);
    
    if (enableHttps)
    {
        options.ListenAnyIP(httpsPort, listenOptions =>
        {
            listenOptions.Protocols = Microsoft.AspNetCore.Server.Kestrel.Core.HttpProtocols.Http1AndHttp2;
            listenOptions.UseHttps(new TlsHandshakeCallbackOptions
            {
                OnConnection = connectionContext =>
                {
                    var sniHostName = connectionContext.ClientHelloInfo.ServerName;
                    
                    var options = new SslServerAuthenticationOptions
                    {
                        ServerCertificateSelectionCallback = (sender, hostName) =>
                        {
                            return SniCertificateSelectorLocator.Instance?.SelectCertificate(hostName ?? sniHostName)!;
                        },
                        // 支持 acme-tls/1 协议用于 TLS-ALPN-01 挑战验证
                        // 同时保留 h2 和 http/1.1 用于正常 HTTPS 流量
                        ApplicationProtocols = new List<SslApplicationProtocol>
                        {
                            new SslApplicationProtocol(TlsAlpnChallengeService.AcmeTlsAlpnProtocol),
                            SslApplicationProtocol.Http2,
                            SslApplicationProtocol.Http11
                        },
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    };
                    
                    return ValueTask.FromResult(options);
                }
            });
        });
    }
});

// API versioning 已移除：当前路由均无版本号，YARP 代理端点与业务路由共用同一管线，
// Asp.Versioning.Mvc 依赖 MVC 无法通过 AOT 兼容性分析。
// （原 AddApiVersioning/AddApiExplorer 调用位于 ServiceCollectionExtensions.AddDockerPanelApiVersioning，
//   该方法已随包引用一并删除。）

var app = builder.Build();

// 配置请求管道
if (app.Environment.IsDevelopment())
{
    // 内置 OpenAPI 文档端点 + Scalar UI（AOT 兼容，替代 Swashbuckle）
    app.MapOpenApi();
    app.MapScalarApiReference();

    // 开发环境允许详细错误页面
    app.UseDeveloperExceptionPage();
}
else
{
    // 生产环境使用异常处理中间件
    app.UseExceptionHandler("/error");
    app.UseHsts();
}

// 基础安全响应头。CSP 仅在非开发环境启用，避免影响 Swagger UI 调试。
// 注意：不使用 UseHttpsRedirection()——本应用是 Docker 管理面板 + YARP 反向代理，
// ACME HTTP-01 挑战必须走 80，且代理转发不应强制 HTTP→HTTPS 跳转。
app.Use(async (context, next) =>
{
    context.Response.OnStarting(() =>
    {
        var endpoint = context.GetEndpoint();
        // 如果是 YARP 代理的请求，不要添加这些严格的安全头，以免破坏被代理的容器应用（例如 Jitsi 的内联脚本）
        bool isYarp = endpoint?.Metadata?.GetMetadata<Yarp.ReverseProxy.Model.RouteModel>() != null;

        if (!isYarp)
        {
            var headers = context.Response.Headers;
            headers.TryAdd("X-Content-Type-Options", "nosniff");
            headers.TryAdd("X-Frame-Options", "DENY");
            headers.TryAdd("Referrer-Policy", "strict-origin-when-cross-origin");
            headers.TryAdd("Permissions-Policy", "camera=(), microphone=(), geolocation=()");

            if (!app.Environment.IsDevelopment())
            {
                headers.TryAdd("Content-Security-Policy",
                    "default-src 'self'; " +
                    "script-src 'self'; " +
                    "style-src 'self' 'unsafe-inline'; " +
                    "img-src 'self' data: blob:; " +
                    "font-src 'self' data:; " +
                    "connect-src 'self' ws: wss: http: https:; " +
                    "frame-ancestors 'none'; " +
                    "base-uri 'self'; " +
                    "form-action 'self'");
            }
        }
        return Task.CompletedTask;
    });

    await next();
});

// 动态内容绝不能被缓存。
// 之前这些路径的响应不带任何 Cache-Control，CDN（已实测腾讯云 EdgeOne 返回 eo-cache-status: HIT，
// age 超过 11 小时）会按启发式规则缓存并长期回放，表现为容器列表停留在旧快照，
// 且客户端 Ctrl+F5 和重启后端都无效 —— 请求根本没到过源站。
// 其中：
//   /api/*                    带认证的业务数据，被公共缓存保存还构成敏感信息泄露
//   /health*                  被缓存会让健康探测拿到过期结论
//   /.well-known/acme-challenge/*  被缓存会让证书续期校验拿到旧 token 而失败
//   /*Hub                     SignalR 协商响应
string[] noStorePrefixes =
[
    "/api",
    "/health",
    "/.well-known/acme-challenge",
    "/dockerpanelHub",
    "/sshTerminalHub",
    "/containerTerminalHub"
];

app.Use(async (context, next) =>
{
    var path = context.Request.Path;
    var shouldNotStore = false;
    foreach (var prefix in noStorePrefixes)
    {
        if (path.StartsWithSegments(prefix))
        {
            shouldNotStore = true;
            break;
        }
    }

    if (shouldNotStore)
    {
        context.Response.OnStarting(() =>
        {
            // YARP 反向代理请求的缓存策略由上游容器自行决定，面板不强行覆盖
            var isYarp = context.GetEndpoint()?.Metadata?.GetMetadata<Yarp.ReverseProxy.Model.RouteModel>() != null;
            if (!isYarp)
            {
                var headers = context.Response.Headers;
                headers.CacheControl = "no-store, no-cache, must-revalidate, max-age=0";
                headers.Pragma = "no-cache";
                headers.Expires = "0";
            }
            return Task.CompletedTask;
        });
    }

    await next();
});

// 添加请求日志中间件
app.Use(async (context, next) =>
{
    if (context.Request.Path.StartsWithSegments("/api/images/build"))
    {
        var logger = context.RequestServices.GetRequiredService<ILogger<Program>>();
        logger.LogInformation("请求到达: {Method} {Path}, ContentType: {ContentType}", 
            context.Request.Method, context.Request.Path, context.Request.ContentType);
    }
    await next();
});

// 使用多语言本地化中间件
app.UseLocalization();

// 使用路由
app.UseRouting();

// 仅对面板自身路由提供前端静态资源与 CORS，跳过 YARP 反向代理路由：
// 1) 避免反代域名访问 /index.html 等路径时误命中面板自身的 wwwroot 文件；
// 2) 让被反代的上游服务自行处理跨域与 OPTIONS 预检。
app.UseWhen(
    context => context.GetEndpoint()?.Metadata?.GetMetadata<Yarp.ReverseProxy.Model.RouteModel>() == null,
    branch =>
    {
        // 服务前端静态资源。Vite 生成的 /assets/* 文件名带 hash，可安全长期缓存；其它静态文件不缓存。
        branch.UseStaticFiles(new StaticFileOptions
        {
            OnPrepareResponse = context =>
            {
                var headers = context.Context.Response.Headers;
                if (context.Context.Request.Path.StartsWithSegments("/assets"))
                {
                    headers.CacheControl = "public,max-age=31536000,immutable";
                }
                else
                {
                    headers.CacheControl = "no-cache";
                }
            }
        });
        branch.UseCors();
    });

// 启用速率限制 (在 UseRouting 之后，UseAuthentication 之前)
app.UseRateLimiter();

// CSRF 保护中间件：强制校验自定义 Header
app.Use(async (context, next) =>
{
    var endpoint = context.GetEndpoint();
    bool isYarp = endpoint?.Metadata?.GetMetadata<Yarp.ReverseProxy.Model.RouteModel>() != null;

    if (!isYarp && context.Request.Path.StartsWithSegments("/api"))
    {
        var method = context.Request.Method;
        if (!HttpMethods.IsGet(method) &&
            !HttpMethods.IsHead(method) &&
            !HttpMethods.IsOptions(method))
        {
            if (!context.Request.Headers.ContainsKey("X-DockerPanel-Api"))
            {
                var csrfLocalization = context.RequestServices.GetService<ILocalizationService>();
                var csrfMessage = csrfLocalization?.GetMessage("error.csrfInvalid", "CSRF Protection: Missing X-DockerPanel-Api header")
                    ?? "CSRF Protection: Missing X-DockerPanel-Api header";
                context.Response.StatusCode = 403;
                context.Response.ContentType = "application/json";
                await context.Response.WriteAsJsonAsync(new DockerPanel.API.Endpoints.ApiErrorResponse
                {
                    Code = "CSRF_INVALID",
                    Message = csrfMessage
                }, WebJsonContext.Default.ApiErrorResponse);
                return;
            }
        }
    }
    await next();
});

// 全局错误处理（必须在控制器之前，以捕获控制器异常）
app.Use(async (context, next) =>
{
    try
    {
        await next();
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        // 客户端主动断开（导航离开/超时取消）：请求被取消是正常行为，不应记为 500 服务器错误
        Log.Debug("客户端中止请求: {Method} {Path}", context.Request.Method, context.Request.Path);
    }
    catch (Exception ex)
    {
        // BadHttpRequestException: missing required route/query parameter or invalid request body -> client error (400)
        if (ex is BadHttpRequestException badRequest)
        {
            context.Response.StatusCode = badRequest.StatusCode;
            context.Response.ContentType = "application/json";

            var badRequestResponse = new DockerPanel.API.Endpoints.ApiErrorResponse
            {
                Code = "BAD_REQUEST",
                Error = "请求参数无效",
                Message = ex.Message,
                Timestamp = DateTime.UtcNow,
                Path = context.Request.Path
            };

            await context.Response.WriteAsJsonAsync(badRequestResponse, WebJsonContext.Default.ApiErrorResponse);
            return;
        }

        Log.Error(ex, "全局未处理异常");

        // 未处理异常统一返回 500（此前遗漏设置状态码，导致错误响应错误地返回 200）
        context.Response.StatusCode = StatusCodes.Status500InternalServerError;
        context.Response.ContentType = "application/json";

        // 尝试获取本地化服务
        var localizationService = context.RequestServices.GetService<ILocalizationService>();
        var errorMessage = localizationService?.GetMessage("error.serverError", "服务器内部错误") ?? "服务器内部错误";
        var defaultMessage = localizationService?.GetMessage("error.contactAdmin", "请联系管理员") ?? "请联系管理员";

        var errorResponse = new DockerPanel.API.Endpoints.ApiErrorResponse
        {
            Code = "SERVER_ERROR",
            Error = errorMessage,
            Message = app.Environment.IsDevelopment() ? ex.Message : defaultMessage,
            Timestamp = DateTime.UtcNow,
            Path = context.Request.Path
        };

        await context.Response.WriteAsJsonAsync(errorResponse, WebJsonContext.Default.ApiErrorResponse);
    }
});

// 访问日志：nginx combined 风格单行，单独写入 Logs/access-YYYYMMDD.log（见文件头部 Serilog 配置）。
// 客户端 IP 取 Connection.RemoteIpAddress（Kestrel 直连对端）；IPv4-mapped IPv6（::ffff:1.2.3.4）
// 归一化成 IPv4，否则同一访客会以两种形式出现，后续按 IP 统计 / 封禁会漏计。
// 一个请求只写一条（请求结束时），比原来「开始 + 完成」两条省一半 I/O。
app.Use(async (context, next) =>
{
    var startTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
    var remoteIpAddress = context.Connection.RemoteIpAddress;
    var clientIp = remoteIpAddress is null
        ? "-"
        : remoteIpAddress.IsIPv4MappedToIPv6 ? remoteIpAddress.MapToIPv4().ToString() : remoteIpAddress.ToString();

    try
    {
        await next();

        WriteAccessLog(context, clientIp, startTimestamp, context.Response.StatusCode);
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested)
    {
        // 客户端主动断开（导航离开 / 超时取消）：按 nginx 惯例记为 499，再交回外层中间件处理
        WriteAccessLog(context, clientIp, startTimestamp, 499);
        throw;
    }
    catch (Exception ex)
    {
        Log.Error(ex, "处理请求异常: {Method} {Host}{Path} - 客户端IP: {ClientIp}",
            context.Request.Method, context.Request.Host.Value, context.Request.Path, clientIp);

        // 真正的 500 要等外层错误中间件才写入响应，这里先按 500 记账
        WriteAccessLog(context, clientIp, startTimestamp, 500);
        throw;
    }
});

static void WriteAccessLog(HttpContext context, string clientIp, long startTimestamp, int statusCode)
{
    var elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(startTimestamp).TotalMilliseconds;

    Log.ForContext("LogType", "Access").Information("{AccessLogLine}",
        AccessLogFormatter.Format(
            DateTimeOffset.Now,
            clientIp,
            context.Request.Method,
            $"{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}",
            context.Request.Protocol,
            statusCode,
            context.Response.ContentLength ?? 0,
            context.Request.Headers.Referer.ToString(),
            context.Request.Headers.UserAgent.ToString(),
            elapsedMs,
            context.Request.Host.Value,
            context.Request.Headers["X-Forwarded-For"].ToString()));
}

app.UseAuthentication();
app.UseAuthorization();

// Minimal API 统一访问策略：未显式声明授权元数据的 /api 端点要求登录（401），
// 写操作要求 Admin/Operator（403），与 MVC 侧 AuthorizeFilter + RoleWriteAccessFilter 语义一致。
// 必须放在 UseAuthentication/UseAuthorization 之后才能读取用户身份。
app.UseMiddleware<ApiAccessPolicyMiddleware>();

// 操作审计（替代已移除的 MVC 全局 OperationAuditFilter；写操作及 export/download 类请求记录审计日志）
app.UseOperationAudit();

// 强制 HTTPS 重定向中间件 (针对 YARP 代理路由)
app.Use(async (context, next) =>
{
    // 如果是 HTTP 请求，检查是否命中了需要强制 HTTPS 的路由
    if (!context.Request.IsHttps)
    {
        var endpoint = context.GetEndpoint();
        var routeModel = endpoint?.Metadata?.GetMetadata<Yarp.ReverseProxy.Model.RouteModel>();
        
        if (routeModel != null)
        {
            if (routeModel.Config.Metadata?.TryGetValue("ForceHttps", out var forceHttps) == true && 
                forceHttps == "true")
            {
                var httpsPort = context.RequestServices.GetRequiredService<IConfiguration>().GetInt("HTTPS_PORT", 443);
                var host = context.Request.Host;
                if (httpsPort != 443)
                {
                    host = new HostString(host.Host, httpsPort);
                }
                var newUrl = $"https://{host}{context.Request.PathBase}{context.Request.Path}{context.Request.QueryString}";
                context.Response.Redirect(newUrl, permanent: true); // 301 重定向
                return;
            }
        }
    }
    await next();
});

// 端点 Order：ASP.NET Core 排序先比 Order，Order 相同才比路由段优先级（字面量 > catch-all）。
// 面板自身注册了 /api/auth/login、/api/auth/me、/api/auth/change-password 等端点，与容器应用的
// 路径完全重合；默认 Order=0 时字面量段永远赢过 YARP 的 /{**catch-all}，请求根本到不了容器，
// 还会因为 isYarp=false 被 CSRF 中间件拦成 403 CSRF_INVALID。把代理端点提到 -1 即可反超。
const int proxyRouteOrder = -1;
// ACME HTTP-01 校验必须比代理更靠前，否则映射域名上的证书签发/续期请求会被代理吞掉。
const int acmeChallengeOrder = -2;

// 启用YARP反向代理 - 使用数据库配置的路由
app.MapReverseProxy().Add(endpointBuilder =>
{
    if (endpointBuilder is RouteEndpointBuilder routeEndpointBuilder)
    {
        routeEndpointBuilder.Order = proxyRouteOrder;
    }
});

// 添加直接的ACME挑战端点映射（ACME CA 服务器调用，必须匿名）
app.MapGet("/.well-known/acme-challenge/{token}", async (string token, IAcmeChallengeStore challengeStore, ILogger<Program> logger) =>
{
    logger.LogInformation("收到 ACME HTTP-01 挑战请求，Token: {Token}", token);

    var keyAuthorization = await challengeStore.GetHttpChallengeAsync(token);

    if (!string.IsNullOrEmpty(keyAuthorization))
    {
        logger.LogInformation("成功返回 ACME 挑战响应，Token: {Token}", token);
        return Results.Content(keyAuthorization, "text/plain");
    }

    logger.LogWarning("未找到 Token 对应的挑战数据: {Token}", token);
    return Results.NotFound(new DockerPanel.API.Endpoints.ApiErrorResponse
    {
        Error = "挑战文件不存在",
        Message = token
    });
}).AllowAnonymous().Add(endpointBuilder =>
{
    if (endpointBuilder is RouteEndpointBuilder routeEndpointBuilder)
    {
        routeEndpointBuilder.Order = acmeChallengeOrder;
    }
});

// 映射 Minimal API 端点（控制器已全部迁移完毕，MVC 框架不再启用）
app.MapSettingsEndpoints();
app.MapTaskEndpoints();
app.MapAuditEndpoints();
app.MapAuthEndpoints();
app.MapTemplateEndpoints();
app.MapAutoUpdateEndpoints();
app.MapRegistryEndpoints();
app.MapSystemEndpoints();
app.MapSelfUpdateEndpoints();
app.MapAcmeEndpoints();
app.MapContainerEndpoints();
app.MapVolumeEndpoints();
app.MapNetworkEndpoints();
app.MapImageEndpoints();
app.MapComposeEndpoints();
app.MapProxyEndpoints();
app.MapNodeEndpoints();
app.MapNodeGroupEndpoints();
app.MapNodeResourceEndpoints();
app.MapSshEndpoints();
app.MapCertificateProgressEndpoints();
app.MapWildcardCertificateEndpoints();
app.MapChallengeValidationEndpoints();
app.MapCertificateManagementEndpoints();

// 映射SignalR Hub
app.MapHub<DockerPanel.API.Hubs.DockerPanelHub>("/dockerpanelHub").RequireAuthorization();
app.MapHub<DockerPanel.API.Hubs.SshTerminalHub>("/sshTerminalHub").RequireAuthorization();
app.MapHub<DockerPanel.API.Hubs.ContainerTerminalHub>("/containerTerminalHub").RequireAuthorization();

// 健康检查端点
app.MapHealthChecks("/health");
app.MapHealthChecks("/health/live", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("live")
});
app.MapHealthChecks("/health/ready", new HealthCheckOptions
{
    Predicate = check => check.Tags.Contains("ready")
});

// API信息端点
var applicationVersion = Assembly.GetExecutingAssembly()
    .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion
    ?? Assembly.GetExecutingAssembly().GetName().Version?.ToString()
    ?? "unknown";

app.MapGet("/api/info", (IConfiguration config) => new DockerPanel.API.Endpoints.SystemInfoResponse
{
    Application = "DockerPanel API",
    Version = applicationVersion,
    Environment = app.Environment.EnvironmentName,
    Timestamp = DateTime.UtcNow,
    Configuration = new DockerPanel.API.Endpoints.SystemInfoConfiguration
    {
        Logging = config["Logging:LogLevel:Default"],
        AllowedHosts = config["AllowedHosts"]
    }
}).RequireAuthorization();

// SPA 后备路由
app.MapFallbackToFile("index.html");

// 初始化 SNI 证书选择器（用于 HTTPS）
var sniSelector = app.Services.GetRequiredService<SniCertificateSelector>();
SniCertificateSelectorLocator.Initialize(sniSelector);
sniSelector.WarmupCache(); // 预热证书缓存

// 启动应用程序
try
{
    Log.Information("正在启动 DockerPanel API 服务...");
    app.Run();
    Log.Information("DockerPanel API 服务已停止");
}
catch (Exception ex)
{
    Console.Error.WriteLine($"启动失败: {ex}");
    Log.Fatal(ex, "DockerPanel API 服务启动失败");
}
finally
{
    Log.CloseAndFlush();
}

/// <summary>
/// 供集成测试(WebApplicationFactory)引用的 Program 入口标记。
/// </summary>
public partial class Program
{
}

