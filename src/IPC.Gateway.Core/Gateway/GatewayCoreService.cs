/*----------------------------------------------------------------
* 项目名称 ：IPC.Gateway.Core.Gateway
* 项目描述 ：
* 类 名 称 ：GatewayCoreService
* 类 描 述 ：
* 所在的域 ：
* 命名空间 ：IPC.Gateway.Core.Gateway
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
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using IPC;
using IPC.EdgeGateway;
using IPC.Gateway.DataProcessing;
using IPC.Gateway.Core.Domain.Configuration;
using IPC.Gateway.Core.Infrastructure.Persistence;
using IPC.Plc.Communication.Core;
using IPC.Runtime.Configuration;
using IPC.Runtime.Engine;
using IPC.Runtime.Indexing;
using IPC.Runtime.Values;

namespace IPC.Gateway.Core.Gateway
{
    
    
    
    
    
    
    
    
    
    public sealed partial class GatewayCoreService : IDisposable
    {
        private readonly object _syncRoot;
        private readonly SemaphoreSlim _configurationMutationSemaphore;
        private readonly IGatewayConfigurationRepository _configurationStore;
        public IPlcWriteAttemptAuthorizer? WriteAuthority { get; }
        private readonly GatewayRuntimeStateCache _runtimeStateCache;
        private readonly GatewayRuntimeOptions _runtimeOptions;
        private readonly SystemResourceMonitor _systemResources;
        private LocalHistoryOptions _historyOptions;
        private StorageHealthThresholds _storageHealthThresholds;
        private LocalHistoryService _history;
        private MqttGatewayOptions _mqttOptions;
        private MqttGatewayService _mqtt;
        public GatewayAlarmJournal AlarmJournal { get; }
        private readonly ThresholdAlarmConsumer _alarmConsumer;
        private OpcUaServerOptions _opcUaOptions;
        private OpcUaServerService _opcUa;
        private readonly IFlowRuleEngineFactory _flowRuleEngineFactory;
        private readonly IModelInferenceService _modelInference;
        private readonly IValueTransformScriptRuntime _valueTransformScripts;
        private IFlowRuleEngineService _flowRuleEngine;
        private ProjectConfig _project = null!;
        // Replaced as a unit when a new project is installed. Readers keep a stable scope.
        private ProjectRuntimeScope _runtimeScope = null!;
        public string ProjectRevision => Volatile.Read(ref _runtimeScope).Revision;

        private ProjectConfigValidationResult _lastValidation;
        private DateTime _startedTime;
        private DateTime _lastReloadTime;
        private bool _disposed;

        public GatewayCoreService(
            GatewayRuntimeOptions runtimeOptions,
            MqttGatewayOptions mqttOptions,
            OpcUaServerOptions opcUaOptions,
            LocalHistoryOptions historyOptions,
            StorageHealthThresholds storageHealthThresholds,
            IFlowRuleEngineFactory? flowRuleEngineFactory = null,
            IModelInferenceService? modelInference = null,
            IValueTransformScriptRuntime? valueTransformScripts = null,
            GatewayMessageLanguage? messageLanguage = null,
            IPlcWriteAttemptAuthorizer? writeAuthority = null,
            IGatewayRuleAlarmObserver? ruleAlarmObserver = null)
        {
            WriteAuthority = writeAuthority;
            _syncRoot = new object();
            _configurationMutationSemaphore = new SemaphoreSlim(1, 1);
            _runtimeOptions = runtimeOptions == null ? new GatewayRuntimeOptions() : runtimeOptions;
            if (_runtimeOptions.Resilience == null)
                _runtimeOptions.Resilience = new GatewayResilienceOptions();
            _configurationStore = GatewayStartupTiming.Measure("准备配置数据库", () =>
                new SqlSugarGatewayConfigurationRepository(_runtimeOptions.Database, _runtimeOptions.SecretProtection, writeAuthority as IGatewayDatabaseOwner));
            _runtimeStateCache = new GatewayRuntimeStateCache();
            _systemResources = new SystemResourceMonitor();
            _flowRuleEngineFactory = flowRuleEngineFactory ?? new NoopFlowRuleEngineFactory();
            _modelInference = modelInference ?? NoopModelInferenceService.Instance;
            _valueTransformScripts = valueTransformScripts ?? NoopValueTransformScriptRuntime.Instance;
            Runtime = GatewayStartupTiming.Measure("创建采集引擎", () => new RuntimeEngine(_runtimeOptions.Scheduler, _valueTransformScripts, writeAuthority));
            _mqttOptions = GatewayStartupTiming.Measure("读取MQTT配置", () => _configurationStore.LoadOrCreateMqtt(mqttOptions));
            _opcUaOptions = GatewayStartupTiming.Measure("读取OPC-UA配置", () => _configurationStore.LoadOrCreateOpcUa(opcUaOptions));
            _historyOptions = GatewayStartupTiming.Measure("读取历史库配置", () => _configurationStore.LoadOrCreateHistory(historyOptions));
            // Use the installation's data root, independent of later edits to ordinary history.
            string historyDirectory = string.IsNullOrWhiteSpace(historyOptions?.Directory)
                ? Path.Combine("Data", "History") : historyOptions.Directory.Trim().Replace('\\', Path.DirectorySeparatorChar);
            string dataRoot = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(
                Path.GetFullPath(historyDirectory, AppContext.BaseDirectory))) ?? AppContext.BaseDirectory;
            AlarmJournal = new GatewayAlarmJournal(Path.Combine(dataRoot, "Alarms", "alarms.sqlite"),
                () => Volatile.Read(ref _historyOptions), _runtimeOptions.Database, writeAuthority as IGatewayDatabaseOwner, ruleAlarmObserver);
            _alarmConsumer = new ThresholdAlarmConsumer((RuntimeEngine)Runtime, AlarmJournal, () => Volatile.Read(ref _mqttOptions), messageLanguage);
            _storageHealthThresholds = GatewayStartupTiming.Measure("读取存储健康配置", () => _configurationStore.LoadOrCreateStorageHealth(storageHealthThresholds));
            SetCurrentProject(new ProjectConfig());
            _lastValidation = new ProjectConfigValidationResult();
            _history = GatewayStartupTiming.Measure("准备本地历史库", CreateHistoryService);
            _mqtt = GatewayStartupTiming.Measure("准备MQTT发件箱", CreateMqttService);
            _opcUa = CreateOpcUaService();
            _flowRuleEngine = CreateFlowRuleEngine();
        }

        public IRuntimeService Runtime { get; private set; }

        public bool IsRunning
        {
            get { return Runtime != null && Runtime.IsRunning; }
        }

        public ProjectConfig CurrentProject
        {
            get => GetProjectWithRevision(out _);
        }

        public ProjectConfig GetProjectWithRevision(out string revision)
        {
            lock (_syncRoot)
            {
                revision = ProjectRevision;
                return ProjectConfigCloner.Clone(_project);
            }
        }

        public MqttGatewayOptions CurrentMqttOptions
        {
            get
            {
                lock (_syncRoot)
                    return _mqttOptions.Clone();
            }
        }

        public OpcUaServerOptions CurrentOpcUaOptions
        {
            get
            {
                lock (_syncRoot)
                    return _opcUaOptions.Clone();
            }
        }

        public LocalHistoryOptions CurrentHistoryOptions
        {
            get
            {
                lock (_syncRoot)
                    return _historyOptions.Clone();
            }
        }

        public StorageHealthThresholds CurrentStorageHealthThresholds
        {
            get
            {
                lock (_syncRoot)
                    return _storageHealthThresholds.Clone();
            }
        }

        private bool _standbyPrepared;
        private string? _preparedConfiguration;
        public string ReadActiveConfigurationVersions()
        {
            using var db = new SqlSugarConnectionFactory(_runtimeOptions.Database).Create();
            return ReadActiveConfigurationVersions(db);
        }

        private static string ReadActiveConfigurationVersions(SqlSugar.ISqlSugarClient db)
        {
            var rows = db.Queryable<GatewayConfigurationEntity>().Where(r => r.Active)
                .Select(r => new { r.ConfigType, r.Version }).ToList();
            return string.Join("|", rows.OrderBy(r => r.ConfigType, StringComparer.Ordinal).Select(r => r.ConfigType + "=" + r.Version));
        }
        public TimeSpan HaProgressTimeout => TimeSpan.FromMilliseconds(Math.Max(5000, 3 * (_runtimeOptions.Scheduler?.SchedulerIntervalMs ?? 50)));

        public string PrepareStandby(CancellationToken cancellationToken)
        {
            lock (_syncRoot)
            {
                if (Runtime.IsRunning) throw new InvalidOperationException("HA_BUSINESS_NOT_DRAINED");
                var version = ReadActiveConfigurationVersions();
                if (_standbyPrepared && version == _preparedConfiguration) return version;
                _standbyPrepared = false;
                ApplyHistoryOptions(_configurationStore.LoadOrCreateHistory(_historyOptions), false);
                ApplyMqttOptions(_configurationStore.LoadOrCreateMqtt(_mqttOptions), false);
                ApplyOpcUaOptions(_configurationStore.LoadOrCreateOpcUa(_opcUaOptions), false);
                _storageHealthThresholds = _configurationStore.LoadOrCreateStorageHealth(_storageHealthThresholds);
                PrepareRuntimeDependencies(cancellationToken, (name, step) =>
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    GatewayStartupTiming.Measure(name, step);
                });
                if (version != ReadActiveConfigurationVersions()) throw new InvalidOperationException("HA_CONFIGURATION_CHANGED");
                _standbyPrepared = true;
                return _preparedConfiguration = version;
            }
        }

        private void PrepareRuntimeDependencies(CancellationToken cancellationToken, Action<string, Action> RunStep)
        {
            RunStep("从数据库加载项目", () => SetCurrentProject(LoadProject()));
            RunStep("并行准备运行依赖", () =>
            {
                using var preparation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                // At most two script compiler workers plus one certificate preparation worker.
                // Neither job starts acquisition or exposes partially processed tag values.
                Task scripts = Task.Run(() => GatewayStartupTiming.MeasureAsync("预编译项目引用脚本",
                    () => _valueTransformScripts.PrepareProjectAsync(_project, preparation.Token)), preparation.Token);
                Task certificates = Task.Run(() => GatewayStartupTiming.Measure("准备OPC-UA配置与证书", _opcUa.Prepare), preparation.Token);
                Task dependencies = Task.WhenAll(scripts, certificates);
                try
                {
                    RunStep("校验项目与协议驱动", () =>
                    {
                        _lastValidation = ProjectConfigValidator.Validate(_project);
                        if (!_lastValidation.IsValid)
                            throw new InvalidOperationException("项目配置校验失败：" + string.Join("；", _lastValidation.Errors.ToArray()));
                    });
                    dependencies.GetAwaiter().GetResult();
                }
                catch
                {
                    preparation.Cancel();
                    // Join before the host can dispose services used by an initialization worker.
                    try { dependencies.GetAwaiter().GetResult(); } catch { }
                    throw;
                }
            });
        }

        public void Start() => Start(CancellationToken.None);

        public void Start(CancellationToken cancellationToken)
        {
            void RunStep(string name, Action start)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (WriteAuthority is { CanRunBusiness: false }) throw new PlcWriteDeniedException("HA_NOT_ACTIVE");
                GatewayStartupTiming.Measure(name, start);
            }

            lock (_syncRoot)
            {
                if (Runtime.IsRunning)
                    return;

                if (WriteAuthority is IGatewayDatabaseOwner { IsCluster: true } owner)
                    RunStep("在业务库登记仲裁任期", () =>
                    {
                        using var db = new SqlSugarConnectionFactory(_runtimeOptions.Database).Create();
                        db.Ado.BeginTran();
                        try
                        {
                            GatewayDatabaseOwnership.Install(db,owner);
                            if (_standbyPrepared && _preparedConfiguration != ReadActiveConfigurationVersions(db))
                            {
                                _standbyPrepared=false;
                                throw new PlcWriteDeniedException("HA_CONFIG_CHANGED");
                            }
                            db.Ado.CommitTran();
                        }
                        catch { db.Ado.RollbackTran(); throw; }
                    });
                if (_standbyPrepared && _preparedConfiguration != ReadActiveConfigurationVersions())
                    throw new PlcWriteDeniedException("HA_CONFIGURATION_CHANGED");
                if (!_standbyPrepared) PrepareRuntimeDependencies(cancellationToken, RunStep);
                _standbyPrepared = false;
                cancellationToken.ThrowIfCancellationRequested();
                RunStep("恢复报警状态", _alarmConsumer.Start);

                RunStep("启动采集调度", () => Runtime.Start(_project));
                RunStep("初始化设备与点位内存状态", () => _runtimeStateCache.Start(Runtime, _runtimeScope.Tags));
                RunStep("启动历史库", _history.Start);
                RunStep("启动MQTT", _mqtt.Start);
                RunStep("初始化OPC-UA服务", _opcUa.Start);
                RunStep("加载规则引擎", () => ReplaceFlowRuleEngine(afterRestart: true));
                RunStep("启动规则引擎", _flowRuleEngine.Start);
                _startedTime = DateTime.Now;
                _lastReloadTime = _startedTime;
            }
        }

        public void Stop()
        {
            lock (_syncRoot)
            {
                _flowRuleEngine.Stop();
                _runtimeStateCache.Stop(markDevicesOffline: true);
                _opcUa.Stop();
                _mqtt.Stop();
                _history.Stop();
                Runtime.Stop();
                _alarmConsumer.Stop();
            }
        }

        public void Reload(ProjectConfig project)
        {
            if (project == null)
                throw new ArgumentNullException("project");

            Stopwatch reloadStopwatch = Stopwatch.StartNew();
            List<ReloadTimingStep> reloadSteps = new List<ReloadTimingStep>();
            string reloadId = Guid.NewGuid().ToString("N").Substring(0, 8);
            bool wasRunning = false;
            bool succeeded = false;
            Exception? reloadError = null;
            int deviceCount = 0;
            int enabledDeviceCount = 0;
            int groupCount = 0;
            int tagCount = 0;

            try
            {
                ProjectConfigValidationResult validation = MeasureReloadStep(reloadSteps, "NormalizeValidate", () =>
                {
                    ProjectConfigStore.Normalize(project);
                    ProjectConfigValidationResult result = ProjectConfigValidator.Validate(project);
                    if (!result.IsValid)
                        throw new InvalidOperationException("Project configuration validation failed: " + string.Join("; ", result.Errors.ToArray()));
                    return result;
                });

                deviceCount = CountProjectDevices(project);
                enabledDeviceCount = CountEnabledProjectDevices(project);
                groupCount = CountProjectGroups(project);
                tagCount = CountProjectTags(project);

                bool lockTaken = false;
                MeasureReloadStep(reloadSteps, "WaitReloadLock", () => Monitor.Enter(_syncRoot, ref lockTaken));
                try
                {
                    wasRunning = Runtime.IsRunning;
                    if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                    {
                        MeasureReloadStep(reloadSteps, "StopFlowRuleEngine", () => _flowRuleEngine.Stop());
                        MeasureReloadStep(reloadSteps, "PrepareRuntimeStateCacheReload", () => _runtimeStateCache.PrepareRuntimeReload(_project, project));
                        MeasureReloadStep(reloadSteps, "StopOpcUa", () => _opcUa.Stop());
                        MeasureReloadStep(reloadSteps, "StopRuntime", () => Runtime.Stop());
                    }

                    MeasureReloadStep(reloadSteps, "CloneProject", () =>
                    {
                        SetCurrentProject(ProjectConfigCloner.Clone(project));
                        _lastValidation = validation;
                    });
                    MeasureReloadStep(reloadSteps, "ReplaceFlowRuleEngine", () => ReplaceFlowRuleEngine());
                    MeasureReloadStep(reloadSteps, "SaveProject", () => _configurationStore.SaveProject(_project, "WebApi", "保存项目配置"));

                    if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                    {
                        MeasureReloadStep(reloadSteps, "StartRuntime", () => Runtime.Start(_project));
                        MeasureReloadStep(reloadSteps, "AttachRuntimeStateCache", () => _runtimeStateCache.AttachReloadedRuntime(Runtime, _runtimeScope.Tags));
                        MeasureReloadStep(reloadSteps, "StartOpcUa", () => _opcUa.Start());
                        MeasureReloadStep(reloadSteps, "StartFlowRuleEngine", () => _flowRuleEngine.Start());
                    }

                    MeasureReloadStep(reloadSteps, "UpdateReloadTimestamp", () => _lastReloadTime = DateTime.Now);
                    succeeded = true;
                }
                finally
                {
                    if (lockTaken)
                        Monitor.Exit(_syncRoot);
                }
            }
            catch (Exception ex)
            {
                reloadError = ex;
                throw;
            }
            finally
            {
                reloadStopwatch.Stop();
                try
                {
                    WriteReloadTimingLog(
                        reloadId,
                        succeeded,
                        wasRunning,
                        deviceCount,
                        enabledDeviceCount,
                        groupCount,
                        tagCount,
                        reloadSteps,
                        reloadStopwatch.ElapsedMilliseconds,
                        reloadError);
                }
                catch
                {
                }
            }
        }

        public async Task ReloadAsync(ProjectConfig project)
        {
            if (project == null)
                throw new ArgumentNullException("project");

            Stopwatch reloadStopwatch = Stopwatch.StartNew();
            List<ReloadTimingStep> reloadSteps = new List<ReloadTimingStep>();
            string reloadId = Guid.NewGuid().ToString("N").Substring(0, 8);
            bool wasRunning = false;
            bool succeeded = false;
            Exception? reloadError = null;
            int deviceCount = 0;
            int enabledDeviceCount = 0;
            int groupCount = 0;
            int tagCount = 0;

            try
            {
                ProjectConfigValidationResult validation = MeasureReloadStep(reloadSteps, "NormalizeValidate", () =>
                {
                    ProjectConfigStore.Normalize(project);
                    ProjectConfigValidationResult result = ProjectConfigValidator.Validate(project);
                    if (!result.IsValid)
                        throw new InvalidOperationException("Project configuration validation failed: " + string.Join("; ", result.Errors.ToArray()));
                    return result;
                });

                deviceCount = CountProjectDevices(project);
                enabledDeviceCount = CountEnabledProjectDevices(project);
                groupCount = CountProjectGroups(project);
                tagCount = CountProjectTags(project);

                await _configurationMutationSemaphore.WaitAsync();
                try
                {
                    await MeasureReloadStepAsync(reloadSteps, "SaveProjectAsync", () => _configurationStore.SaveProjectAsync(project, "WebApi", "Save project configuration"));

                    bool lockTaken = false;
                    MeasureReloadStep(reloadSteps, "WaitReloadLock", () => Monitor.Enter(_syncRoot, ref lockTaken));
                    try
                    {
                        wasRunning = Runtime.IsRunning;
                        if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                        {
                            MeasureReloadStep(reloadSteps, "StopFlowRuleEngine", () => _flowRuleEngine.Stop());
                            MeasureReloadStep(reloadSteps, "PrepareRuntimeStateCacheReload", () => _runtimeStateCache.PrepareRuntimeReload(_project, project));
                            MeasureReloadStep(reloadSteps, "StopOpcUa", () => _opcUa.Stop());
                            MeasureReloadStep(reloadSteps, "StopRuntime", () => Runtime.Stop());
                        }

                        MeasureReloadStep(reloadSteps, "CloneProject", () =>
                        {
                            SetCurrentProject(ProjectConfigCloner.Clone(project));
                            _lastValidation = validation;
                        });
                        MeasureReloadStep(reloadSteps, "ReplaceFlowRuleEngine", () => ReplaceFlowRuleEngine());

                        if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                        {
                            MeasureReloadStep(reloadSteps, "StartRuntime", () => Runtime.Start(_project));
                            MeasureReloadStep(reloadSteps, "AttachRuntimeStateCache", () => _runtimeStateCache.AttachReloadedRuntime(Runtime, _runtimeScope.Tags));
                            MeasureReloadStep(reloadSteps, "StartOpcUa", () => _opcUa.Start());
                            MeasureReloadStep(reloadSteps, "StartFlowRuleEngine", () => _flowRuleEngine.Start());
                        }

                        MeasureReloadStep(reloadSteps, "UpdateReloadTimestamp", () => _lastReloadTime = DateTime.Now);
                        succeeded = true;
                    }
                    finally
                    {
                        if (lockTaken)
                            Monitor.Exit(_syncRoot);
                    }
                }
                finally
                {
                    _configurationMutationSemaphore.Release();
                }
            }
            catch (Exception ex)
            {
                reloadError = ex;
                throw;
            }
            finally
            {
                reloadStopwatch.Stop();
                try
                {
                    WriteReloadTimingLog(
                        reloadId,
                        succeeded,
                        wasRunning,
                        deviceCount,
                        enabledDeviceCount,
                        groupCount,
                        tagCount,
                        reloadSteps,
                        reloadStopwatch.ElapsedMilliseconds,
                        reloadError);
                }
                catch
                {
                }
            }
        }

        public T MutateDeviceProject<T>(Func<ProjectConfig, T> mutation, bool rulesOnly = false)
        {
            Stopwatch waiting = Stopwatch.StartNew();
            _configurationMutationSemaphore.Wait();
            IpcLogService.WriteInfo("ConfigurationMutationGate waitMs=" + waiting.ElapsedMilliseconds);
            try { ProjectConfig project = CurrentProject; T result = mutation(project); if (rulesOnly) ApplyRuleProject(project, true); else ApplyDeviceProject(project, true); return result; }
            finally { _configurationMutationSemaphore.Release(); }
        }

        public async Task<T> MutateDeviceProjectAsync<T>(Func<ProjectConfig, T> mutation, bool rulesOnly = false)
        {
            Stopwatch waiting = Stopwatch.StartNew();
            await _configurationMutationSemaphore.WaitAsync();
            IpcLogService.WriteInfo("ConfigurationMutationGate waitMs=" + waiting.ElapsedMilliseconds);
            try { ProjectConfig project = CurrentProject; T result = mutation(project); if (rulesOnly) await ApplyRuleProjectAsync(project, true); else await ApplyDeviceProjectAsync(project, true); return result; }
            finally { _configurationMutationSemaphore.Release(); }
        }

        public void ApplyDeviceProject(ProjectConfig project) => ApplyDeviceProject(project, false);

        private void ApplyDeviceProject(ProjectConfig project, bool mutationLockHeld)
        {
            if (!mutationLockHeld) { _configurationMutationSemaphore.Wait(); try { ApplyDeviceProject(project, true); } finally { _configurationMutationSemaphore.Release(); } return; }
            if (ProjectConfigurationChange.IsSame(CurrentProject, project)) return;
            bool rebuildRules = ProjectConfigurationChange.RequiresRuleRebuild(CurrentProject, project);
            if (project == null)
                throw new ArgumentNullException("project");

            Stopwatch reloadStopwatch = Stopwatch.StartNew();
            List<ReloadTimingStep> reloadSteps = new List<ReloadTimingStep>();
            string reloadId = Guid.NewGuid().ToString("N").Substring(0, 8);
            bool wasRunning = false;
            bool succeeded = false;
            Exception? reloadError = null;
            int deviceCount = 0;
            int enabledDeviceCount = 0;
            int groupCount = 0;
            int tagCount = 0;

            try
            {
                ProjectConfig normalizedProject = ProjectConfigCloner.Clone(project);
                ProjectConfigValidationResult validation = MeasureReloadStep(reloadSteps, "NormalizeValidate", () =>
                {
                    ProjectConfigStore.Normalize(normalizedProject);
                    ProjectConfigValidationResult result = ProjectConfigValidator.Validate(normalizedProject);
                    if (!result.IsValid)
                        throw new InvalidOperationException("Project configuration validation failed: " + string.Join("; ", result.Errors.ToArray()));
                    return result;
                });

                deviceCount = CountProjectDevices(normalizedProject);
                enabledDeviceCount = CountEnabledProjectDevices(normalizedProject);
                groupCount = CountProjectGroups(normalizedProject);
                tagCount = CountProjectTags(normalizedProject);

                bool lockTaken = false;
                MeasureReloadStep(reloadSteps, "WaitReloadLock", () => Monitor.Enter(_syncRoot, ref lockTaken));
                try
                {
                    wasRunning = Runtime.IsRunning;

                    MeasureReloadStep(reloadSteps, "SaveProject", () => _configurationStore.SaveProject(normalizedProject, "WebApi", "Save project configuration"));

                    if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                    {
                        if (rebuildRules) MeasureReloadStep(reloadSteps, "StopFlowRuleEngine", () => _flowRuleEngine.Stop());
                    }

                    MeasureReloadStep(reloadSteps, "CloneProject", () =>
                    {
                        SetCurrentProject(ProjectConfigCloner.Clone(normalizedProject));
                        _lastValidation = validation;
                    });
                    if (rebuildRules) MeasureReloadStep(reloadSteps, "ReplaceFlowRuleEngine", () => ReplaceFlowRuleEngine());

                    if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                    {
                        MeasureReloadStep(reloadSteps, "ApplyRuntimeProject", () => ApplyRuntimeProject(_project));
                        MeasureReloadStep(reloadSteps, "ApplyRuntimeStateCacheProject", () => _runtimeStateCache.ApplyRuntimeProject(Runtime, _runtimeScope.Tags));
                        MeasureReloadStep(reloadSteps, "SyncOpcUa", () => _opcUa.SynchronizeAddressSpace());
                        if (rebuildRules) MeasureReloadStep(reloadSteps, "StartFlowRuleEngine", () => _flowRuleEngine.Start());
                    }

                    MeasureReloadStep(reloadSteps, "UpdateReloadTimestamp", () => _lastReloadTime = DateTime.Now);
                    succeeded = true;
                }
                finally
                {
                    if (lockTaken)
                        Monitor.Exit(_syncRoot);
                }
            }
            catch (Exception ex)
            {
                reloadError = ex;
                throw;
            }
            finally
            {
                reloadStopwatch.Stop();
                try
                {
                    WriteReloadTimingLog(
                        reloadId,
                        succeeded,
                        wasRunning,
                        deviceCount,
                        enabledDeviceCount,
                        groupCount,
                        tagCount,
                        reloadSteps,
                        reloadStopwatch.ElapsedMilliseconds,
                        reloadError);
                }
                catch
                {
                }
            }
        }

        public Task ApplyDeviceProjectAsync(ProjectConfig project) => ApplyDeviceProjectAsync(project, false);

        private async Task ApplyDeviceProjectAsync(ProjectConfig project, bool mutationLockHeld)
        {
            if (project == null)
                throw new ArgumentNullException("project");

            Stopwatch reloadStopwatch = Stopwatch.StartNew();
            List<ReloadTimingStep> reloadSteps = new List<ReloadTimingStep>();
            string reloadId = Guid.NewGuid().ToString("N").Substring(0, 8);
            bool wasRunning = false;
            bool succeeded = false;
            Exception? reloadError = null;
            int deviceCount = 0;
            int enabledDeviceCount = 0;
            int groupCount = 0;
            int tagCount = 0;

            try
            {
                ProjectConfig normalizedProject = ProjectConfigCloner.Clone(project);
                ProjectConfigValidationResult validation = MeasureReloadStep(reloadSteps, "NormalizeValidate", () =>
                {
                    ProjectConfigStore.Normalize(normalizedProject);
                    ProjectConfigValidationResult result = ProjectConfigValidator.Validate(normalizedProject);
                    if (!result.IsValid)
                        throw new InvalidOperationException("Project configuration validation failed: " + string.Join("; ", result.Errors.ToArray()));
                    return result;
                });

                deviceCount = CountProjectDevices(normalizedProject);
                enabledDeviceCount = CountEnabledProjectDevices(normalizedProject);
                groupCount = CountProjectGroups(normalizedProject);
                tagCount = CountProjectTags(normalizedProject);

                await MeasureReloadStepAsync(reloadSteps, "WaitMutationGate", async () => { if (!mutationLockHeld) await _configurationMutationSemaphore.WaitAsync(); });
                try
                {
                    if (ProjectConfigurationChange.IsSame(CurrentProject, normalizedProject)) { succeeded = true; return; }
                    bool rebuildRules = ProjectConfigurationChange.RequiresRuleRebuild(CurrentProject, normalizedProject);
                    await MeasureReloadStepAsync(reloadSteps, "SaveProjectAsync", () => _configurationStore.SaveProjectAsync(normalizedProject, "WebApi", "Save project configuration"));

                    bool lockTaken = false;
                    MeasureReloadStep(reloadSteps, "WaitReloadLock", () => Monitor.Enter(_syncRoot, ref lockTaken));
                    try
                    {
                        wasRunning = Runtime.IsRunning;

                        if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                        {
                            if (rebuildRules) MeasureReloadStep(reloadSteps, "StopFlowRuleEngine", () => _flowRuleEngine.Stop());
                        }

                        MeasureReloadStep(reloadSteps, "CloneProject", () =>
                        {
                            SetCurrentProject(ProjectConfigCloner.Clone(normalizedProject));
                            _lastValidation = validation;
                        });
                        if (rebuildRules) MeasureReloadStep(reloadSteps, "ReplaceFlowRuleEngine", () => ReplaceFlowRuleEngine());

                        if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                        {
                            MeasureReloadStep(reloadSteps, "ApplyRuntimeProject", () => ApplyRuntimeProject(_project));
                            MeasureReloadStep(reloadSteps, "ApplyRuntimeStateCacheProject", () => _runtimeStateCache.ApplyRuntimeProject(Runtime, _runtimeScope.Tags));
                            MeasureReloadStep(reloadSteps, "SyncOpcUa", () => _opcUa.SynchronizeAddressSpace());
                            if (rebuildRules) MeasureReloadStep(reloadSteps, "StartFlowRuleEngine", () => _flowRuleEngine.Start());
                        }

                        MeasureReloadStep(reloadSteps, "UpdateReloadTimestamp", () => _lastReloadTime = DateTime.Now);
                        succeeded = true;
                    }
                    finally
                    {
                        if (lockTaken)
                            Monitor.Exit(_syncRoot);
                    }
                }
                finally
                {
                    if (!mutationLockHeld) _configurationMutationSemaphore.Release();
                }
            }
            catch (Exception ex)
            {
                reloadError = ex;
                throw;
            }
            finally
            {
                reloadStopwatch.Stop();
                try
                {
                    WriteReloadTimingLog(
                        reloadId,
                        succeeded,
                        wasRunning,
                        deviceCount,
                        enabledDeviceCount,
                        groupCount,
                        tagCount,
                        reloadSteps,
                        reloadStopwatch.ElapsedMilliseconds,
                        reloadError);
                }
                catch
                {
                }
            }
        }

        internal void ApplyRuleProject(ProjectConfig project, bool mutationLockHeld = false)
        {
            ProjectConfig normalizedProject = PrepareRuleProject(project, out ProjectConfigValidationResult validation);

            if (!mutationLockHeld) _configurationMutationSemaphore.Wait();
            try
            {
                if (ProjectConfigurationChange.IsSame(CurrentProject, normalizedProject)) return;
                lock (_syncRoot)
                {
                    _configurationStore.SaveProject(normalizedProject, "WebApi", "Save rule configuration");
                    ApplyRuleEngineProject(normalizedProject, validation);
                }
            }
            finally
            {
                if (!mutationLockHeld) _configurationMutationSemaphore.Release();
            }
        }

        internal async Task ApplyRuleProjectAsync(ProjectConfig project, bool mutationLockHeld = false)
        {
            ProjectConfig normalizedProject = PrepareRuleProject(project, out ProjectConfigValidationResult validation);

            if (!mutationLockHeld) await _configurationMutationSemaphore.WaitAsync();
            try
            {
                if (ProjectConfigurationChange.IsSame(CurrentProject, normalizedProject)) return;
                await _configurationStore.SaveProjectAsync(normalizedProject, "WebApi", "Save rule configuration");
                lock (_syncRoot)
                    ApplyRuleEngineProject(normalizedProject, validation);
            }
            finally
            {
                if (!mutationLockHeld) _configurationMutationSemaphore.Release();
            }
        }

        private static ProjectConfig PrepareRuleProject(
            ProjectConfig project,
            out ProjectConfigValidationResult validation)
        {
            if (project == null)
                throw new ArgumentNullException("project");

            ProjectConfig normalizedProject = ProjectConfigCloner.Clone(project);
            ProjectConfigStore.Normalize(normalizedProject);
            validation = ProjectConfigValidator.Validate(normalizedProject);
            if (!validation.IsValid)
                throw new InvalidOperationException("Project configuration validation failed: " + string.Join("; ", validation.Errors.ToArray()));

            return normalizedProject;
        }

        private void ApplyRuleEngineProject(
            ProjectConfig project,
            ProjectConfigValidationResult validation)
        {
            bool wasRunning = Runtime.IsRunning;
            if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                _flowRuleEngine.Stop();

            SetCurrentProject(ProjectConfigCloner.Clone(project));
            _lastValidation = validation;
            ReplaceFlowRuleEngine();

            if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                _flowRuleEngine.Start();

            _lastReloadTime = DateTime.Now;
        }

        public void ReloadFromFile()
        {
            Reload(_configurationStore.LoadProject());
        }

        public void UpdateMqttOptions(MqttGatewayOptions options)
        {
            if (options == null)
                throw new ArgumentNullException("options");

            ApplyMqttOptions(options, true);
        }

        public void UpdateOpcUaOptions(OpcUaServerOptions options)
        {
            if (options == null)
                throw new ArgumentNullException("options");

            ApplyOpcUaOptions(options, true);
        }

        public async Task UpdateMqttOptionsAsync(MqttGatewayOptions options)
        {
            if (options == null)
                throw new ArgumentNullException("options");

            await ApplyMqttOptionsAsync(options, true);
        }

        public async Task UpdateOpcUaOptionsAsync(OpcUaServerOptions options)
        {
            if (options == null)
                throw new ArgumentNullException("options");

            await ApplyOpcUaOptionsAsync(options, true);
        }

        private void ApplyOpcUaOptions(OpcUaServerOptions options, bool save)
        {
            lock (_syncRoot)
            {
                _opcUaOptions = PrepareOpcUaOptionsForApply(options, _opcUaOptions);
                if (save)
                    _configurationStore.SaveOpcUa(_opcUaOptions, "WebApi", "Save OPC UA Server options");
                _opcUa.UpdateOptions(_opcUaOptions);
                _lastReloadTime = DateTime.Now;
            }
        }

        private async Task ApplyOpcUaOptionsAsync(OpcUaServerOptions options, bool save)
        {
            await _configurationMutationSemaphore.WaitAsync();
            try
            {
                OpcUaServerOptions normalized;
                lock (_syncRoot)
                    normalized = PrepareOpcUaOptionsForApply(options, _opcUaOptions);

                if (save)
                    await _configurationStore.SaveOpcUaAsync(normalized, "WebApi", "Save OPC UA Server options");

                lock (_syncRoot)
                {
                    _opcUaOptions = normalized;
                    _opcUa.UpdateOptions(_opcUaOptions);
                    _lastReloadTime = DateTime.Now;
                }
            }
            finally
            {
                _configurationMutationSemaphore.Release();
            }
        }

        private static OpcUaServerOptions PrepareOpcUaOptionsForApply(OpcUaServerOptions options, OpcUaServerOptions current)
        {
            OpcUaServerOptions normalized = OpcUaServerOptions.Normalize(options);
            OpcUaServerOptions existing = OpcUaServerOptions.Normalize(current);

            if (string.IsNullOrWhiteSpace(normalized.UserPasswordHash) &&
                string.IsNullOrWhiteSpace(normalized.UserPasswordSalt) &&
                OpcUaPasswordHasher.IsPasswordConfigured(existing))
            {
                normalized.UserPasswordHash = existing.UserPasswordHash;
                normalized.UserPasswordSalt = existing.UserPasswordSalt;
                normalized.UserPasswordAlgorithm = existing.UserPasswordAlgorithm;
            }

            normalized = OpcUaServerOptions.Normalize(normalized);
            if (normalized.UsernamePasswordEnabled && !OpcUaPasswordHasher.IsPasswordConfigured(normalized))
                throw new InvalidOperationException("OPC UA username/password login requires a configured username and password.");

            return normalized;
        }

        private void ApplyMqttOptions(MqttGatewayOptions options, bool save)
        {
            lock (_syncRoot)
            {
                bool wasRunning = Runtime.IsRunning;
                _flowRuleEngine.Stop();
                _mqtt.Stop();
                _mqtt.Dispose();
                _mqttOptions = options.Clone();
                if (save)
                    _configurationStore.SaveMqtt(_mqttOptions, "WebApi", "保存MQTT参数");
                _mqtt = CreateMqttService();
                ReplaceFlowRuleEngine();
                if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                {
                    _mqtt.Start();
                    _flowRuleEngine.Start();
                }
                _lastReloadTime = DateTime.Now;
            }
        }

        private async Task ApplyMqttOptionsAsync(MqttGatewayOptions options, bool save)
        {
            MqttGatewayOptions normalized = options.Clone();

            await _configurationMutationSemaphore.WaitAsync();
            try
            {
                if (save)
                    await _configurationStore.SaveMqttAsync(normalized, "WebApi", "Save MQTT options");

                lock (_syncRoot)
                {
                    bool wasRunning = Runtime.IsRunning;
                    _flowRuleEngine.Stop();
                    _mqtt.Stop();
                    _mqtt.Dispose();
                    _mqttOptions = normalized;
                    _mqtt = CreateMqttService();
                    ReplaceFlowRuleEngine();
                    if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                    {
                        _mqtt.Start();
                        _flowRuleEngine.Start();
                    }
                    _lastReloadTime = DateTime.Now;
                }
            }
            finally
            {
                _configurationMutationSemaphore.Release();
            }
        }

        public void UpdateHistoryOptions(LocalHistoryOptions options)
        {
            if (options == null)
                throw new ArgumentNullException("options");

            ApplyHistoryOptions(options, true);
        }

        public async Task UpdateHistoryOptionsAsync(LocalHistoryOptions options)
        {
            if (options == null)
                throw new ArgumentNullException("options");

            await ApplyHistoryOptionsAsync(options, true);
        }

        public void UpdateStorageHealthThresholds(StorageHealthThresholds thresholds)
        {
            if (thresholds == null)
                throw new ArgumentNullException("thresholds");

            lock (_syncRoot)
            {
                _storageHealthThresholds = StorageHealthEvaluator.NormalizeThresholds(thresholds);
                _configurationStore.SaveStorageHealth(_storageHealthThresholds, "WebApi", "Save storage health thresholds");
                _lastReloadTime = DateTime.Now;
            }
        }

        public async Task UpdateStorageHealthThresholdsAsync(StorageHealthThresholds thresholds)
        {
            if (thresholds == null)
                throw new ArgumentNullException("thresholds");

            StorageHealthThresholds normalized = StorageHealthEvaluator.NormalizeThresholds(thresholds);
            await _configurationMutationSemaphore.WaitAsync();
            try
            {
                await _configurationStore.SaveStorageHealthAsync(normalized, "WebApi", "Save storage health thresholds");
                lock (_syncRoot)
                {
                    _storageHealthThresholds = normalized;
                    _lastReloadTime = DateTime.Now;
                }
            }
            finally
            {
                _configurationMutationSemaphore.Release();
            }
        }

        private void ApplyHistoryOptions(LocalHistoryOptions options, bool save)
        {
            lock (_syncRoot)
            {
                bool wasRunning = Runtime.IsRunning;
                _flowRuleEngine.Stop();
                _mqtt.Stop();
                _history.Stop();
                _mqtt.Dispose();
                _history.Dispose();

                _historyOptions = NormalizeHistoryOptions(options);
                if (save)
                    _configurationStore.SaveHistory(_historyOptions, "WebApi", "Save local history options");

                _history = CreateHistoryService();
                _mqtt = CreateMqttService();
                ReplaceFlowRuleEngine();
                if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                {
                    _history.Start();
                    _mqtt.Start();
                    _flowRuleEngine.Start();
                }

                _lastReloadTime = DateTime.Now;
            }
        }

        private async Task ApplyHistoryOptionsAsync(LocalHistoryOptions options, bool save)
        {
            LocalHistoryOptions normalized = NormalizeHistoryOptions(options);

            await _configurationMutationSemaphore.WaitAsync();
            try
            {
                if (save)
                    await _configurationStore.SaveHistoryAsync(normalized, "WebApi", "Save local history options");

                lock (_syncRoot)
                {
                    bool wasRunning = Runtime.IsRunning;
                    _flowRuleEngine.Stop();
                    _mqtt.Stop();
                    _history.Stop();
                    _mqtt.Dispose();
                    _history.Dispose();

                    _historyOptions = normalized;
                    _history = CreateHistoryService();
                    _mqtt = CreateMqttService();
                    ReplaceFlowRuleEngine();
                    if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                    {
                        _history.Start();
                        _mqtt.Start();
                        _flowRuleEngine.Start();
                    }

                    _lastReloadTime = DateTime.Now;
                }
            }
            finally
            {
                _configurationMutationSemaphore.Release();
            }
        }

        public IList<GatewayConfigurationVersionInfo> GetConfigurationVersions(string configType, int maxCount)
        {
            return _configurationStore.GetVersions(configType, maxCount);
        }

        public Task<IList<GatewayConfigurationVersionInfo>> GetConfigurationVersionsAsync(string configType, int maxCount)
        {
            return _configurationStore.GetVersionsAsync(configType, maxCount);
        }

        public void RollbackConfiguration(string configType, int version)
        {
            if (string.Equals(configType, GatewayConfigurationType.Mqtt, StringComparison.OrdinalIgnoreCase))
            {
                ApplyMqttOptions(_configurationStore.RollbackMqtt(version), false);
                return;
            }

            if (string.Equals(configType, GatewayConfigurationType.OpcUa, StringComparison.OrdinalIgnoreCase))
            {
                ApplyOpcUaOptions(_configurationStore.RollbackOpcUa(version), false);
                return;
            }

            if (string.Equals(configType, GatewayConfigurationType.History, StringComparison.OrdinalIgnoreCase))
            {
                ApplyHistoryOptions(_configurationStore.RollbackHistory(version), false);
                return;
            }

            if (string.Equals(configType, GatewayConfigurationType.StorageHealth, StringComparison.OrdinalIgnoreCase))
            {
                lock (_syncRoot)
                {
                    _storageHealthThresholds = _configurationStore.RollbackStorageHealth(version);
                    _lastReloadTime = DateTime.Now;
                }

                return;
            }

            ProjectConfig project = _configurationStore.RollbackProject(version);
            lock (_syncRoot)
            {
                bool wasRunning = Runtime.IsRunning;
                if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                {
                    _flowRuleEngine.Stop();
                    _runtimeStateCache.PrepareRuntimeReload(_project, project);
                    _opcUa.Stop();
                    Runtime.Stop();
                }

                SetCurrentProject(ProjectConfigCloner.Clone(project));
                _lastValidation = ProjectConfigValidator.Validate(_project);
                ReplaceFlowRuleEngine();
                if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                {
                    Runtime.Start(_project);
                    _runtimeStateCache.AttachReloadedRuntime(Runtime, _runtimeScope.Tags);
                    _opcUa.Start();
                    _flowRuleEngine.Start();
                }
                _lastReloadTime = DateTime.Now;
            }
        }

        public async Task RollbackConfigurationAsync(string configType, int version)
        {
            if (string.Equals(configType, GatewayConfigurationType.Mqtt, StringComparison.OrdinalIgnoreCase))
            {
                await ApplyMqttOptionsAsync(await _configurationStore.RollbackMqttAsync(version), false);
                return;
            }

            if (string.Equals(configType, GatewayConfigurationType.OpcUa, StringComparison.OrdinalIgnoreCase))
            {
                await ApplyOpcUaOptionsAsync(await _configurationStore.RollbackOpcUaAsync(version), false);
                return;
            }

            if (string.Equals(configType, GatewayConfigurationType.History, StringComparison.OrdinalIgnoreCase))
            {
                await ApplyHistoryOptionsAsync(await _configurationStore.RollbackHistoryAsync(version), false);
                return;
            }

            if (string.Equals(configType, GatewayConfigurationType.StorageHealth, StringComparison.OrdinalIgnoreCase))
            {
                StorageHealthThresholds thresholds = await _configurationStore.RollbackStorageHealthAsync(version);
                await _configurationMutationSemaphore.WaitAsync();
                try
                {
                    lock (_syncRoot)
                    {
                        _storageHealthThresholds = thresholds;
                        _lastReloadTime = DateTime.Now;
                    }
                }
                finally
                {
                    _configurationMutationSemaphore.Release();
                }

                return;
            }

            ProjectConfig project = await _configurationStore.RollbackProjectAsync(version);
            await _configurationMutationSemaphore.WaitAsync();
            try
            {
                lock (_syncRoot)
                {
                    bool wasRunning = Runtime.IsRunning;
                    if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                    {
                        _flowRuleEngine.Stop();
                        _runtimeStateCache.PrepareRuntimeReload(_project, project);
                        _opcUa.Stop();
                        Runtime.Stop();
                    }

                    SetCurrentProject(ProjectConfigCloner.Clone(project));
                    _lastValidation = ProjectConfigValidator.Validate(_project);
                    ReplaceFlowRuleEngine();
                    if (wasRunning && (WriteAuthority?.CanRunBusiness ?? true))
                    {
                        Runtime.Start(_project);
                        _runtimeStateCache.AttachReloadedRuntime(Runtime, _runtimeScope.Tags);
                        _opcUa.Start();
                        _flowRuleEngine.Start();
                    }
                    _lastReloadTime = DateTime.Now;
                }
            }
            finally
            {
                _configurationMutationSemaphore.Release();
            }
        }

        public object ApplyConfigurationCommand(string source, string payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                throw new ArgumentException("配置下发内容不能为空。", "payload");

            using (JsonDocument document = JsonDocument.Parse(payload))
            {
                JsonElement root = document.RootElement;
                string action = ReadString(root, "action");
                if (string.IsNullOrWhiteSpace(action))
                    action = "replaceProject";
                string normalized = NormalizeAction(action);

                if (normalized == "replaceproject" || normalized == "applyproject" || normalized == "replaceall")
                {
                    ProjectConfig project = DeserializeConfig<ProjectConfig>(root, "project");
                    Reload(project);
                }
                else if (normalized == "upsertdevice")
                {
                    UpsertDevice(DeserializeConfig<DeviceConfig>(root, "device"));
                }
                else if (normalized == "deletedevice")
                {
                    DeleteDevice(ReadRequired(root, "deviceId", "deviceName"));
                }
                else if (normalized == "upsertgroup")
                {
                    UpsertGroup(ReadRequired(root, "deviceId", "deviceName"), DeserializeConfig<GroupConfig>(root, "group"));
                }
                else if (normalized == "deletegroup")
                {
                    DeleteGroup(ReadRequired(root, "groupId", "groupName"));
                }
                else if (normalized == "upserttag")
                {
                    UpsertTag(ReadString(root, "deviceId"), ReadString(root, "groupId"), DeserializeConfig<TagConfig>(root, "tag"));
                }
                else if (normalized == "deletetag")
                {
                    DeleteTag(ReadRequired(root, "tagId", "tagName"));
                }
                else if (normalized == "upsertrule")
                {
                    UpsertRule(DeserializeConfig<EdgeRuleConfig>(root, "rule"));
                }
                else if (normalized == "deleterule")
                {
                    DeleteRule(ReadRequired(root, "ruleId", "ruleName"));
                }
                else if (normalized == "upsertflowrule")
                {
                    UpsertFlowRule(DeserializeConfig<FlowRuleDefinition>(root, "flowRule"));
                }
                else if (normalized == "deleteflowrule")
                {
                    DeleteFlowRule(ReadRequired(root, "flowRuleId", "flowRuleName"));
                }
                else if (normalized == "updatemqtt" || normalized == "applymqtt")
                {
                    UpdateMqttOptions(DeserializeConfig<MqttGatewayOptions>(root, "mqtt"));
                }
                else if (normalized == "updateopcua" || normalized == "applyopcua" || normalized == "updateopcuaserver" || normalized == "applyopcuaserver")
                {
                    UpdateOpcUaOptions(DeserializeConfig<OpcUaServerOptions>(root, "opcUa"));
                }
                else if (normalized == "updatehistory" || normalized == "applyhistory")
                {
                    UpdateHistoryOptions(DeserializeConfig<LocalHistoryOptions>(root, "history"));
                }
                else if (normalized == "updatestoragehealth" || normalized == "applystoragehealth")
                {
                    UpdateStorageHealthThresholds(DeserializeConfig<StorageHealthThresholds>(root, "storageHealth"));
                }
                else if (normalized == "rollback" || normalized == "rollbackconfig" || normalized == "rollbackconfiguration")
                {
                    RollbackConfiguration(ReadRequired(root, "configType", "type"), ReadInt(root, "version"));
                }
                else
                {
                    throw new NotSupportedException("不支持的配置下发动作：" + action);
                }
            }

            return GetStatus();
        }

        public async Task<object> ApplyConfigurationCommandAsync(string source, string payload)
        {
            if (string.IsNullOrWhiteSpace(payload))
                throw new ArgumentException("Configuration payload cannot be empty.", "payload");

            using (JsonDocument document = JsonDocument.Parse(payload))
            {
                JsonElement root = document.RootElement;
                string action = ReadString(root, "action");
                if (string.IsNullOrWhiteSpace(action))
                    action = "replaceProject";
                string normalized = NormalizeAction(action);

                if (normalized == "replaceproject" || normalized == "applyproject" || normalized == "replaceall")
                {
                    ProjectConfig project = DeserializeConfig<ProjectConfig>(root, "project");
                    await ReloadAsync(project);
                }
                else if (normalized == "upsertdevice")
                {
                    await UpsertDeviceAsync(DeserializeConfig<DeviceConfig>(root, "device"));
                }
                else if (normalized == "deletedevice")
                {
                    await DeleteDeviceAsync(ReadRequired(root, "deviceId", "deviceName"));
                }
                else if (normalized == "upsertgroup")
                {
                    await UpsertGroupAsync(ReadRequired(root, "deviceId", "deviceName"), DeserializeConfig<GroupConfig>(root, "group"));
                }
                else if (normalized == "deletegroup")
                {
                    await DeleteGroupAsync(ReadRequired(root, "groupId", "groupName"));
                }
                else if (normalized == "upserttag")
                {
                    await UpsertTagAsync(ReadString(root, "deviceId"), ReadString(root, "groupId"), DeserializeConfig<TagConfig>(root, "tag"));
                }
                else if (normalized == "deletetag")
                {
                    await DeleteTagAsync(ReadRequired(root, "tagId", "tagName"));
                }
                else if (normalized == "upsertrule")
                {
                    await UpsertRuleAsync(DeserializeConfig<EdgeRuleConfig>(root, "rule"));
                }
                else if (normalized == "deleterule")
                {
                    await DeleteRuleAsync(ReadRequired(root, "ruleId", "ruleName"));
                }
                else if (normalized == "upsertflowrule")
                {
                    await UpsertFlowRuleAsync(DeserializeConfig<FlowRuleDefinition>(root, "flowRule"));
                }
                else if (normalized == "deleteflowrule")
                {
                    await DeleteFlowRuleAsync(ReadRequired(root, "flowRuleId", "flowRuleName"));
                }
                else if (normalized == "updatemqtt" || normalized == "applymqtt")
                {
                    await UpdateMqttOptionsAsync(DeserializeConfig<MqttGatewayOptions>(root, "mqtt"));
                }
                else if (normalized == "updateopcua" || normalized == "applyopcua" || normalized == "updateopcuaserver" || normalized == "applyopcuaserver")
                {
                    await UpdateOpcUaOptionsAsync(DeserializeConfig<OpcUaServerOptions>(root, "opcUa"));
                }
                else if (normalized == "updatehistory" || normalized == "applyhistory")
                {
                    await UpdateHistoryOptionsAsync(DeserializeConfig<LocalHistoryOptions>(root, "history"));
                }
                else if (normalized == "updatestoragehealth" || normalized == "applystoragehealth")
                {
                    await UpdateStorageHealthThresholdsAsync(DeserializeConfig<StorageHealthThresholds>(root, "storageHealth"));
                }
                else if (normalized == "rollback" || normalized == "rollbackconfig" || normalized == "rollbackconfiguration")
                {
                    await RollbackConfigurationAsync(ReadRequired(root, "configType", "type"), ReadInt(root, "version"));
                }
                else
                {
                    throw new NotSupportedException("Unsupported configuration action: " + action);
                }
            }

            return GetStatus();
        }

        private void SetCurrentProject(ProjectConfig project)
        {
            _project = project;
            var scope = new ProjectRuntimeScope(project);
            Volatile.Write(ref _runtimeScope, scope);
            _alarmConsumer.SetConfiguredTags(scope.AlarmTags);
        }

        private sealed class ProjectRuntimeScope
        {
            public string Revision { get; } = Guid.NewGuid().ToString("N");
            public HashSet<string> Devices { get; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> Tags { get; } = new(StringComparer.OrdinalIgnoreCase);
            public HashSet<string> AlarmTags { get; } = new(StringComparer.OrdinalIgnoreCase);
            public int DeviceCount { get; }
            public int EnabledDeviceCount { get; }
            public int GroupCount { get; }
            public int TagCount { get; }

            public ProjectRuntimeScope(ProjectConfig project)
            {
                BuildActiveRuntimeScope(project, Devices, Tags, AlarmTags);
                DeviceCount = CountProjectDevices(project);
                EnabledDeviceCount = CountEnabledProjectDevices(project);
                GroupCount = CountProjectGroups(project);
                TagCount = CountProjectTags(project);
            }
        }

        public bool ContainsRuntimeTag(string channelId, string deviceId, string groupId, string tagId) =>
            Volatile.Read(ref _runtimeScope).Tags.Contains(TagPath.BuildIdentity(channelId, deviceId, groupId, tagId));

        public GatewayRuntimeStatus GetStatus() => ReadStatus(summaryOnly: false, useLiveValues: false);

        public GatewayRuntimeStatus GetRuntimeStreamSnapshot() => ReadStatus(summaryOnly: false, useLiveValues: true);

        public GatewayRuntimeStatus GetStatusSummary() => ReadStatus(summaryOnly: true, useLiveValues: false);

        private GatewayRuntimeStatus ReadStatus(bool summaryOnly, bool useLiveValues)
        {
            GatewayRuntimeStatus status;
            ProjectRuntimeScope scope;
            lock (_syncRoot)
            {
                scope = _runtimeScope;
                status = new GatewayRuntimeStatus
                {
                    IsRunning = Runtime.IsRunning,
                    ProjectId = _project.ProjectId,
                    ProjectName = _project.Name,
                    ProjectRevision = scope.Revision,
                    DeviceCount = scope.DeviceCount,
                    EnabledDeviceCount = scope.EnabledDeviceCount,
                    GroupCount = scope.GroupCount,
                    TagCount = scope.TagCount,
                    ConfigurationStore = "SqlSugar:" + _runtimeOptions.Database.Provider + ":" + _runtimeOptions.Database.Database,
                    StartedTime = _startedTime,
                    LastReloadTime = _lastReloadTime,
                    ConfigValidation = _lastValidation,
                    Mqtt = _mqtt.GetStatus(),
                    OpcUa = _opcUa.GetStatus(),
                    History = _history.GetStats(),
                    FlowRuleEngine = _flowRuleEngine.GetStatus(),
                    Scheduler = Runtime.GetSchedulerStatus()
                };
                if (summaryOnly)
                    _runtimeStateCache.FillStatusSummary(status, scope.Devices, scope.Tags);
                else if (useLiveValues && status.IsRunning)
                {
                    // The state cache samples periodically. A reconnect needs the values and
                    // diagnostic flags that were already current at the subscription watermark.
                    status.Devices = Runtime.GetDeviceStatuses();
                    status.Tags = Runtime.GetSnapshots();
                    status.RecentErrors = Runtime.GetRecentErrors(100);
                }
                else
                {
                    var state = _runtimeStateCache.GetSnapshot();
                    status.Devices = state.Devices;
                    status.Tags = state.Tags;
                    status.RecentErrors = state.RecentErrors;
                }
            }

            status.System = _systemResources.Capture();
            if (!summaryOnly)
            {
                status.Devices = FilterRuntimeDevices(status.Devices, scope.Devices);
                status.Tags = FilterRuntimeTags(status.Tags, scope.Tags);
                status.RecentErrors = FilterRuntimeErrors(status.RecentErrors, scope.Devices, status.Devices, status.Tags);
                FillRuntimeCounts(status, status.Tags, status.Devices);
            }
            return status;
        }

        public MqttGatewayStatus GetMqttStatus()
        {
            lock (_syncRoot)
                return _mqtt.GetStatus();
        }

        public OpcUaServerStatus GetOpcUaStatus()
        {
            lock (_syncRoot)
                return _opcUa.GetStatus();
        }

        public LocalHistoryStats GetHistoryStats()
        {
            lock (_syncRoot)
                return _history.GetStats();
        }

        public HistoryValueIndex HistoryValueQueries => Volatile.Read(ref _history).ValueQueries;
        private LocalHistoryService CreateHistoryService() =>
            new(Runtime, _historyOptions, _runtimeOptions.Resilience.History, WriteAuthority as IGatewayDatabaseOwner);

        public void Dispose()
        {
            if (_disposed)
                return;

            _disposed = true;
            _runtimeStateCache.Dispose();
            _flowRuleEngine.Dispose();
            _opcUa.Dispose();
            _mqtt.Dispose();
            _history.Dispose();
            Runtime.Dispose();
            _alarmConsumer.Dispose();
            _configurationMutationSemaphore.Dispose();
        }

        private ProjectConfig LoadProject()
        {
            if (_runtimeOptions.AutoCreateDefaultProject)
                return _configurationStore.LoadOrCreateProject(CreateDefaultProject);
            return _configurationStore.LoadProject();
        }

        private MqttGatewayService CreateMqttService()
        {
            return new MqttGatewayService(Runtime, _mqttOptions, _history, QueueRemoteConfiguration, _runtimeOptions.Resilience.Mqtt, AlarmJournal, () => WriteAuthority?.CanRunBusiness ?? true);
        }

        private OpcUaServerService CreateOpcUaService()
        {
            return new OpcUaServerService(Runtime, () => CurrentProject, _opcUaOptions);
        }

        private IFlowRuleEngineService CreateFlowRuleEngine()
        {
            return _flowRuleEngineFactory.Create(Runtime, _project, QueueRuleEventPublish, _mqttOptions, _runtimeOptions.Resilience.RuleEngine, _modelInference, RecordRuleAlarm);
        }

        private void ApplyRuntimeProject(ProjectConfig project)
        {
            RuntimeEngine? runtimeEngine = Runtime as RuntimeEngine;
            if (runtimeEngine != null)
            {
                runtimeEngine.ApplyProject(project);
                return;
            }

            Runtime.Stop();
            Runtime.Start(project);
        }

        private void ReplaceFlowRuleEngine() => ReplaceFlowRuleEngine(afterRestart: false);

        private void ReplaceFlowRuleEngine(bool afterRestart)
        {
            IFlowRuleEngineService oldFlowRuleEngine = _flowRuleEngine;
            FlowRuleEngineRuntimeState runtimeState;
            try
            {
                runtimeState = oldFlowRuleEngine.CaptureRuntimeState();
            }
            catch (Exception ex)
            {
                runtimeState = new FlowRuleEngineRuntimeState();
                IpcLogService.WriteError("Flow rule runtime state capture failed.", ex);
            }

            _flowRuleEngine = CreateFlowRuleEngine();
            try
            {
                _flowRuleEngine.RestoreRuntimeState(runtimeState);
                _flowRuleEngine.RestoreOpenAlarms(AlarmJournal.ReadOpenRuleAlarms(), afterRestart);
            }
            catch (Exception ex)
            {
                IpcLogService.WriteError("Flow rule runtime state restore failed.", ex);
            }
            oldFlowRuleEngine.Dispose();
        }

        private bool QueueRuleEventPublish(string topic, string payload, int qos)
        {
            if (WriteAuthority?.IsCluster == true)
            {
                if (!WriteAuthority.CanRunBusiness || string.IsNullOrWhiteSpace(topic)) return false;
                // A rule may intentionally publish several actions for one event. Each delivery has
                // its own ID, which stays in the stored bytes across retries and owner changes.
                var document = JsonNode.Parse(payload)?.AsObject() ?? throw new JsonException("Invalid rule event.");
                string deliveryId = Guid.NewGuid().ToString("N");
                document["messageId"] = deliveryId;
                AlarmJournal.EnqueueRule(new GatewayAlarmRecord
                {
                    EventId = deliveryId, DeliveryOnly = true, Topic = topic.Trim('/'), Qos = Math.Max(1, qos),
                    RuleId = document["ruleId"]?.GetValue<string>() ?? "",
                    DeviceId = document["deviceId"]?.GetValue<string>() ?? "",
                    TagId = document["tagId"]?.GetValue<string>() ?? "",
                    Payload = document.ToJsonString()
                }, publish: true);
                return true;
            }
            MqttGatewayService mqtt = _mqtt;
            return mqtt != null && mqtt.QueueCustomPublish(topic, payload, qos);
        }

        private void RecordRuleAlarm(GatewayAlarmRecord alarm, bool publish)
        {
            MqttGatewayOptions options = Volatile.Read(ref _mqttOptions);
            bool deliver = publish && options.Enabled && options.PublishEnabled;
            if (!alarm.DeliveryOnly || deliver) AlarmJournal.EnqueueRule(alarm, deliver);
        }

        private static LocalHistoryOptions NormalizeHistoryOptions(LocalHistoryOptions options)
        {
            LocalHistoryOptions normalized = options == null ? new LocalHistoryOptions() : options.Clone();
            normalized.Directory = string.IsNullOrWhiteSpace(normalized.Directory) ? "Data/History" : normalized.Directory.Trim();
            normalized.RetentionDays = LocalHistoryOptions.ClampRetentionDays(normalized.RetentionDays);
            normalized.MaxViewRecords = LocalHistoryOptions.ClampMaxViewRecords(normalized.MaxViewRecords);
            normalized.DataProcessing = EdgeDataProcessingOptions.Normalize(normalized.DataProcessing);
            normalized.Storage = LocalHistoryStorageOptions.Normalize(normalized.Storage, normalized.RetentionDays);
            return normalized;
        }

        private void QueueRemoteConfiguration(string topic, string payload)
        {
            long? epoch = WriteAuthority?.Epoch;
            ThreadPool.QueueUserWorkItem(delegate
            {
                try
                {
                    if (WriteAuthority is { IsCluster: true } ha && (!ha.CanRunBusiness || epoch != ha.Epoch)) return;
                    ApplyConfigurationCommand("MQTT:" + (topic ?? string.Empty), payload);
                }
                catch (Exception ex)
                {
                    IpcLogService.WriteError("MQTT remote configuration failed.", ex);
                }
            });
        }

        private void UpsertDevice(DeviceConfig input)
        {
            if (input == null)
                throw new ArgumentNullException("input");
            ProjectConfig project = CurrentProject;
            DeviceConfig? existing = FindDevice(project, input.Id, input.Name);
            if (existing == null)
            {
                if (string.IsNullOrWhiteSpace(input.Id))
                    input.Id = Guid.NewGuid().ToString("N");
                project.Devices.Add(input);
            }
            else
            {
                existing.Name = input.Name;
                existing.Enabled = input.Enabled;
                existing.Protocol = input.Protocol;
                existing.Connection = input.Connection;
                existing.DefaultScanRateMs = input.DefaultScanRateMs;
                existing.Tags = input.Tags ?? existing.Tags;
                existing.Groups = input.Groups ?? existing.Groups;
            }
            ApplyDeviceProject(project);
        }

        private void DeleteDevice(string idOrName)
        {
            ProjectConfig project = CurrentProject;
            DeviceConfig? existing = FindDevice(project, idOrName, idOrName);
            if (existing == null)
                throw new InvalidOperationException("设备不存在：" + idOrName);
            project.Devices.Remove(existing);
            ApplyDeviceProject(project);
        }

        private void UpsertGroup(string deviceIdOrName, GroupConfig input)
        {
            ProjectConfig project = CurrentProject;
            DeviceConfig? device = FindDevice(project, deviceIdOrName, deviceIdOrName);
            if (device == null)
                throw new InvalidOperationException("设备不存在：" + deviceIdOrName);
            GroupConfig? existing = FindGroup(project, input.Id, input.Name);
            if (existing == null)
            {
                if (string.IsNullOrWhiteSpace(input.Id))
                    input.Id = Guid.NewGuid().ToString("N");
                input.DeviceId = device.Id;
                device.Groups.Add(input);
            }
            else
            {
                existing.Name = input.Name;
                existing.Enabled = input.Enabled;
                existing.ScanRateMs = input.ScanRateMs;
                existing.Tags = input.Tags ?? existing.Tags;
            }
            ApplyDeviceProject(project);
        }

        private void DeleteGroup(string idOrName)
        {
            ProjectConfig project = CurrentProject;
            for (int d = 0; d < project.Devices.Count; d++)
            {
                GroupConfig? group = FindGroup(project.Devices[d], idOrName, idOrName);
                if (group != null)
                {
                    project.Devices[d].Groups.Remove(group);
                    ApplyDeviceProject(project);
                    return;
                }
            }
            throw new InvalidOperationException("分组不存在：" + idOrName);
        }

        private void UpsertTag(string deviceIdOrName, string groupIdOrName, TagConfig input)
        {
            ProjectConfig project = CurrentProject;
            DeviceConfig? device = string.IsNullOrWhiteSpace(deviceIdOrName) ? FindDeviceByTag(project, input.Id, input.Name) : FindDevice(project, deviceIdOrName, deviceIdOrName);
            if (device == null)
                throw new InvalidOperationException("标签所属设备不存在。");

            GroupConfig? group = string.IsNullOrWhiteSpace(groupIdOrName) ? null : FindGroup(device, groupIdOrName, groupIdOrName);
            TagConfig? existing = FindTag(project, input.Id, input.Name);
            if (existing == null)
            {
                if (string.IsNullOrWhiteSpace(input.Id))
                    input.Id = Guid.NewGuid().ToString("N");
                input.DeviceId = device.Id;
                input.GroupId = group == null ? string.Empty : group.Id;
                if (group == null)
                    device.Tags.Add(input);
                else
                    group.Tags.Add(input);
            }
            else
            {
                ApplyTag(existing, input);
            }
            ApplyDeviceProject(project);
        }

        private void DeleteTag(string idOrName)
        {
            ProjectConfig project = CurrentProject;
            for (int d = 0; d < project.Devices.Count; d++)
            {
                TagConfig? tag = FindTag(project.Devices[d].Tags, idOrName, idOrName);
                if (tag != null)
                {
                    project.Devices[d].Tags.Remove(tag);
                    ApplyDeviceProject(project);
                    return;
                }
                for (int g = 0; g < project.Devices[d].Groups.Count; g++)
                {
                    tag = FindTag(project.Devices[d].Groups[g].Tags, idOrName, idOrName);
                    if (tag != null)
                    {
                        project.Devices[d].Groups[g].Tags.Remove(tag);
                        ApplyDeviceProject(project);
                        return;
                    }
                }
            }
            throw new InvalidOperationException("标签不存在：" + idOrName);
        }

        private void UpsertRule(EdgeRuleConfig input)
        {
            ProjectConfig project = CurrentProject;
            EdgeRuleConfig? existing = FindRule(project, input.Id, input.Name);
            if (existing == null)
            {
                if (string.IsNullOrWhiteSpace(input.Id))
                    input.Id = Guid.NewGuid().ToString("N");
                project.Rules.Add(input);
            }
            else
            {
                int index = project.Rules.IndexOf(existing);
                input.Id = existing.Id;
                project.Rules[index] = input;
            }
            ApplyRuleProject(project);
        }

        private void DeleteRule(string idOrName)
        {
            ProjectConfig project = CurrentProject;
            EdgeRuleConfig? existing = FindRule(project, idOrName, idOrName);
            if (existing == null)
                throw new InvalidOperationException("规则不存在：" + idOrName);
            project.Rules.Remove(existing);
            ApplyRuleProject(project);
        }

        private void UpsertFlowRule(FlowRuleDefinition input)
        {
            if (input == null)
                throw new ArgumentNullException("input");

            ProjectConfig project = CurrentProject;
            if (project.FlowRules == null)
                project.FlowRules = new List<FlowRuleDefinition>();

            FlowRuleDefinition? existing = FindFlowRule(project, input.Id, input.Name);
            string previousCompiledRuleId = existing == null ? string.Empty : existing.CompiledRuleId;
            if (existing == null)
            {
                if (string.IsNullOrWhiteSpace(input.Id))
                    input.Id = Guid.NewGuid().ToString("N");
                input.CreatedTime = input.CreatedTime == DateTime.MinValue ? DateTime.Now : input.CreatedTime;
                input.UpdatedTime = DateTime.Now;
                project.FlowRules.Add(input);
            }
            else
            {
                int index = project.FlowRules.IndexOf(existing);
                input.Id = existing.Id;
                input.CreatedTime = existing.CreatedTime == DateTime.MinValue ? DateTime.Now : existing.CreatedTime;
                input.UpdatedTime = DateTime.Now;
                project.FlowRules[index] = input;
            }

            FlowRuleCompiler.SyncCompiledRule(project, input, previousCompiledRuleId);
            ApplyRuleProject(project);
        }

        private void DeleteFlowRule(string idOrName)
        {
            ProjectConfig project = CurrentProject;
            FlowRuleDefinition? existing = FindFlowRule(project, idOrName, idOrName);
            if (existing == null)
                throw new InvalidOperationException("Flow rule was not found: " + idOrName);

            FlowRuleCompiler.RemoveCompiledRule(project, existing);
            project.FlowRules.Remove(existing);
            ApplyRuleProject(project);
        }

        private async Task UpsertDeviceAsync(DeviceConfig input)
        {
            if (input == null)
                throw new ArgumentNullException("input");
            ProjectConfig project = CurrentProject;
            DeviceConfig? existing = FindDevice(project, input.Id, input.Name);
            if (existing == null)
            {
                if (string.IsNullOrWhiteSpace(input.Id))
                    input.Id = Guid.NewGuid().ToString("N");
                project.Devices.Add(input);
            }
            else
            {
                existing.Name = input.Name;
                existing.Enabled = input.Enabled;
                existing.Protocol = input.Protocol;
                existing.Connection = input.Connection;
                existing.DefaultScanRateMs = input.DefaultScanRateMs;
                existing.Tags = input.Tags ?? existing.Tags;
                existing.Groups = input.Groups ?? existing.Groups;
            }
            await ApplyDeviceProjectAsync(project);
        }

        private async Task DeleteDeviceAsync(string idOrName)
        {
            ProjectConfig project = CurrentProject;
            DeviceConfig? existing = FindDevice(project, idOrName, idOrName);
            if (existing == null)
                throw new InvalidOperationException("Device was not found: " + idOrName);
            project.Devices.Remove(existing);
            await ApplyDeviceProjectAsync(project);
        }

        private async Task UpsertGroupAsync(string deviceIdOrName, GroupConfig input)
        {
            ProjectConfig project = CurrentProject;
            DeviceConfig? device = FindDevice(project, deviceIdOrName, deviceIdOrName);
            if (device == null)
                throw new InvalidOperationException("Device was not found: " + deviceIdOrName);
            GroupConfig? existing = FindGroup(project, input.Id, input.Name);
            if (existing == null)
            {
                if (string.IsNullOrWhiteSpace(input.Id))
                    input.Id = Guid.NewGuid().ToString("N");
                input.DeviceId = device.Id;
                device.Groups.Add(input);
            }
            else
            {
                existing.Name = input.Name;
                existing.Enabled = input.Enabled;
                existing.ScanRateMs = input.ScanRateMs;
                existing.Tags = input.Tags ?? existing.Tags;
            }
            await ApplyDeviceProjectAsync(project);
        }

        private async Task DeleteGroupAsync(string idOrName)
        {
            ProjectConfig project = CurrentProject;
            for (int d = 0; d < project.Devices.Count; d++)
            {
                GroupConfig? group = FindGroup(project.Devices[d], idOrName, idOrName);
                if (group != null)
                {
                    project.Devices[d].Groups.Remove(group);
                    await ApplyDeviceProjectAsync(project);
                    return;
                }
            }
            throw new InvalidOperationException("Group was not found: " + idOrName);
        }

        private async Task UpsertTagAsync(string deviceIdOrName, string groupIdOrName, TagConfig input)
        {
            ProjectConfig project = CurrentProject;
            DeviceConfig? device = string.IsNullOrWhiteSpace(deviceIdOrName) ? FindDeviceByTag(project, input.Id, input.Name) : FindDevice(project, deviceIdOrName, deviceIdOrName);
            if (device == null)
                throw new InvalidOperationException("Tag parent device was not found.");

            GroupConfig? group = string.IsNullOrWhiteSpace(groupIdOrName) ? null : FindGroup(device, groupIdOrName, groupIdOrName);
            TagConfig? existing = FindTag(project, input.Id, input.Name);
            if (existing == null)
            {
                if (string.IsNullOrWhiteSpace(input.Id))
                    input.Id = Guid.NewGuid().ToString("N");
                input.DeviceId = device.Id;
                input.GroupId = group == null ? string.Empty : group.Id;
                if (group == null)
                    device.Tags.Add(input);
                else
                    group.Tags.Add(input);
            }
            else
            {
                ApplyTag(existing, input);
            }
            await ApplyDeviceProjectAsync(project);
        }

        private async Task DeleteTagAsync(string idOrName)
        {
            ProjectConfig project = CurrentProject;
            for (int d = 0; d < project.Devices.Count; d++)
            {
                TagConfig? tag = FindTag(project.Devices[d].Tags, idOrName, idOrName);
                if (tag != null)
                {
                    project.Devices[d].Tags.Remove(tag);
                    await ApplyDeviceProjectAsync(project);
                    return;
                }
                for (int g = 0; g < project.Devices[d].Groups.Count; g++)
                {
                    tag = FindTag(project.Devices[d].Groups[g].Tags, idOrName, idOrName);
                    if (tag != null)
                    {
                        project.Devices[d].Groups[g].Tags.Remove(tag);
                        await ApplyDeviceProjectAsync(project);
                        return;
                    }
                }
            }
            throw new InvalidOperationException("Tag was not found: " + idOrName);
        }

        private async Task UpsertRuleAsync(EdgeRuleConfig input)
        {
            ProjectConfig project = CurrentProject;
            EdgeRuleConfig? existing = FindRule(project, input.Id, input.Name);
            if (existing == null)
            {
                if (string.IsNullOrWhiteSpace(input.Id))
                    input.Id = Guid.NewGuid().ToString("N");
                project.Rules.Add(input);
            }
            else
            {
                int index = project.Rules.IndexOf(existing);
                input.Id = existing.Id;
                project.Rules[index] = input;
            }
            await ApplyRuleProjectAsync(project);
        }

        private async Task DeleteRuleAsync(string idOrName)
        {
            ProjectConfig project = CurrentProject;
            EdgeRuleConfig? existing = FindRule(project, idOrName, idOrName);
            if (existing == null)
                throw new InvalidOperationException("Rule was not found: " + idOrName);
            project.Rules.Remove(existing);
            await ApplyRuleProjectAsync(project);
        }

        private async Task UpsertFlowRuleAsync(FlowRuleDefinition input)
        {
            if (input == null)
                throw new ArgumentNullException("input");

            ProjectConfig project = CurrentProject;
            if (project.FlowRules == null)
                project.FlowRules = new List<FlowRuleDefinition>();

            FlowRuleDefinition? existing = FindFlowRule(project, input.Id, input.Name);
            string previousCompiledRuleId = existing == null ? string.Empty : existing.CompiledRuleId;
            if (existing == null)
            {
                if (string.IsNullOrWhiteSpace(input.Id))
                    input.Id = Guid.NewGuid().ToString("N");
                input.CreatedTime = input.CreatedTime == DateTime.MinValue ? DateTime.Now : input.CreatedTime;
                input.UpdatedTime = DateTime.Now;
                project.FlowRules.Add(input);
            }
            else
            {
                int index = project.FlowRules.IndexOf(existing);
                input.Id = existing.Id;
                input.CreatedTime = existing.CreatedTime == DateTime.MinValue ? DateTime.Now : existing.CreatedTime;
                input.UpdatedTime = DateTime.Now;
                project.FlowRules[index] = input;
            }

            FlowRuleCompiler.SyncCompiledRule(project, input, previousCompiledRuleId);
            await ApplyRuleProjectAsync(project);
        }

        private async Task DeleteFlowRuleAsync(string idOrName)
        {
            ProjectConfig project = CurrentProject;
            FlowRuleDefinition? existing = FindFlowRule(project, idOrName, idOrName);
            if (existing == null)
                throw new InvalidOperationException("Flow rule was not found: " + idOrName);

            FlowRuleCompiler.RemoveCompiledRule(project, existing);
            project.FlowRules.Remove(existing);
            await ApplyRuleProjectAsync(project);
        }

        private static ProjectConfig CreateDefaultProject()
        {
            DeviceConfig device = new DeviceConfig
            {
                Name = "虚拟PLC",
                Protocol = PlcProtocol.VirtualPlc,
                DefaultScanRateMs = 1000,
                Connection = new PlcConnectionOptions
                {
                    Protocol = PlcProtocol.VirtualPlc,
                    Host = "default",
                    TimeoutMilliseconds = 3000
                }
            };

            device.Tags.Add(new TagConfig
            {
                DeviceId = device.Id,
                Name = "tag",
                Address = "D100",
                DataType = PlcDataType.Int16,
                MqttPublishEnabled = true,
                PointCode = "virtual.tag",
                Source = "VirtualPlc"
            });

            ProjectConfig project = new ProjectConfig
            {
                Name = "IPC Gateway"
            };
            project.Devices.Add(device);
            return project;
        }

        private static DeviceConfig? FindDevice(ProjectConfig? project, string? id, string? name)
        {
            if (project == null || project.Devices == null)
                return null;
            for (int i = 0; i < project.Devices.Count; i++)
            {
                DeviceConfig device = project.Devices[i];
                if (device == null)
                    continue;
                if ((!string.IsNullOrWhiteSpace(id) && string.Equals(device.Id, id, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(name) && string.Equals(device.Name, name, StringComparison.OrdinalIgnoreCase)))
                    return device;
            }
            return null;
        }

        private static DeviceConfig? FindDeviceByTag(ProjectConfig? project, string? tagId, string? tagName)
        {
            if (project == null || project.Devices == null)
                return null;
            for (int i = 0; i < project.Devices.Count; i++)
            {
                if (FindTag(project.Devices[i].Tags, tagId, tagName) != null)
                    return project.Devices[i];
                for (int g = 0; g < project.Devices[i].Groups.Count; g++)
                {
                    if (FindTag(project.Devices[i].Groups[g].Tags, tagId, tagName) != null)
                        return project.Devices[i];
                }
            }
            return null;
        }

        private static GroupConfig? FindGroup(ProjectConfig? project, string? id, string? name)
        {
            if (project == null || project.Devices == null)
                return null;
            for (int i = 0; i < project.Devices.Count; i++)
            {
                GroupConfig? group = FindGroup(project.Devices[i], id, name);
                if (group != null)
                    return group;
            }
            return null;
        }

        private static GroupConfig? FindGroup(DeviceConfig? device, string? id, string? name)
        {
            if (device == null || device.Groups == null)
                return null;
            for (int i = 0; i < device.Groups.Count; i++)
            {
                GroupConfig group = device.Groups[i];
                if (group == null)
                    continue;
                if ((!string.IsNullOrWhiteSpace(id) && string.Equals(group.Id, id, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(name) && string.Equals(group.Name, name, StringComparison.OrdinalIgnoreCase)))
                    return group;
            }
            return null;
        }

        private static TagConfig? FindTag(ProjectConfig? project, string? id, string? name)
        {
            if (project == null || project.Devices == null)
                return null;
            for (int i = 0; i < project.Devices.Count; i++)
            {
                TagConfig? tag = FindTag(project.Devices[i].Tags, id, name);
                if (tag != null)
                    return tag;
                for (int g = 0; g < project.Devices[i].Groups.Count; g++)
                {
                    tag = FindTag(project.Devices[i].Groups[g].Tags, id, name);
                    if (tag != null)
                        return tag;
                }
            }
            return null;
        }

        private static TagConfig? FindTag(IList<TagConfig>? tags, string? id, string? name)
        {
            if (tags == null)
                return null;
            for (int i = 0; i < tags.Count; i++)
            {
                TagConfig tag = tags[i];
                if (tag == null)
                    continue;
                if ((!string.IsNullOrWhiteSpace(id) && string.Equals(tag.Id, id, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(name) && string.Equals(tag.Name, name, StringComparison.OrdinalIgnoreCase)))
                    return tag;
            }
            return null;
        }

        private static EdgeRuleConfig? FindRule(ProjectConfig? project, string? id, string? name)
        {
            if (project == null || project.Rules == null)
                return null;
            for (int i = 0; i < project.Rules.Count; i++)
            {
                EdgeRuleConfig rule = project.Rules[i];
                if (rule == null)
                    continue;
                if ((!string.IsNullOrWhiteSpace(id) && string.Equals(rule.Id, id, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(name) && string.Equals(rule.Name, name, StringComparison.OrdinalIgnoreCase)))
                    return rule;
            }
            return null;
        }

        private static FlowRuleDefinition? FindFlowRule(ProjectConfig? project, string? id, string? name)
        {
            if (project == null || project.FlowRules == null)
                return null;

            for (int i = 0; i < project.FlowRules.Count; i++)
            {
                FlowRuleDefinition rule = project.FlowRules[i];
                if (rule == null)
                    continue;
                if ((!string.IsNullOrWhiteSpace(id) && string.Equals(rule.Id, id, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(name) && string.Equals(rule.Name, name, StringComparison.OrdinalIgnoreCase)))
                    return rule;
            }

            return null;
        }

        private static void ApplyTag(TagConfig target, TagConfig input)
        {
            string deviceId = target.DeviceId;
            string groupId = target.GroupId;
            target.Name = input.Name;
            target.Address = input.Address;
            target.MeterAddress = input.MeterAddress;
            target.MeterDataIdentifier = input.MeterDataIdentifier;
            target.MeterType = input.MeterType;
            target.DataType = input.DataType;
            target.ElementCount = input.ElementCount;
            target.ElementOffset = input.ElementOffset;
            target.Enabled = input.Enabled;
            target.MqttPublishEnabled = input.MqttPublishEnabled;
            target.AccessMode = input.AccessMode;
            target.ScanRateMs = input.ScanRateMs;
            target.Unit = input.Unit;
            target.PointCode = input.PointCode;
            target.AssetPath = input.AssetPath;
            target.BusinessType = input.BusinessType;
            target.Source = input.Source;
            target.Precision = input.Precision;
            target.Scaling = input.Scaling;
            target.Cleaning = input.Cleaning;
            target.Alarm = input.Alarm;
            target.Description = input.Description;
            target.DeviceId = deviceId;
            target.GroupId = groupId;
        }

        private static T DeserializeConfig<T>(JsonElement root, string propertyName)
        {
            JsonElement element;
            if (root.TryGetProperty(propertyName, out element))
            {
                T? result = JsonSerializer.Deserialize<T>(element.GetRawText(), CreateJsonOptions());
                if (result == null)
                    throw new ArgumentException(propertyName + " configuration cannot be empty.");
                return result;
            }

            T? fallback = JsonSerializer.Deserialize<T>(root.GetRawText(), CreateJsonOptions());
            if (fallback == null)
                throw new ArgumentException(propertyName + " configuration cannot be empty.");
            return fallback;
        }

        private static JsonSerializerOptions CreateJsonOptions()
        {
            JsonSerializerOptions options = new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            };
            options.Converters.Add(new System.Text.Json.Serialization.JsonStringEnumConverter());
            return options;
        }

        private static string ReadString(JsonElement root, string name)
        {
            JsonElement value;
            if (root.TryGetProperty(name, out value))
                return value.ValueKind == JsonValueKind.String ? value.GetString() ?? string.Empty : value.ToString();
            return string.Empty;
        }

        private static string ReadRequired(JsonElement root, string firstName, string secondName)
        {
            string value = ReadString(root, firstName);
            if (string.IsNullOrWhiteSpace(value))
                value = ReadString(root, secondName);
            if (string.IsNullOrWhiteSpace(value))
                throw new ArgumentException(firstName + "不能为空。");
            return value;
        }

        private static int ReadInt(JsonElement root, string name)
        {
            JsonElement value;
            if (root.TryGetProperty(name, out value) && value.TryGetInt32(out int result))
                return result;
            throw new ArgumentException(name + "必须是整数。");
        }

        private static string NormalizeAction(string action)
        {
            return (action ?? string.Empty).Replace("-", string.Empty).Replace("_", string.Empty).Trim().ToLowerInvariant();
        }

        private static void BuildActiveRuntimeScope(
            ProjectConfig? project,
            HashSet<string> deviceKeys,
            HashSet<string> tagKeys, HashSet<string> alarmTags)
        {
            if (project == null || project.Devices == null)
                return;

            for (int d = 0; d < project.Devices.Count; d++)
            {
                DeviceConfig device = project.Devices[d];
                if (device == null)
                    continue;

                AddIfNotEmpty(deviceKeys, BuildDeviceIdentity(device.ChannelId, device.Id));
                AddActiveTagScope(device, null, device.Tags, tagKeys, alarmTags);

                if (device.Groups == null)
                    continue;

                for (int g = 0; g < device.Groups.Count; g++)
                    AddActiveTagScope(device, device.Groups[g], device.Groups[g]?.Tags, tagKeys, alarmTags);
            }
        }

        private static void AddActiveTagScope(
            DeviceConfig device,
            GroupConfig? group,
            IList<TagConfig>? tags,
            HashSet<string> tagKeys, HashSet<string> alarmTags)
        {
            if (device == null || tags == null)
                return;

            for (int i = 0; i < tags.Count; i++)
            {
                TagConfig tag = tags[i];
                if (tag == null)
                    continue;

                string key = TagPath.BuildIdentity(
                    device.ChannelId,
                    device.Id,
                    group == null ? string.Empty : group.Id,
                    tag.Id);
                AddIfNotEmpty(tagKeys, key);
                if (tag.Alarm?.Enabled == true) alarmTags.Add(key);
            }
        }

        private static IList<DeviceRuntimeStatus> FilterRuntimeDevices(
            IList<DeviceRuntimeStatus>? devices,
            HashSet<string> activeDeviceKeys)
        {
            if (devices == null || devices.Count == 0 || activeDeviceKeys.Count == 0)
                return new List<DeviceRuntimeStatus>();

            return devices
                .Where(device => device != null &&
                    IsActiveRuntimeDevice(device, activeDeviceKeys))
                .ToList();
        }

        private static IList<TagValueSnapshot> FilterRuntimeTags(
            IList<TagValueSnapshot>? tags,
            HashSet<string> activeTagKeys)
        {
            if (tags == null || tags.Count == 0 || activeTagKeys.Count == 0)
                return new List<TagValueSnapshot>();

            return tags
                .Where(tag => tag != null &&
                    IsActiveRuntimeTag(tag, activeTagKeys))
                .ToList();
        }

        private static bool IsActiveRuntimeDevice(
            DeviceRuntimeStatus device,
            HashSet<string> activeDeviceKeys)
        {
            if (device == null)
                return false;
            return activeDeviceKeys.Contains(BuildDeviceIdentity(device.ChannelId, device.DeviceId));
        }

        private static bool IsActiveRuntimeTag(
            TagValueSnapshot tag,
            HashSet<string> activeTagKeys)
        {
            if (tag == null)
                return false;
            return activeTagKeys.Contains(TagPath.BuildIdentity(tag.ChannelId, tag.DeviceId, tag.GroupId, tag.TagId));
        }

        private static IList<RuntimeErrorDetail> FilterRuntimeErrors(
            IList<RuntimeErrorDetail>? errors,
            HashSet<string> activeDeviceKeys,
            IList<DeviceRuntimeStatus> devices,
            IList<TagValueSnapshot> tags)
        {
            if (errors == null || errors.Count == 0)
                return new List<RuntimeErrorDetail>();
            if (activeDeviceKeys.Count == 0)
                return errors
                    .Where(error => error != null && string.IsNullOrWhiteSpace(error.DeviceId))
                    .OrderByDescending(error => error.Timestamp)
                    .Take(20)
                    .ToList();

            IList<RuntimeErrorDetail> inScope = errors
                .Where(error => error != null &&
                    (string.IsNullOrWhiteSpace(error.DeviceId) ||
                     activeDeviceKeys.Contains(BuildDeviceIdentity(error.ChannelId, error.DeviceId))))
                .ToList();

            return RuntimeErrorActivityFilter.Filter(inScope, devices, tags)
                .OrderByDescending(error => error.Timestamp)
                .Take(20)
                .ToList();
        }

        private static string BuildDeviceIdentity(string channelId, string deviceId)
        {
            return TagPath.Normalize(channelId) + "/" + TagPath.Normalize(deviceId);
        }

        private static void AddIfNotEmpty(HashSet<string> values, string value)
        {
            if (values != null && !string.IsNullOrWhiteSpace(value))
                values.Add(value.Trim());
        }

        private static void MeasureReloadStep(IList<ReloadTimingStep> steps, string name, Action action)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            try
            {
                action();
            }
            finally
            {
                stopwatch.Stop();
                steps.Add(new ReloadTimingStep(name, stopwatch.ElapsedMilliseconds));
            }
        }

        private static T MeasureReloadStep<T>(IList<ReloadTimingStep> steps, string name, Func<T> action)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            try
            {
                return action();
            }
            finally
            {
                stopwatch.Stop();
                steps.Add(new ReloadTimingStep(name, stopwatch.ElapsedMilliseconds));
            }
        }

        private static async Task MeasureReloadStepAsync(IList<ReloadTimingStep> steps, string name, Func<Task> action)
        {
            Stopwatch stopwatch = Stopwatch.StartNew();
            try
            {
                await action();
            }
            finally
            {
                stopwatch.Stop();
                steps.Add(new ReloadTimingStep(name, stopwatch.ElapsedMilliseconds));
            }
        }

        private static void WriteReloadTimingLog(
            string reloadId,
            bool succeeded,
            bool wasRunning,
            int deviceCount,
            int enabledDeviceCount,
            int groupCount,
            int tagCount,
            IList<ReloadTimingStep> steps,
            long totalElapsedMilliseconds,
            Exception? error)
        {
            List<string> stepTexts = new List<string>();
            if (steps != null)
            {
                for (int i = 0; i < steps.Count; i++)
                {
                    ReloadTimingStep step = steps[i];
                    stepTexts.Add(
                        step.Name +
                        "=" +
                        step.ElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) +
                        "ms/" +
                        FormatReloadPercent(step.ElapsedMilliseconds, totalElapsedMilliseconds) +
                        "%");
                }
            }

            string message =
                "GatewayReloadTiming id=" + reloadId +
                " outcome=" + (succeeded ? "success" : "failed") +
                " runningBefore=" + wasRunning.ToString(CultureInfo.InvariantCulture) +
                " devices=" + deviceCount.ToString(CultureInfo.InvariantCulture) +
                " enabledDevices=" + enabledDeviceCount.ToString(CultureInfo.InvariantCulture) +
                " groups=" + groupCount.ToString(CultureInfo.InvariantCulture) +
                " tags=" + tagCount.ToString(CultureInfo.InvariantCulture) +
                " totalMs=" + totalElapsedMilliseconds.ToString(CultureInfo.InvariantCulture) +
                " steps=[" + (stepTexts.Count == 0 ? "none" : string.Join("; ", stepTexts.ToArray())) + "]";

            if (error != null)
                message += " error=" + error.GetType().Name + ":" + error.Message;

            if (succeeded)
                IpcLogService.WriteInfo(message);
            else
                IpcLogService.WriteWarning(message);
        }

        private static string FormatReloadPercent(long elapsedMilliseconds, long totalElapsedMilliseconds)
        {
            if (totalElapsedMilliseconds <= 0L)
                return "0.0";

            double percent = elapsedMilliseconds * 100d / totalElapsedMilliseconds;
            return percent.ToString("0.0", CultureInfo.InvariantCulture);
        }

        private static int CountProjectDevices(ProjectConfig? project)
        {
            if (project == null || project.Devices == null)
                return 0;

            return project.Devices.Count;
        }

        private static int CountEnabledProjectDevices(ProjectConfig? project)
        {
            if (project == null || project.Devices == null)
                return 0;

            int count = 0;
            for (int i = 0; i < project.Devices.Count; i++)
            {
                DeviceConfig device = project.Devices[i];
                if (device != null && device.Enabled)
                    count++;
            }

            return count;
        }

        private static int CountProjectGroups(ProjectConfig? project)
        {
            if (project == null || project.Devices == null)
                return 0;

            int count = 0;
            for (int d = 0; d < project.Devices.Count; d++)
            {
                DeviceConfig device = project.Devices[d];
                if (device != null && device.Groups != null)
                    count += device.Groups.Count;
            }

            return count;
        }

        private static int CountProjectTags(ProjectConfig? project)
        {
            if (project == null || project.Devices == null)
                return 0;

            int count = 0;
            for (int d = 0; d < project.Devices.Count; d++)
            {
                DeviceConfig device = project.Devices[d];
                if (device == null)
                    continue;

                if (device.Tags != null)
                    count += device.Tags.Count;

                if (device.Groups == null)
                    continue;

                for (int g = 0; g < device.Groups.Count; g++)
                {
                    GroupConfig group = device.Groups[g];
                    if (group != null && group.Tags != null)
                        count += group.Tags.Count;
                }
            }

            return count;
        }

        private sealed class ReloadTimingStep
        {
            public ReloadTimingStep(string name, long elapsedMilliseconds)
            {
                Name = name;
                ElapsedMilliseconds = elapsedMilliseconds;
            }

            public string Name { get; }

            public long ElapsedMilliseconds { get; }
        }

        internal static void FillRuntimeCounts(GatewayRuntimeStatus status,
            IEnumerable<TagValueSnapshot> snapshots, IEnumerable<DeviceRuntimeStatus> devices)
        {
            bool hasDevices = false;
            foreach (var device in devices)
            {
                hasDevices = true;
                if (device.Enabled && device.IsConnected) status.OnlineDeviceCount++;
            }
            HashSet<string>? onlineDevices = hasDevices ? null : new(StringComparer.OrdinalIgnoreCase);
            foreach (var tag in snapshots)
            {
                if (tag.Quality == TagQuality.Good)
                {
                    status.GoodTagCount++;
                    onlineDevices?.Add(string.IsNullOrWhiteSpace(tag.DeviceId) ? tag.DeviceName : tag.DeviceId);
                }
                else if (tag.Quality == TagQuality.Unknown) status.NoDataTagCount++;
                else status.BadTagCount++;
            }
            if (onlineDevices != null) status.OnlineDeviceCount = onlineDevices.Count;
        }
    }
}
