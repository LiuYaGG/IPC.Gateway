using System.Globalization;
using System.Text.Json;
using IPC.EdgeGateway;
using IPC.Gateway.Arbiter;
using IPC.Gateway.Core.Domain.Users;
using IPC.Gateway.Core.Infrastructure.Persistence;
using IPC.Gateway.HighAvailability;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.WebHost.HighAvailability;

internal sealed record HaDetachRequest(string OperationId, string ConfirmNodeId, string Generation, bool PeerIsolated);
internal sealed record HaDetachStatus(string State, string NodeId, string Generation, string? ReasonCode = null);

internal static partial class HaManagementEndpoints
{
    private static void MapDetachment(RouteGroupBuilder group)
    {
        group.MapGet("/detach", (HaDetachment service) => Ok(service.Status()))
            .Needs(GatewayPermissions.ViewHa);
        group.MapPost("/detach", async (HaDetachRequest request, HaDetachment service, CancellationToken ct) =>
            Ok(await service.DetachAsync(request, ct), 202)).Needs(GatewayPermissions.ManageHaConfig);
    }
}

internal sealed class HaDetachment(GatewayHaClient client, EmbeddedGatewayMember member,
    GatewayStartupState startup, HaDraftStore store, HaTransportManagementService transport,
    HaDisasterTakeoverService isolation, SqlSugarConnectionFactory database, GatewayUpdatePackageService updates,
    ILogger<HaDetachment> logger)
{
    public HaDetachStatus Status()
    {
        string generation = client.StandaloneGeneration?.ToString(CultureInfo.InvariantCulture) ?? "";
        HaDetachStatus Block(string reason) => new("Unavailable", client.NodeId, generation, reason);
        if (client.PendingDetach is { } pending)
            return new("PendingRestart", client.NodeId, pending.Generation.ToString(CultureInfo.InvariantCulture));
        if (member.Detached) return startup.IsReady
            ? new("Detached", client.NodeId, "") : Block("HA_DETACH_NOT_READY");
        if (!member.Loaded || client.Endpoints.Count != 3 || member.Role != client.NodeId)
            return Block("HA_DETACH_NOT_CONFIGURED");
        if (client.DisasterTakeover != null) return Block("HA_UPDATE_DISASTER_ACTIVE");
        if (generation.Length == 0 || client.IsCluster) return Block("HA_DETACH_REQUIRE_STANDALONE");
        if (!startup.IsReady || !client.BusinessReady) return Block("HA_DETACH_NOT_READY");
        try
        {
            var local = store.Read();
            if (local.TransportPlanId != null || transport.HasPending || TransportMigrationFiles.HasPending(member.MemberConfig!))
                return Block("HA_TRANSPORT_PENDING");
            if (local.LastChange?.Status == "Pending" || updates.GetProgress().PendingAction?.Status is "Pending" or "Scheduled" or "Applying")
                return Block("HA_OPERATION_PENDING");
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException or JsonException)
        {
            return Block("HA_DETACH_STORAGE");
        }
        return new("Available", client.NodeId, generation);
    }

    public async Task<HaDetachStatus> DetachAsync(HaDetachRequest request, CancellationToken token)
    {
        HaManagementService.RequireId(request.OperationId);
        if (!request.PeerIsolated || request.ConfirmNodeId != client.NodeId || client.NodeId is not ("A" or "B"))
            throw new HaManagementError(400, "HA_DETACH_CONFIRMATION_REQUIRED", "请确认已停用并隔离另一台网关，输入当前节点 ID。");
        await store.Gate.WaitAsync(token);
        try
        {
            var status = Status();
            if (client.PendingDetach?.OperationId == request.OperationId) return status;
            if (status.State != "Available" || request.Generation != status.Generation)
                throw new HaManagementError(409, status.ReasonCode ?? "HA_DETACH_CLUSTER_CHANGED", "请核对保留的单机节点、业务就绪状态及待执行的操作。");

            // A timeout alone is never a single-node grant. Only the durable, final
            // Standalone mode of this node permits detachment without a live quorum.
            await HaDetachPeerProbe.RequireIsolationAsync(isolation.RegisteredPeers(), client.NodeId, logger, token);
            await CheckCurrentModeAsync(status.Generation, token);
            try
            {
                long epoch = GatewayAlarmJournal.ReadDetachEpoch(database, client.ClusterId);
                token.ThrowIfCancellationRequested();
                client.RetireStandalone(request.OperationId, long.Parse(status.Generation, CultureInfo.InvariantCulture), epoch);
            }
            catch (PlcWriteDeniedException)
            {
                throw new HaManagementError(409, "HA_DETACH_CLUSTER_CHANGED", "业务库与当前组网身份不一致，无法解除。");
            }
            catch (Exception ex) when (ex is not (HaRequestException or OperationCanceledException))
            {
                logger.LogError("Failed to record gateway retirement. Operation {Operation}, error {Error}",
                    request.OperationId, ex.GetType().Name);
                throw new HaManagementError(503, "HA_DETACH_STORAGE", "无法核实业务库或保存本机状态，请检查数据库及组网目录。");
            }
            return Status();
        }
        finally { store.Gate.Release(); }
    }

    private async Task CheckCurrentModeAsync(string generation, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(4));
        JsonElement status;
        try { status = await client.QueryAsync("/v1/status", timeout.Token); }
        catch (OperationCanceledException) when (!token.IsCancellationRequested) { return; }
        catch (HaRequestException ex) when (ex.Code == "HA_NO_QUORUM") { return; }
        catch (HttpRequestException) { return; }
        if (!status.TryGetProperty("quorumAvailable", out var quorum) || quorum.ValueKind != JsonValueKind.True) return;
        string? Field(string key) => status.TryGetProperty(key, out var item) ? item.ToString() : null;
        if (Field("mode") != "Disabled" || Field("standaloneNode") != client.NodeId ||
            Field("modeGeneration") != generation || (status.TryGetProperty("transportPending", out var migrating) && migrating.ValueKind == JsonValueKind.True))
            throw new HaManagementError(409, "HA_DETACH_CLUSTER_CHANGED", "集群正在变更，请刷新并核对组网状态。");
    }
}
