/*----------------------------------------------------------------
* 项目名称 ：Program
* 项目描述 ：
* 类 名 称 ：Program
* 类 描 述 ：
* 所在的域 ：
* 命名空间 ：Program
* 机器名称 ：UNKNOWN 
* CLR 版本 ：10.0.0
* 作    者 ：ipc
* 创建时间 ：2026-06-23 17:52:06
* 更新时间 ：2026-06-23 17:52:06
* 版 本 号 ：v1.0.0.0
*******************************************************************
* Copyright @ ipc 2026. All rights reserved.
*******************************************************************
//----------------------------------------------------------------*/
using IPC.Gateway.Core.Gateway;
using IPC.Gateway.Core.Infrastructure;
using IPC.Gateway.FlowRules;
using IPC.Gateway.HighAvailability;
using IPC.Gateway.WebHost.HighAvailability;
using IPC.Gateway.Inference;
using IPC.Gateway.Scripting;
using IPC.Gateway.Scripting.Abstractions;
using IPC.Gateway.WebHost;
using Microsoft.Extensions.Hosting.Systemd;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting.WindowsServices;
using System.Security.Claims;
using System.Diagnostics;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection.Extensions;

if (args is ["--render-ai-file", var exportFormat])
{
    await GatewayAiFileGenerators.RenderChildAsync(exportFormat);
    return;
}
if (args.FirstOrDefault()=="--prepare-driver-trust")
{
    if (args.Length!=4) throw new ArgumentException("需要传入原始 ZIP、旧程序目录及原更新数据目录。");
    int count=GatewayUpdatePackageService.PrepareOfflineDriverTrust(args[1],args[2],args[3]);
    Console.WriteLine($"已校验安装包及待发布文件，继承 {count} 项已有驱动信任。");
    return;
}
long hostStartupTimestamp = Stopwatch.GetTimestamp();
string startupContentRoot = WindowsServiceHelpers.IsWindowsService() ? AppContext.BaseDirectory : Directory.GetCurrentDirectory();
string startupWebRoot = GatewayWebRoot.PrepareBeforeBuilder(startupContentRoot, AppContext.BaseDirectory);
var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    Args = args,
    WebRootPath = startupWebRoot
});
builder.Host.UseWindowsService(options => options.ServiceName =
    string.IsNullOrWhiteSpace(builder.Configuration["Gateway:Maintenance:Updates:ServiceName"])
        ? "IPCGateway" : builder.Configuration["Gateway:Maintenance:Updates:ServiceName"]!);
builder.Host.UseSystemd();
var embeddedMember = EmbeddedGatewayMember.Configure(builder.Configuration);
builder.Services.AddSingleton(_ => embeddedMember);
if (embeddedMember.Enabled)
    builder.Services.AddHostedService<EmbeddedMemberWorker>();
else if (Environment.GetEnvironmentVariable("IPC_GATEWAY_HA_CONFIG") is { Length: > 0 } haFile)
{
    // The installer owns this machine-specific overlay. Site environment overrides
    // retain their usual precedence over files.
    builder.Configuration.AddJsonFile(Path.GetFullPath(haFile), optional:false, reloadOnChange:false)
        .AddEnvironmentVariables();
}

GatewayIndustrialSecurityOptions securityOptions = GatewayIndustrialSecurityOptions.FromConfiguration(builder.Configuration);
GatewayUpdateMaintenanceOptions updateOptions = GatewayUpdateMaintenanceOptions.FromConfiguration(builder.Configuration);
GatewayObservabilityOptions observabilityOptions = GatewayObservabilityOptions.FromConfiguration(builder.Configuration);
GatewayScriptingOptions scriptingOptions = GatewayScriptingSetup.FromConfiguration(builder.Configuration);
builder.ConfigureGatewayTls(securityOptions);

builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.Converters.Add(new JsonStringEnumConverter());
    GatewayTagJson.Configure(options.SerializerOptions);
});
builder.Services.AddGatewayFlowRules();
builder.Services.AddGatewayOnnxInference(new OnnxModelCatalogOptions
{
    Directory = builder.Configuration["Gateway:Inference:ModelDirectory"] ?? "Data\\Models",
    MaxUploadBytes = builder.Configuration.GetValue<long?>("Gateway:Inference:MaxModelUploadBytes") ?? 100L * 1024 * 1024
});
builder.Services.Configure<FormOptions>(options =>
{
    options.MultipartBodyLengthLimit = 100L * 1024 * 1024;
});
builder.Services.AddGatewayCore(builder.Configuration);
builder.Services.AddSingleton(securityOptions);
builder.Services.AddSingleton(updateOptions);
builder.Services.AddSingleton(observabilityOptions);
builder.Services.AddSingleton<GatewayCertificateManager>();
builder.Services.AddSingleton<GatewayApiTokenService>();
builder.Services.AddSingleton<GatewayUpdatePackageService>();
builder.Services.AddSingleton<GatewayWatchdogConfigurationStore>();
builder.Services.AddSingleton<GatewayAuthService>();
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<GatewayLoginCaptchaService>();
builder.Services.AddSingleton<GatewaySensitiveOperationService>();
builder.Services.AddSingleton<GatewayMetricsCollector>();
builder.Services.AddSingleton<GatewayMetricsInstrumentation>();
builder.Services.AddSingleton<GatewayProtocolCatalogService>();
builder.Services.AddSingleton<GatewayDeviceTemplateService>();
builder.Services.AddSingleton<GatewayTagBulkService>();
builder.Services.AddSingleton<GatewayProjectBackupService>();
builder.Services.AddSingleton<GatewayCompatibilityService>();
builder.Services.AddSingleton<GatewayRuntimeEventHub>();
builder.Services.AddHostedService<HaRoleEvents>();
builder.Services.AddHostedService<HaEnrollmentWorker>();
builder.Services.AddSingleton<HaHistoryReplica>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<HaHistoryReplica>());
builder.Services.AddGatewayHighAvailability(builder.Configuration, embeddedMember.PreviousSite?.NextClusterId);
builder.Services.AddSingleton<HaDraftStore>();
builder.Services.AddSingleton<HaManagementService>();
builder.Services.AddSingleton<HaDetachment>();
builder.Services.AddSingleton<HaTransportManagementService>();
builder.Services.AddSingleton<HaDisasterTakeoverService>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<HaDisasterTakeoverService>());
builder.Services.AddSingleton<GatewayHistoryQueries>();
builder.Services.AddSingleton<GatewayAiConfig>();
builder.Services.AddSingleton<GatewayAiAdmission>();
builder.Services.AddSingleton<GatewayAiConversationStore>();
builder.Services.AddSingleton(sp => new IPC.Gateway.Core.Infrastructure.Persistence.GatewayAiArchive(
    sp.GetRequiredService<IPC.Gateway.Core.Infrastructure.Persistence.SqlSugarConnectionFactory>(),sp.GetRequiredService<GatewayHaClient>()));
builder.Services.AddSingleton<GatewayAiFileData>();
builder.Services.AddSingleton<GatewayAiPluginStore>();
builder.Services.AddSingleton<GatewayAiMcpClient>();
builder.Services.AddSingleton<GatewayAiMcpPackages>();
builder.Services.AddSingleton<GatewayAiMcpServers>();
builder.Services.AddSingleton<GatewayAiMcpExcel>();
builder.Services.AddSingleton<GatewayAiPluginCompatibility>();
builder.Services.AddSingleton<GatewayAiFileGenerators>();
builder.Services.AddSingleton<GatewayAiFiles>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<GatewayAiFiles>());
builder.Services.AddSingleton<GatewayAiKnowledge>();
builder.Services.AddSingleton<GatewayAiReadTools>();
builder.Services.AddSingleton<GatewayAiDraftService>();
builder.Services.AddSingleton<GatewayAiOperations>();
builder.Services.AddSingleton<GatewayAiChat>();
builder.Services.AddSingleton<GatewayAiAlarmWorker>();
builder.Services.AddSingleton<IPC.EdgeGateway.IGatewayRuleAlarmObserver>(sp => sp.GetRequiredService<GatewayAiAlarmWorker>());
builder.Services.AddHostedService(sp => sp.GetRequiredService<GatewayAiAlarmWorker>());
builder.Services.AddSingleton<GatewayStartupState>();
builder.Services.AddHostedService<GatewayRuntimeHostedService>();
builder.Services.AddHostedService<SharedArtifactSynchronization>();
builder.Services.AddSingleton<IScriptSecretProtector, GatewayScriptSecretProtector>();
builder.Services.AddSingleton<IScriptTagAccessor, GatewayScriptTagAccessor>();
// The runtime coordinator resolves these workers only after HTTP is listening and the project is loaded.
builder.Services.AddGatewayScripting(scriptingOptions, registerHostedServices: false);
builder.Services.AddSingleton<GatewayRuntimePushHostedService>();
builder.Services.AddSingleton<VirtualModelTagRuntimeService>();
builder.Services.AddGatewayWatchdog(builder.Configuration);

