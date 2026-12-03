using System.Security.Claims;
using System.Text.Json;
using IPC.Gateway.Core.Application.Users;
using IPC.Gateway.Core.Domain.Users;
using IPC.Gateway.Core.Gateway;
using IPC.Gateway.Inference;
using IPC.Gateway.Scripting.Models;
using IPC.Gateway.Watchdog;
using IPC.Gateway.WebHost.HighAvailability;
using IPC.Plc.Communication.Infrastructure;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiReadTools
{
    private const string ModulePrefix = "module:";

    internal static bool CanReadModule(ClaimsPrincipal user, string sourceId) => sourceId switch
    {
        "module:overview" => GatewayConfigurationSecurity.CanViewRuntimeOverview(user),
        "module:topology" => GatewayAuthEndpoints.CanViewTopology(user) || GatewayAuthEndpoints.CanViewDevices(user),
        "module:mqtt" => GatewayAuthEndpoints.CanViewMqtt(user),
        "module:opcua" => GatewayAuthEndpoints.CanViewOpcUa(user),
        "module:ha" => HaManagementEndpoints.Allowed(user, GatewayPermissions.ViewHa),
        "module:rules" => GatewayAuthEndpoints.CanViewFlowRules(user),
        "module:scripts" => GatewayAuthEndpoints.CanViewScripts(user),
        "module:history-status" => GatewayAuthEndpoints.CanViewHistory(user),
        "module:storage-health" => GatewayAuthEndpoints.CanViewHistory(user) ||
            GatewayAuthEndpoints.CanViewDashboard(user) || GatewayAuthEndpoints.CanViewBigScreen(user),
        "module:security" => GatewayAuthEndpoints.CanViewSecurity(user),
        "module:models" => GatewayAuthEndpoints.CanViewModels(user),
        "module:drivers" => GatewayAuthEndpoints.CanViewDevices(user),
        "module:templates" => GatewayAuthEndpoints.CanViewDevices(user),
        "module:audit" => GatewayAuthEndpoints.CanViewAudit(user),
        "module:maintenance" => GatewayAuthEndpoints.CanViewMaintenance(user),
        "module:users" => GatewayAuthEndpoints.CanViewUsers(user),
        "module:roles" => GatewayAuthEndpoints.CanViewRoles(user) || GatewayAuthEndpoints.CanViewUsers(user) ||
            GatewayAuthEndpoints.CanViewPermissions(user),
        "module:permissions" => GatewayAuthEndpoints.CanViewPermissions(user),
        "module:ai" => GatewayAiAccess.Has(user, GatewayAiAccess.Use),
        _ => false
    };

    private async Task<AiEvidence?> ReadModuleAsync(ClaimsPrincipal user, string topic, string[] names, CancellationToken ct)
    {
        string source = ModulePrefix + topic;
        if (!CanReadModule(user, source)) return null;
        ct.ThrowIfCancellationRequested();
        var observedAt = clock.GetUtcNow();
        (string title, object data) = topic switch
        {
            "overview" => ("Gateway", ReadOverview()),
            "topology" => ("Device topology", ReadTopology(names)),
            "mqtt" => ("MQTT", ReadMqtt()),
            "opcua" => ("OPC UA", ReadOpcUa()),
            "ha" => ("HA", await ReadHaAsync(user, ct)),
            "rules" => ("Rules", ReadRules(names)),
            "scripts" => ("Scripts", await ReadScriptsAsync(names, ct)),
            "history-status" => ("History storage", ReadHistoryStorage()),
            "storage-health" => ("Storage health", ReadStorageHealth(user)),
            "security" => ("Security", ReadSecurity()),
            "models" => ("Model runtime", ReadModels(names)),
            "drivers" => ("Protocol drivers", ReadDrivers(names)),
            "templates" => ("Device templates", ReadDeviceTemplates(names)),
            "audit" => ("Audit", await ReadAuditAsync(names, ct)),
            "maintenance" => ("Maintenance", ReadMaintenance()),
            "users" => ("Users", await ReadUsersAsync(names, ct)),
            "roles" => ("Roles", await ReadRolesAsync(user, names, ct)),
            "permissions" => ("Permission catalog", ReadPermissions(names)),
            "ai" => ("AI assistant", ReadAssistantStatus(user)),
            _ => throw new ArgumentOutOfRangeException(nameof(topic))
        };
        ct.ThrowIfCancellationRequested();
        return new("module", title, source, observedAt, Text: Serialize(data));
    }

    private object ReadAssistantStatus(ClaimsPrincipal user)
    {
        var settings = services.GetRequiredService<GatewayAiConfig>().Read();
        var policy = settings.Policy;
        var models = settings.Providers.Where(provider =>
            GatewayAiChat.CanUse(policy, provider, GatewayAiAccess.AllowsCloud(user))).ToArray();
        return new
        {
            policy.Enabled, policy.AllowGeneralChat, policy.NetworkMode, policy.MaxHistoryMinutes,
            AvailableModelCount = models.Length,
            Models = models.Take(MaxModuleItems).Select(provider => new
            {
                provider.Id, provider.Name, provider.Model, provider.Scope,
                IsDefault = provider.Id == policy.DiagnosisModelId, IsAlarmDefault = provider.Id == policy.AlarmModelId
            })
        };
    }

    private object ReadOverview()
    {
        var status = gateway.GetStatusSummary();
        return new
        {
            status.IsRunning, ProjectId = Clip(status.ProjectId, 96), ProjectName = Clip(status.ProjectName, 120),
            status.ProjectRevision, ConfigurationValid = status.ConfigValidation.IsValid, StartedAt = UtcOrNull(status.StartedTime),
            LastReloadAt = UtcOrNull(status.LastReloadTime), status.DeviceCount, status.EnabledDeviceCount,
            status.OnlineDeviceCount, status.GroupCount, status.TagCount, status.GoodTagCount,
            status.BadTagCount, status.NoDataTagCount,
            Scheduler = new
            {
                status.Scheduler.HealthStatus, status.Scheduler.BackpressureActive, status.Scheduler.MaxConcurrentDevicePolls,
                status.Scheduler.SchedulerIntervalMs, status.Scheduler.TotalFailed, status.Scheduler.TotalSlow,
                status.Scheduler.Queue.PendingCount, status.Scheduler.Queue.RunningCount, status.Scheduler.Queue.QueueLimit,
                status.Scheduler.Timeout.PollTimeoutCount, status.Scheduler.Timeout.ReadTimeoutCount
            },
            System = new
            {
                status.System.CpuUsagePercent, status.System.MemoryUsagePercent, status.System.AvailableMemoryBytes,
                status.System.ProcessWorkingSetBytes, status.System.ThreadPoolWorkerUtilizationPercent,
                SampledAt = UtcOrNull(status.System.SampleTime)
            }
        };
    }

    private object ReadMqtt()
    {
        var status = gateway.GetMqttStatus();
        var config = gateway.CurrentMqttOptions;
        return new
        {
            status.Enabled, status.IsRunning, status.IsConnected, status.PublishEnabled, status.PublishQos,
            status.SparkplugEnabled, status.ReconnectCount, status.PublishedCount, status.FailedPublishes,
            status.OutboxPendingCount, status.OutboxOldestPendingAgeSeconds, status.AlarmPendingCount,
            status.PublishConsecutiveFailureCount, LastConnectedAt = UtcOrNull(status.LastConnectedTime),
            LastPublishAt = UtcOrNull(status.LastPublishTime), LastPublishFailureAt = UtcOrNull(status.LastPublishFailureTime),
            PublishCircuit = status.CircuitBreaker.State,
            Configuration = new
            {
                Host = HostName(config.Host), config.Port, ClientId = Clip(config.ClientId, 100), config.UseTls,
                config.AllowUntrustedCertificates, AuthenticationConfigured = !string.IsNullOrWhiteSpace(config.Username),
                ClientCertificateConfigured = !string.IsNullOrWhiteSpace(config.ClientCertificatePath) ||
                    !string.IsNullOrWhiteSpace(config.ClientCertificateThumbprint),
                BrokerCaConfigured = !string.IsNullOrWhiteSpace(config.CaCertificatePath),
                config.PublishMode, config.PublishSelectedTagsOnly, config.PublishChangedOnly, config.CoalescePendingTelemetry,
                config.PublishUnchangedHeartbeatSeconds, SubscribeTopic = Clip(config.SubscribeTopic, 160),
                PublishTopicTemplate = Clip(config.PublishTopicTemplate, 160), StatusTopic = Clip(config.StatusTopic, 160),
                config.HeartbeatEnabled, config.HeartbeatIntervalSeconds, HeartbeatTopic = Clip(config.HeartbeatTopic, 160),
                config.HeartbeatQos, config.ReconnectSeconds, config.KeepAliveSeconds, config.PublishAckTimeoutMilliseconds,
                config.OutboxMaxMessages, config.OutboxMaxMegabytes, config.OutboxRetentionHours, config.PublishFlushBatchSize,
                SparkplugGroupId = Clip(config.SparkplugGroupId, 96), SparkplugEdgeNodeId = Clip(config.SparkplugEdgeNodeId, 96),
                SparkplugMetricNameTemplate = Clip(config.SparkplugMetricNameTemplate, 120), config.SparkplugEnableCommands,
                config.SparkplugDeviceIdSource, config.SparkplugUseAliases
            }
        };
    }

    private object ReadOpcUa()
    {
        var status = gateway.GetOpcUaStatus();
        var config = gateway.CurrentOpcUaOptions;
        return new
        {
            status.Enabled, status.IsRunning, status.ChannelNodeCount, status.DeviceNodeCount,
            status.GroupNodeCount, status.TagNodeCount, status.ValueUpdateCount,
            StartedAt = UtcOrNull(status.StartedTime), LastValueUpdateAt = UtcOrNull(status.LastValueUpdateTime),
            HasError = !string.IsNullOrEmpty(status.LastError),
            Configuration = new
            {
                ApplicationName = Clip(config.ApplicationName, 120), Endpoint = EndpointAuthority(config.EndpointUrl),
                ListenEndpoint = EndpointAuthority(config.ListenEndpointUrl), EndpointPath = Clip(config.EndpointPath, 100),
                NamespaceUri = Clip(config.NamespaceUri, 140), config.AllowAnonymous, config.UsernamePasswordEnabled,
                config.AutoAcceptUntrustedCertificates, config.SecurityPolicy, config.SecurityMode,
                config.AllowSecurityPolicyNone, config.EnableBasic256SignAndEncrypt, config.EnableBasic256Sha256SignAndEncrypt,
                config.MinimumSamplingIntervalMs, config.PublishDiagnostics
            }
        };
    }

    private async Task<object> ReadHaAsync(ClaimsPrincipal user, CancellationToken ct)
    {
        JsonElement cluster = default;
        if (ha.IsCluster && !ha.AwaitingProvisioning)
        {
            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromSeconds(2));
            try
            {
                var service = services.GetRequiredService<HaManagementService>();
                cluster = JsonSerializer.SerializeToElement(await service.StatusAsync(
                    HaManagementEndpoints.Allowed(user, GatewayPermissions.SwitchHa), deadline.Token), Json);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is OperationCanceledException or HttpRequestException or IPC.Gateway.HighAvailability.HaRequestException)
            {
                // Local state remains useful when the witness can't answer.
            }
        }
        return new
        {
            ha.IsCluster, ha.ManagedStandalone, ha.IsParked, ha.BusinessReady, ha.Epoch, ha.CanRunBusiness,
            ha.AwaitingProvisioning, ha.HandoverRequested, ha.DisasterTakeoverActive,
            ClusterId = Clip(ha.ClusterId, 96), NodeId = Clip(ha.NodeId, 32), WitnessCount = ha.Endpoints.Count,
            ClusterStatusAvailable = cluster.ValueKind == JsonValueKind.Object,
            Owner = JsonText(cluster, "owner"), LastKnownOwner = JsonText(cluster, "lastKnownOwner"),
            Authority = JsonText(cluster, "authority"), LocalRole = JsonText(cluster, "localRole"),
            Members = cluster.ValueKind == JsonValueKind.Object && cluster.TryGetProperty("members", out var members) &&
                members.ValueKind == JsonValueKind.Array ? members.EnumerateArray().Take(3).Select(member => new
                {
                    NodeId = JsonText(member, "nodeId"), Role = JsonText(member, "role"),
                    Ready = JsonFlag(member, "ready"), Reachable = JsonFlag(member, "reachable"),
                    Maintenance = JsonFlag(member, "maintenance"), ConfigVersion = JsonText(member, "configVersion")
                }).ToArray() : null
        };
    }

    private async Task<object> ReadScriptsAsync(string[] names, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(2));
        var overview = await scripts.GetOverviewAsync(deadline.Token);
        var runtimeById = overview.RuntimeStatuses.ToLookup(status => status.ScriptId, StringComparer.OrdinalIgnoreCase);
        var connectionNames = overview.Connections.ToLookup(item => item.Id, StringComparer.OrdinalIgnoreCase);
        var pointName = GatewayAiOperations.ScriptPointNameLookup(gateway.CurrentProject);
        var selected = overview.Scripts.Where(script => Matches(names, script.Id, script.Name)).ToArray();
        return new
        {
            ScriptCount = overview.Scripts.Count,
            EnabledScriptCount = overview.Scripts.Count(script => script.Enabled),
            overview.QueueStatus.PendingCount, overview.QueueStatus.FailedCount, overview.QueueStatus.LastSuccessUtc,
            overview.QueueStatus.SucceededCount, overview.QueueStatus.RetriedCount,
            ConnectionCount = overview.Connections.Count, TargetCount = overview.Targets.Count,
            MatchedScripts = selected.Length,
            Scripts = selected.Take(MaxModuleItems)
                .Select(script =>
                {
                    var status = runtimeById[script.Id].FirstOrDefault();
                    return new
                    {
                        Id = Clip(script.Id, 96), Name = Clip(script.Name, 120), script.Enabled,
                        Type = script.ScriptType.ToString(), Trigger = script.TriggerType.ToString(), script.PublishedVersion,
                        State = status?.State.ToString(), status?.ExecutionCount, status?.FailureCount, status?.LastFinishedUtc,
                        status?.LastDurationMilliseconds, script.Version, script.PublishedUtc, script.UpdatedUtc,
                        IntervalSeconds = script.TriggerType == ScriptTriggerType.Interval ? (int?)script.IntervalSeconds : null,
                        TriggerTag = pointName(script.TriggerTagPath), TagChangeMode = script.TagChangeMode.ToString(),
                        script.DebounceMilliseconds, script.TimeoutSeconds,
                        AllowedWriteTagCount = script.AllowedWriteTagPaths.Count,
                        AllowedWriteTags = names.Length == 0 ? null : script.AllowedWriteTagPaths.Take(5).Select(pointName),
                        script.MaxWritesPerExecution, Scope = script.ValueTransformScope.ToString(),
                        Category = Clip(script.NodeCategory, 64), InputType = Clip(script.InputDataType, 32),
                        OutputType = Clip(script.OutputDataType, 32), script.TransformTimeoutMilliseconds,
                        HasSource = !string.IsNullOrWhiteSpace(script.SourceCode), HasError = !string.IsNullOrEmpty(status?.LastError)
                    };
                }),
            Connections = overview.Connections.Where(item => Matches(names, item.Id, item.Name)).Take(MaxModuleItems)
                .Select(item => new
                {
                    Id = Clip(item.Id, 96), Name = Clip(item.Name, 100), Provider = item.Provider.ToString(),
                    item.Enabled, item.ConnectionTimeoutSeconds,
                    ConnectionConfigured = !string.IsNullOrWhiteSpace(item.ConnectionString)
                }),
            WriteTargets = overview.Targets.Where(item => Matches(names, item.Id, item.Name)).Take(MaxModuleItems)
                .Select(item => new
                {
                    Id = Clip(item.Id, 96), Name = Clip(item.Name, 100),
                    ConnectionName = connectionNames[item.ConnectionId].FirstOrDefault()?.Name,
                    Schema = Clip(item.Schema, 80), Table = Clip(item.Table, 80), item.Enabled, item.AllowInsert, item.AllowUpdate,
                    item.MaxAffectedRows, AllowedColumnCount = item.AllowedColumns.Count,
                    AllowedColumns = names.Length == 0 ? null : item.AllowedColumns.Take(32).Select(column => Clip(column, 100)),
                    KeyColumns = item.KeyColumns.Take(8).Select(column => Clip(column, 100))
                })
        };
    }

    internal async Task<AiEvidence> ReadScriptPageAsync(ClaimsPrincipal user, string id, bool published,
        int offset, int? expectedVersion, CancellationToken ct)
    {
        if (!GatewayAuthEndpoints.CanViewScripts(user)) throw new GatewayAiException("AI_FORBIDDEN", "当前账号没有查看脚本的权限。", 403);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(3));
        var catalog = await scripts.GetOverviewAsync(timeout.Token);
        var script = catalog.Scripts.FirstOrDefault(s => Same(s.Id, id))
            ?? throw new GatewayAiException("AI_SCRIPT_NOT_FOUND", "未找到指定脚本。", 404);
        int version = published ? script.PublishedVersion : script.Version;
        string source = (published ? script.PublishedSourceCode : script.SourceCode) ?? "";
        if (offset < 0 || offset > source.Length || offset > 0 && expectedVersion != version)
            throw new GatewayAiException("AI_SCRIPT_PAGE_INVALID", "脚本版本或位置已变化，请从头读取。", 422);
        if (GatewayAiKnowledge.ContainsProtectedMaterial(source))
            throw new GatewayAiException("AI_SCRIPT_PROTECTED", "脚本中检测到凭据或受保护材料，无法提供给模型。", 422);
        int end = offset + Math.Min(6000, source.Length - offset);
        if (end < source.Length && char.IsLowSurrogate(source[end])) end--;
        var page = new { script.Id, script.Name, published, version, offset, totalCharacters = source.Length,
            nextOffset = end < source.Length ? (int?)end : null, source = source[offset..end] };
        return new("module", script.Name, "module:scripts", clock.GetUtcNow(), Text: Serialize(page));
    }

    private object ReadHistoryStorage()
    {
        var status = gateway.GetHistoryStats();
        var config = gateway.CurrentHistoryOptions;
        return new
        {
            status.Enabled, status.IsRunning, status.IsDegraded, status.RetentionDays, status.TieringEnabled,
            status.HotRetentionDays, status.ColdRetentionDays, status.DataProcessingEnabled,
            status.DownsamplingEnabled, status.CompressionEnabled, status.WrittenValueCount, status.SkippedValueCount,
            status.TotalBytes, status.AlarmFiles, status.ValueFiles, LastErrorAt = UtcOrNull(status.LastErrorTime),
            LastCleanupAt = UtcOrNull(status.LastCleanupTime), NextCleanupAt = UtcOrNull(status.NextCleanupTime),
            status.HotFileCount, status.ColdFileCount, status.HotBytes, status.ColdBytes, status.CompressedFileCount,
            status.ReceivedValueCount, status.CompressedValueCount, status.DownsampledValueCount,
            status.FilledValueCount, status.AggregatedValueCount,
            Configuration = new
            {
                config.MaxViewRecords, config.BatchWriteEnabled, config.BatchFlushIntervalMs, config.BatchMaxLines,
                config.Storage.RetentionPolicy, config.Storage.AutoCleanupEnabled, config.Storage.CleanupIntervalHours,
                config.Storage.MaxStorageMegabytes, config.Storage.ValueFileSegmentMegabytes, config.Storage.CompressAfterDays,
                config.DataProcessing.CompressionTolerance, config.DataProcessing.DownsamplingIntervalMs,
                config.DataProcessing.AlignmentEnabled, config.DataProcessing.AlignmentIntervalMs, config.DataProcessing.FillEnabled,
                config.DataProcessing.FillIntervalMs, config.DataProcessing.FillMaxGapSeconds,
                FillMode = Clip(config.DataProcessing.FillMode, 48), config.DataProcessing.AggregationEnabled,
                config.DataProcessing.AggregationIntervalSeconds, Methods = Clip(config.DataProcessing.AggregationMethods, 96)
            }
        };
    }

    private object ReadSecurity()
    {
        var trust = PlcDriverPluginRegistry.GetDriverTrustPolicy();
        return new
        {
            security.Tls.RequireHttps, security.Tls.EnableHttpsRedirection, security.Tls.EnableHsts,
            security.Tls.HttpsPort, security.Tls.HstsMaxAgeDays, MinimumTls = security.Tls.ResolveMinimumProtocol().ToString(),
            TlsCertificateConfigured = !string.IsNullOrWhiteSpace(security.Tls.CertificatePath),
            ApiTokensEnabled = security.ApiTokens.Enabled, ApiTokensRequireHttps = security.ApiTokens.RequireHttps,
            ConfiguredTokenCount = security.ApiTokens.Tokens.Count, EnabledTokenCount = security.ApiTokens.Tokens.Count(item => item.Enabled),
            security.Api.RequireAuthenticationForHealth, security.Api.AuditUnauthorizedRequests, security.Api.AuditForbiddenRequests,
            security.Api.AuditConfigurationRequestHash, security.Api.MaxAuditedBodyBytes,
            SecretProtectionEnabled = secretProtection.Enabled,
            PasswordPolicyEnabled = accountSecurity.Password.Enabled, PasswordPolicy = accountSecurity.Password,
            AccountLockoutEnabled = accountSecurity.Lockout.Enabled, AccountLockout = accountSecurity.Lockout,
            security.Certificates.IncludeTlsCertificate, security.Certificates.IncludeOpcUaCertificateStore,
            security.Certificates.ExpiringSoonDays, DriverSignatureRequired = trust.RequireSignature,
            DriverTrustKeyConfigured = trust.PublicKeyConfigured
        };
    }

    private object ReadModels(string[] names)
    {
        var catalog = services.GetRequiredService<OnnxModelCatalogService>();
        var status = catalog.GetRuntimeStats();
        var models = catalog.GetModels();
        var matching = models.Where(model => Matches(names, model.Id, model.Name)).ToArray();
        return new
        {
            status.TotalRuns, status.SuccessfulRuns, status.FailedRuns,
            status.TotalDurationMilliseconds, status.LastRunUtc, HasError = !string.IsNullOrEmpty(status.LastError),
            ModelCount = models.Count, MatchedModels = matching.Length,
            Models = matching.Take(MaxModuleItems).Select(model => new
            {
                Id = Clip(model.Id, 96), Name = Clip(model.Name, 120), Purpose = Clip(model.Purpose, 80),
                model.PublishedVersion, model.UpdatedUtc, VersionCount = model.Versions.Count,
                Versions = model.Versions.OrderByDescending(version => version.Version == model.PublishedVersion)
                    .ThenByDescending(version => version.Version).Take(names.Length > 0 ? 2 : 1)
                    .Select(version => new
                    {
                        version.Version, Status = Clip(version.Status, 32), version.FileSize, version.PublishedUtc,
                        InputCount = version.Inputs.Count, OutputCount = version.Outputs.Count,
                        Inputs = names.Length == 0 ? null : version.Inputs.Take(4).Select(ModelTensor),
                        Outputs = names.Length == 0 ? null : version.Outputs.Take(4).Select(ModelTensor)
                    })
            })
        };
    }

    private object ReadDrivers(string[] names)
    {
        var catalog = services.GetRequiredService<GatewayProtocolCatalogService>().GetProtocols(refresh: false);
        var matching = catalog.Where(driver => names.Length == 0 || names.Any(name =>
            driver.DriverId.Equals(name, StringComparison.OrdinalIgnoreCase) ||
            driver.DisplayName.Contains(name, StringComparison.OrdinalIgnoreCase) ||
            driver.Protocol.Contains(name, StringComparison.OrdinalIgnoreCase))).ToArray();
        return new
        {
            AvailableDrivers = catalog.Count,
            MatchedDrivers = matching.Length,
            DisplayedDrivers = matching.Take(24).Select(driver => new
            {
                DisplayName = Clip(driver.DisplayName, 96), Protocol = Clip(driver.Protocol, 48), driver.BuiltIn,
                Category = Clip(driver.Category, 48), SignatureStatus = Clip(driver.SignatureStatus, 32),
                driver.Capabilities.SupportsRead, driver.Capabilities.SupportsWrite,
                driver.Capabilities.SupportsBatchRead, driver.Capabilities.SupportsSubscription, driver.Capabilities.MaxBatchItems,
                driver.Capabilities.SupportsNativeAsync, driver.Capabilities.SupportsAddressValidation
            }),
            DriverSettings = names.Length == 0 ? null : matching.Take(2).Select(driver => new
            {
                Id = Clip(driver.DriverId, 96), PreferredReadMode = Clip(driver.Capabilities.PreferredReadMode, 48),
                ParameterCount = driver.Parameters.Count,
                Parameters = driver.Parameters.Take(24).Select(parameter => new
                {
                    Key = Clip(parameter.Key, 64), Label = Clip(parameter.Label, 64), Type = Clip(parameter.ParameterType, 32),
                    parameter.Required, SensitiveInput = parameter.Secret, parameter.ReadOnly, parameter.Min, parameter.Max,
                    Default = parameter.Secret ? null : Clip(parameter.DefaultValue, 128),
                    Options = parameter.Options.Take(10).Select(option => Clip(option, 80))
                }),
                AddressExamples = driver.TagAddressExamples.Take(12).Select(example => new
                { DataType = Clip(example.Key, 32), Address = Clip(example.Value, 128) })
            })
        };
    }

    private object ReadDeviceTemplates(string[] names)
    {
        var templates = services.GetRequiredService<GatewayDeviceTemplateService>().ListTemplates();
        var matching = templates.Where(template => Matches(names, template.TemplateId, template.Name) ||
            Matches(names, template.TemplateId, template.Protocol)).ToArray();
        return new { TemplateCount = templates.Count, Matched = matching.Length, Templates = matching.Take(18).Select(template => new
        {
            template.TemplateId, template.Name, template.Protocol, template.DriverId, template.DefaultPort, template.DefaultStation,
            template.GroupCount, template.TagCount, Description = Clip(template.Description, 180)
        }) };
    }

    private async Task<object> ReadAuditAsync(string[] names, CancellationToken ct)
    {
        const int limit = 12;
        var audit = services.GetRequiredService<IGatewayAuditLogStore>();
        var rows = await audit.QueryAsync(new GatewayAuditLogQuery { Limit = limit, Target = names.FirstOrDefault() ?? "" })
            .WaitAsync(TimeSpan.FromSeconds(2), ct);
        return new
        {
            SampleLimit = limit,
            RecentEvents = rows.Take(limit).Select(row => new
            {
                At = UtcOrNull(row.Timestamp), Action = Clip(row.Action, 80), Outcome = Clip(row.Outcome, 32),
                Level = Clip(row.Level, 32), User = Clip(row.UserName, 80), Role = Clip(row.Role, 48),
                Source = Clip(row.Source, 48), HasError = !string.IsNullOrEmpty(row.ErrorMessage)
            })
        };
    }

    private object ReadMaintenance()
    {
        var update = services.GetRequiredService<GatewayUpdatePackageService>().GetProgress();
        var updateOptions = services.GetRequiredService<GatewayUpdateMaintenanceOptions>();
        var watchdog = services.GetRequiredService<IGatewayWatchdogService>().GetSnapshot();
        return new
        {
            update.CurrentVersion, UpdatesEnabled = updateOptions.Enabled, updateOptions.MaxPackageMegabytes,
            updateOptions.RequirePackageFileDigests, updateOptions.RequirePackageSignature,
            TrustedPackagePublicKeyConfigured = !string.IsNullOrWhiteSpace(updateOptions.TrustedPackagePublicKeyPath) ||
                !string.IsNullOrWhiteSpace(updateOptions.TrustedPackagePublicKeyPem),
            HasUpdateAction = update.PendingAction != null, TargetVersion = Clip(update.PendingAction?.Version, 48),
            UpdateAction = Clip(update.PendingAction?.ActionType, 32), UpdateStatus = Clip(update.PendingAction?.Status, 48),
            UpdateProgressPercent = update.PendingAction?.ProgressPercent,
            WatchdogEnabled = watchdog.Enabled, WatchdogState = Clip(watchdog.State, 48), watchdog.CheckCount,
            watchdog.RecoveryAttemptCount, watchdog.RecoveryFailureCount, watchdog.BlockedRecoveryCount, watchdog.RecoverySuccessCount,
            LastWatchdogCheckAt = UtcOrNull(watchdog.LastCheckTime), LastRecoveryAt = UtcOrNull(watchdog.LastRecoveryTime),
            watchdog.RestartProtection.RecoveryBlocked, watchdog.RestartProtection.HostRestartBlocked,
            Checks = watchdog.Checks.Take(8).Select(check => new { Name = Clip(check.Name, 72), State = Clip(check.State, 32) })
        };
    }

    private async Task<object> ReadUsersAsync(string[] names, CancellationToken ct)
    {
        var accounts = await services.GetRequiredService<IGatewayUserApplicationService>().GetUsersAsync()
            .WaitAsync(TimeSpan.FromSeconds(2), ct);
        int enabled = accounts.Count(account => account.Enabled);
        var matching = accounts.Where(account => Matches(names, account.Id, account.Username) ||
            Matches(names, account.Id, account.DisplayName)).ToArray();
        return new
        {
            AccountCount = accounts.Count, EnabledAccounts = enabled, DisabledAccounts = accounts.Count - enabled,
            MatchedAccounts = matching.Length,
            Accounts = matching.Take(12).Select(account => new
            {
                Id = Clip(account.Id, 96), Username = Clip(account.Username, 80), DisplayName = Clip(account.DisplayName, 80),
                Role = Clip(account.Role, 80), account.Enabled, LastLoginAt = UtcOrNull(account.LastLoginTime),
                LockedUntil = account.LockoutEndTime.ToUniversalTime() > clock.GetUtcNow().UtcDateTime ?
                    UtcOrNull(account.LockoutEndTime) : null
            })
        };
    }

    private async Task<object> ReadRolesAsync(ClaimsPrincipal user, string[] names, CancellationToken ct)
    {
        var roles = await services.GetRequiredService<IGatewayRoleApplicationService>().GetRolesAsync()
            .WaitAsync(TimeSpan.FromSeconds(2), ct);
        int builtIn = roles.Count(role => role.IsSystem);
        var matching = roles.Where(role => Matches(names, role.Id, role.Name) ||
            Matches(names, role.Id, role.DisplayName)).ToArray();
        bool canViewAssignments = GatewayAuthEndpoints.CanViewRoles(user) || GatewayAuthEndpoints.CanViewPermissions(user);
        int permissionLimit = names.Length > 0 && matching.Length == 1 ? 64 : 8;
        return new
        {
            RoleCount = roles.Count, BuiltInRoles = builtIn, CustomRoles = roles.Count - builtIn,
            EnabledRoles = roles.Count(role => role.Enabled), MatchedRoles = matching.Length,
            Roles = matching.Take(MaxModuleItems).Select(role => new
            {
                Id = Clip(role.Id, 96), Name = Clip(role.Name, 80), DisplayName = Clip(role.DisplayName, 80),
                role.Enabled, role.IsSystem, role.UserCount,
                PermissionCount = canViewAssignments ? (int?)role.Permissions.Count : null,
                Permissions = canViewAssignments ? role.Permissions.Take(permissionLimit).Select(permission => Clip(permission, 80)) : null
            })
        };
    }

    private object ReadPermissions(string[] names)
    {
        const int limit = 24;
        var catalog = services.GetRequiredService<IGatewayRoleApplicationService>().GetPermissionCatalog();
        var matching = catalog.Where(item => Matches(names, item.Key, item.Name) ||
            Matches(names, item.Key, item.Group) || Matches(names, item.Key, item.Page)).ToArray();
        return new
        {
            PermissionCount = catalog.Count, MatchedPermissions = matching.Length, SampleLimit = limit,
            Permissions = matching.Take(limit).Select(item => new
            {
                Key = Clip(item.Key, 80), Name = Clip(item.Name, 80),
                Group = Clip(item.Group, 48), Page = Clip(item.Page, 48), Action = Clip(item.Action, 48)
            })
        };
    }

    private object ReadTopology(string[] names)
    {
        const int limit = 8;
        var project = gateway.GetProjectWithRevision(out string revision);
        var status = gateway.GetStatus();
        var runtimeById = status.Devices.ToLookup(device => device.DeviceId, StringComparer.OrdinalIgnoreCase);
        var channelsById = project.Channels.ToLookup(channel => channel.Id, StringComparer.OrdinalIgnoreCase);
        var perChannel = project.Devices.ToLookup(device => device.ChannelId, StringComparer.OrdinalIgnoreCase);
        var matching = project.Devices.Where(device => Matches(names, device.Id, device.Name) ||
            channelsById[device.ChannelId].Any(channel => Matches(names, channel.Id, channel.Name))).ToArray();
        var channels = project.Channels.Where(channel => Matches(names, channel.Id, channel.Name) ||
            perChannel[channel.Id].Any(device => Matches(names, device.Id, device.Name))).ToArray();
        return new
        {
            ProjectRevision = revision, ChannelCount = project.Channels.Count, DeviceCount = project.Devices.Count,
            MatchedChannels = channels.Length, MatchedDevices = matching.Length, SampleLimit = limit,
            Channels = channels.Take(limit).Select(channel => new
            {
                Id = Clip(channel.Id, 80), Name = Clip(channel.Name, 96), channel.Enabled,
                Protocol = channel.Protocol.ToString(), DeviceCount = perChannel[channel.Id].Count()
            }),
            Devices = matching.Take(limit).Select(device =>
            {
                var runtime = status.ProjectRevision == revision ? runtimeById[device.Id].FirstOrDefault() : null;
                return new
                {
                    Id = Clip(device.Id, 80), Name = Clip(device.Name, 96), ChannelId = Clip(device.ChannelId, 80), device.Enabled,
                    Protocol = device.Protocol.ToString(), Status = Clip(runtime?.Status, 32), runtime?.IsConnected,
                    GroupCount = device.Groups.Count, PointCount = device.Tags.Count + device.Groups.Sum(group => group.Tags.Count),
                    Groups = names.Length == 0 ? null : device.Groups.Take(4).Select(group => new
                    {
                        Name = Clip(group.Name, 96), group.Enabled, PointCount = group.Tags.Count
                    })
                };
            })
        };
    }

    private object ReadStorageHealth(ClaimsPrincipal user)
    {
        var thresholds = gateway.CurrentStorageHealthThresholds;
        var history = gateway.GetHistoryStats();
        var mqtt = GatewayAuthEndpoints.CanViewMqtt(user) ? gateway.GetMqttStatus() : null;
        return new
        {
            Thresholds = thresholds,
            History = history.Enabled ? StorageStatus(history.Directory, thresholds) : null,
            ColdHistory = history.Enabled && history.TieringEnabled ? StorageStatus(history.ColdDirectory, thresholds) : null,
            MqttOutbox = mqtt?.Enabled == true ? StorageStatus(mqtt.OutboxDirectory, thresholds) : null
        };
    }

    private static object? StorageStatus(string? directory, StorageHealthThresholds thresholds)
    {
        if (string.IsNullOrWhiteSpace(directory)) return null;
        var status = StorageHealthEvaluator.EvaluatePath(directory, thresholds);
        return new
        {
            status.HealthStatus, status.IsAvailable, status.AvailableBytes, status.TotalBytes,
            status.AvailablePercent, status.UsagePercent, SampledAt = UtcOrNull(status.SampleTime)
        };
    }

    private static object ModelTensor(OnnxTensorDescriptor tensor) => new
    {
        Name = Clip(tensor.Name, 80), ElementType = Clip(tensor.ElementType, 48), Dimensions = tensor.Dimensions.Take(8)
    };

    private static string? HostName(string? host) => Uri.CheckHostName(host) == UriHostNameType.Unknown ? null : Clip(host, 160);

    private static string? EndpointAuthority(string? endpoint) =>
        Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) && uri.Host.Length > 0 && uri.UserInfo.Length == 0
            ? Clip(uri.GetComponents(UriComponents.SchemeAndServer, UriFormat.UriEscaped), 180) : null;

    private static string? JsonText(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) && field.ValueKind == JsonValueKind.String
            ? Clip(field.GetString(), 96) : null;

    private static bool? JsonFlag(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var field) &&
        field.ValueKind is JsonValueKind.True or JsonValueKind.False ? field.GetBoolean() : null;

    private static bool Matches(string[] names, string id, string name) => names.Length == 0 || names.Any(value =>
        id.Equals(value, StringComparison.OrdinalIgnoreCase) || name.Contains(value, StringComparison.OrdinalIgnoreCase));

    private static DateTimeOffset? UtcOrNull(DateTime value) => value == default ? null : new(value.ToUniversalTime());
}
