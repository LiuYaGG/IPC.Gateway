using System.Globalization;
using IPC.Gateway.Core.Infrastructure.Persistence;
using IPC.Plc.Communication.Core;
using SqlSugar;

namespace IPC.EdgeGateway;

public sealed partial class GatewayAlarmJournal
{
    private static PlcWriteDeniedException DetachConflict() => new("HA_DATABASE_EPOCH_CONFLICT");

    public static long ReadDetachEpoch(SqlSugarConnectionFactory factory, string clusterId)
    {
        using var db = factory.Create();
        return ReadDetachEpoch(db, clusterId);
    }

    private static long ReadDetachEpoch(ISqlSugarClient db, string clusterId)
    {
        var rows = db.Ado.GetDataTable("select cluster_id,epoch from gateway_ha_owner where slot=1").Rows;
        if (string.IsNullOrWhiteSpace(clusterId) || rows.Count != 1 ||
            !string.Equals(rows[0]["cluster_id"] as string, clusterId, StringComparison.Ordinal))
            throw DetachConflict();
        long epoch = Convert.ToInt64(rows[0]["epoch"], CultureInfo.InvariantCulture);
        return epoch >= 0 ? epoch : throw DetachConflict();
    }

    /// <summary>Reserve the business database for the new standalone installation before starting any workers.</summary>
    public static void CompleteDetach(SqlSugarConnectionFactory factory, string previousClusterId, long expectedEpoch, string nextClusterId)
    {
        if (string.IsNullOrWhiteSpace(previousClusterId) || expectedEpoch < 0 ||
            string.IsNullOrWhiteSpace(nextClusterId) || nextClusterId.Length > 128 ||
            string.Equals(previousClusterId, nextClusterId, StringComparison.OrdinalIgnoreCase))
            throw DetachConflict();

        using var db = factory.Create();
        db.Ado.BeginTran();
        try
        {
            // Serialize against both lease installation and enrollment imports. A committed
            // handoff can be retried after a crash, but never after the new epoch has started.
            int locked = db.Ado.ExecuteCommand(
                "update gateway_ha_owner set revision=revision+1 where slot=1 and cluster_id=@previous and epoch=@expected",
                new SugarParameter("@previous", previousClusterId), new SugarParameter("@expected", expectedEpoch));
            if (locked == 0)
            {
                if (ReadDetachEpoch(db, nextClusterId) != 0) throw DetachConflict();
            }
            else
            {
                // Check the exact ID even on databases with case-insensitive collations.
                if (locked != 1 || ReadDetachEpoch(db, previousClusterId) != expectedEpoch) throw DetachConflict();
                if (db.Ado.ExecuteCommand("update gateway_ha_owner set cluster_id=@next,instance_id='',epoch=0 where slot=1",
                    new SugarParameter("@next", nextClusterId)) != 1) throw DetachConflict();

                // Preserve both imports so that the old local SQLite queues are never replayed.
                var imports = db.Ado.GetDataTable("select nodeid,clusterid from gateway_alarm_import");
                foreach (System.Data.DataRow row in imports.Rows)
                {
                    if (!string.Equals(row["clusterid"] as string, previousClusterId, StringComparison.Ordinal)) continue;
                    if (db.Ado.ExecuteCommand("update gateway_alarm_import set clusterid=@next where nodeid=@node and clusterid=@previous",
                        new SugarParameter("@next", nextClusterId), new SugarParameter("@node", row["nodeid"]),
                        new SugarParameter("@previous", previousClusterId)) != 1) throw DetachConflict();
                }
            }
            db.Ado.CommitTran();
        }
        catch { db.Ado.RollbackTran(); throw; }
    }
}