var app = builder.Build();
var runtimeStartup = app.Services.GetRequiredService<GatewayStartupState>();
app.Lifetime.ApplicationStarted.Register(() =>
{
    GatewayStartupTiming.RecordCompleted("网站监听就绪", hostStartupTimestamp);
    runtimeStartup.MarkListening();
});
app.Lifetime.ApplicationStopping.Register(runtimeStartup.MarkStopping);

app.UseConfiguredForwardedHeaders(builder.Configuration);
app.UseGatewayTlsControls(securityOptions);
app.UseGatewaySecurityHeaders();
app.UseGatewayApiSecurityControls(securityOptions);

string webRoot = GatewayWebRoot.Resolve(app.Environment.ContentRootPath, AppContext.BaseDirectory);
Directory.CreateDirectory(webRoot);
PhysicalFileProvider webFileProvider = new PhysicalFileProvider(webRoot);
app.UseDefaultFiles(new DefaultFilesOptions
{
    FileProvider = webFileProvider,
    DefaultFileNames = new List<string> { "index.html" }
});
app.UseStaticFiles(new StaticFileOptions
{
    FileProvider = webFileProvider
});

app.Use(async (context, next) =>
{
    if (!await runtimeStartup.TryHandleRequestAsync(context, observabilityOptions.PrometheusPath))
        await next();
});

app.Use(async (context, next) =>
{
    if (!GatewayAuthEndpoints.IsPublicRequest(context.Request))
    {
        GatewayAuthService auth = context.RequestServices.GetRequiredService<GatewayAuthService>();
        GatewayApiTokenService apiTokens = context.RequestServices.GetRequiredService<GatewayApiTokenService>();
        ClaimsPrincipal principal = new ClaimsPrincipal(new ClaimsIdentity());
        string tokenErrorMessage = string.Empty;
        bool hasApiTokenHeader = !string.IsNullOrWhiteSpace(context.Request.Headers[securityOptions.ApiTokens.HeaderName].ToString());
        bool hasBearerToken = context.Request.Headers.Authorization.ToString().StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase);
        string tokenName = string.Empty;
        bool apiTokenValidated = false;
        if (hasApiTokenHeader || hasBearerToken)
            apiTokenValidated = apiTokens.TryValidate(context.Request, out principal, out tokenName, out tokenErrorMessage);

        if (apiTokenValidated)
        {
            if (securityOptions.Api.AuditUnauthorizedRequests)
            {
                await GatewayAuthEndpoints.WriteSecurityAuditAsync(
                    context,
                    context.RequestServices.GetService<IGatewayAuditLogStore>(),
                    "api.token",
                    "success",
                    context.Request.Path.Value ?? string.Empty,
                    tokenName,
                    principal.FindFirst(ClaimTypes.Role)?.Value ?? string.Empty,
                    string.Empty);
            }
        }
        else if (hasApiTokenHeader)
        {
            if (securityOptions.Api.AuditUnauthorizedRequests)
            {
                await GatewayAuthEndpoints.WriteSecurityAuditAsync(
                    context,
                    context.RequestServices.GetService<IGatewayAuditLogStore>(),
                    "api.token",
                    "unauthorized",
                    "api-token",
                    string.Empty,
                    string.Empty,
                    string.IsNullOrWhiteSpace(tokenErrorMessage) ? "API Token 无效。" : tokenErrorMessage);
            }

            await GatewayHistoryEndpoints.Unauthorized(context, string.IsNullOrWhiteSpace(tokenErrorMessage) ? "API Token 无效。" : tokenErrorMessage);
            return;
        }
        else
        {
            string token = GatewayAuthEndpoints.ReadToken(context.Request);
            GatewayTokenValidationResult tokenValidation = await auth.ValidateTokenAsync(token);
            if (!tokenValidation.Success)
            {
                if (securityOptions.Api.AuditUnauthorizedRequests)
                {
                    await GatewayAuthEndpoints.WriteSecurityAuditAsync(
                        context,
                        context.RequestServices.GetService<IGatewayAuditLogStore>(),
                        "api.unauthorized",
                        "unauthorized",
                        context.Request.Path.Value ?? string.Empty,
                        string.Empty,
                        string.Empty,
                        "未登录或会话已过期。");
                }

                await GatewayHistoryEndpoints.Unauthorized(context, "未登录或会话已过期。");
                return;
            }

            principal = tokenValidation.Principal;
        }

        if (principal?.Identity?.IsAuthenticated != true)
        {
            if (securityOptions.Api.AuditUnauthorizedRequests)
            {
                await GatewayAuthEndpoints.WriteSecurityAuditAsync(
                    context,
                    context.RequestServices.GetService<IGatewayAuditLogStore>(),
                    "api.unauthorized",
                    "unauthorized",
                    context.Request.Path.Value ?? string.Empty,
                    string.Empty,
                    string.Empty,
                    "未登录或会话已过期。");
            }

            await GatewayHistoryEndpoints.Unauthorized(context, "未登录或会话已过期。");
            return;
        }

        context.User = principal;

        string path = context.Request.Path.Value ?? string.Empty;
        bool writesConfiguration = path.StartsWith("/api/config", StringComparison.OrdinalIgnoreCase) &&
                                   !HttpMethods.IsGet(context.Request.Method);
        if (writesConfiguration && !GatewayAuthEndpoints.CanWriteConfiguration(principal))
        {
            if (securityOptions.Api.AuditForbiddenRequests)
            {
                await GatewayAuthEndpoints.WriteSecurityAuditAsync(
                    context,
                    context.RequestServices.GetService<IGatewayAuditLogStore>(),
                    "api.forbidden",
                    "forbidden",
                    path,
                    principal.Identity?.Name ?? string.Empty,
                    principal.FindFirst(ClaimTypes.Role)?.Value ?? string.Empty,
                    "当前用户没有修改网关配置权限。");
            }

            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsJsonAsync(new { success = false, errorMessage = "当前用户没有修改网关配置权限。" });
            return;
        }
    }

    await next();
});


app.UseMiddleware<HaBusinessMiddleware>();
app.UseMiddleware<GatewaySensitiveOperationMiddleware>();
app.MapHaManagement();
app.MapGatewayAuthEndpoints();
app.MapGatewaySensitiveAuthEndpoints();
app.MapGatewaySecurityEndpoints();
app.MapGatewayHealthEndpoints();
app.MapGatewayOpcUaHealthEndpoints();
app.MapGatewayMetricsEndpoints(observabilityOptions);
app.MapGatewayConfigurationEndpoints();
app.MapAcquisitionDiagnosticsEndpoints();
app.MapProtocolDiagnosticEndpoints();
app.MapHistoryValueEndpoints();
app.MapHistoryTrendEndpoints();
app.MapRuleReplayEndpoints();
app.MapTagPreflightEndpoints();
app.MapGatewayCommercialEndpoints();
app.MapGatewayUpdateEndpoints();
app.MapGatewayUpdateWorkerEndpoints();
app.MapGatewayWatchdogEndpoints();
app.MapGatewayScriptEndpoints();
app.MapGatewayModelEndpoints();
app.MapGatewayAi();
app.MapFallback(async context =>
{
    if (context.Request.Path.StartsWithSegments("/api"))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        return;
    }

    string indexPath = Path.Combine(webRoot, "index.html");
    if (!File.Exists(indexPath))
    {
        context.Response.StatusCode = StatusCodes.Status404NotFound;
        await context.Response.WriteAsync("IPC.Gateway.Web static assets were not found. Run npm install && npm run build in IPC.Gateway.Web before publishing IPC.Gateway.WebHost.");
        return;
    }

    context.Response.ContentType = "text/html; charset=utf-8";
    await context.Response.SendFileAsync(indexPath);
});
app.Run();
