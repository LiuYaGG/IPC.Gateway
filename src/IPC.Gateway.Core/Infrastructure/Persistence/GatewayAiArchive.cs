using System.Data;
using System.Text;
using SqlSugar;

namespace IPC.Gateway.Core.Infrastructure.Persistence;

public sealed record AiArchiveFile(string SessionId, string AccessStamp, byte[] Metadata, byte[]? Preview);
public sealed record AiArchiveClarification(string Id, string AccessStamp);

/// <summary>Conversations and completed exports in the business database shared by the active and standby gateways.</summary>
public sealed class GatewayAiArchive(SqlSugarConnectionFactory factory, IGatewayDatabaseOwner? owner)
{
    private const int ChunkSize = 512 * 1024;
    public const int MaxFileBytes = 16 * 1024 * 1024;
    public const long MaxStoredBytes = 256L * 1024 * 1024;
    internal static DatabaseMigration Migration => new("202612010002_ai_archive", "Share AI conversations and downloadable files.",
        Schema("bytea"), Schema("longblob", mySql: true), Schema("varbinary(max)", sqlServer: true), Schema("blob"));

    internal static DatabaseMigration ClarificationMigration => new("202612020001_ai_clarifications", "Track AI conversations waiting for a user reply.",
        ClarificationSchema(), ClarificationSchema(), ClarificationSchema(sqlServer: true), ClarificationSchema());

    private static string ClarificationSchema(bool sqlServer = false) => $"""
        {(sqlServer ? "if object_id('gateway_ai_clarifications','U') is null create table gateway_ai_clarifications" : "create table if not exists gateway_ai_clarifications")}
        (owner_hash varchar(64) not null, session_id varchar(32) not null, clarification_id varchar(32) not null,
            access_stamp varchar(64) not null, updated_ms bigint not null, primary key(owner_hash,session_id),
            foreign key(owner_hash,session_id) references gateway_ai_sessions(owner_hash,session_id) on delete cascade);
        """;

    private static string Schema(string binary, bool mySql = false, bool sqlServer = false)
    {
        string Create(string table) => sqlServer
            ? $"if object_id('{table}','U') is null create table {table}"
            : $"create table if not exists {table}";
        // MySQL commits each DDL statement. Declare the index with the table so retries remain safe.
        const string index = "ix_gateway_ai_files_session";
        string createIndex = mySql ? "" : sqlServer
            ? $"if not exists(select 1 from sys.indexes where object_id=object_id('gateway_ai_files') and name='{index}') create index {index} on gateway_ai_files(owner_hash,session_id);"
            : $"create index if not exists {index} on gateway_ai_files(owner_hash,session_id);";
        return $"""
        {Create("gateway_ai_legacy_imports")} (owner_hash varchar(64) not null, session_id varchar(32) not null,
            primary key(owner_hash,session_id));
        {Create("gateway_ai_sessions")} (owner_hash varchar(64) not null, session_id varchar(32) not null,
            updated_ms bigint not null, title {binary} not null, payload {binary} not null, primary key(owner_hash,session_id));
        {Create("gateway_ai_files")} (file_id varchar(32) not null primary key, owner_hash varchar(64) not null,
            session_id varchar(32) not null, access_stamp varchar(64) not null, expires_ms bigint not null,
            byte_count bigint not null, metadata {binary} not null, preview {binary} null,
            {(mySql ? $"index {index}(owner_hash,session_id)," : "")}
            foreign key(owner_hash,session_id) references gateway_ai_sessions(owner_hash,session_id) on delete cascade);
        {createIndex}
        {Create("gateway_ai_file_parts")} (file_id varchar(32) not null, seq integer not null, payload {binary} not null,
            primary key(file_id,seq), foreign key(file_id) references gateway_ai_files(file_id) on delete cascade);
        """;
    }

    private static SugarParameter P(string name, object value) => new("@" + name, value);
    private ISqlSugarClient Open()
    {
        var db = factory.Create();
        db.Ado.CommandTimeOut = 15;
        return db;
    }

    private T Write<T>(Func<ISqlSugarClient,T> write)
    {
        using var db = Open();
        db.Ado.BeginTran();
        try
        {
            GatewayDatabaseOwnership.GuardTransaction(db, owner);
            var result = write(db);
            if ((owner?.IsCluster == true || owner?.ManagedStandalone == true) && !owner.CanRunBusiness)
                throw new InvalidOperationException("HA_NOT_ACTIVE");
            db.Ado.CommitTran();
            return result;
        }
        catch { db.Ado.RollbackTran(); throw; }
    }

    public byte[]? ReadSession(string account, string id)
    {
        using var db = Open();
        return db.Ado.GetScalar("select payload from gateway_ai_sessions where owner_hash=@o and session_id=@s", P("o",account),P("s",id)) as byte[];
    }

    public IReadOnlyList<(string Id,string Title, DateTimeOffset UpdatedAt)> SessionHeaders(string account)
    {
        using var db = Open();
        var rows = db.Ado.GetDataTable("select session_id,title,updated_ms from gateway_ai_sessions where owner_hash=@o order by updated_ms desc", P("o",account));
        return rows.Rows.Cast<DataRow>().Select(row => ((string)row[0],Encoding.UTF8.GetString((byte[])row[1]),
            DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(row[2])))).ToArray();
    }

    public IReadOnlyList<(string Id, string Title, DateTimeOffset UpdatedAt, string? PendingClarificationId)> SessionHeadersWithClarifications(
        string account, string accessStamp)
    {
        using var db = Open();
        var rows = db.Ado.GetDataTable("""
            select s.session_id,s.title,s.updated_ms,c.clarification_id from gateway_ai_sessions s
                left join gateway_ai_clarifications c on c.owner_hash=s.owner_hash and c.session_id=s.session_id
                    and c.updated_ms=s.updated_ms and c.access_stamp=@a
                where s.owner_hash=@o order by s.updated_ms desc
            """, P("o", account), P("a", accessStamp));
        return rows.Rows.Cast<DataRow>().Select(row => ((string)row[0], Encoding.UTF8.GetString((byte[])row[1]),
            DateTimeOffset.FromUnixTimeMilliseconds(Convert.ToInt64(row[2])), row[3] as string)).ToArray();
    }

    public void SaveSession(string account, string id, string title, long updated, byte[] payload, bool import = false,
        AiArchiveClarification? clarification = null) => Write(db =>
    {
        if (import && !RecordLegacyIdentity(db, account, id)) return false;
        var p = new[] { P("o", account), P("s",id), P("u",updated), P("p",payload), P("t",Encoding.UTF8.GetBytes(title)) };
        int exists = db.Ado.GetInt("select count(*) from gateway_ai_sessions where owner_hash=@o and session_id=@s", P("o",account),P("s",id));
        if (exists != 0)
        {
            if (!import) db.Ado.ExecuteCommand("update gateway_ai_sessions set updated_ms=@u,payload=@p,title=@t where owner_hash=@o and session_id=@s",p);
        }
        else
        {
            if (db.Ado.GetInt("select count(*) from gateway_ai_sessions where owner_hash=@o",P("o",account)) >= 200)
                throw new InvalidOperationException("AI_SESSION_LIMIT");
            db.Ado.ExecuteCommand("insert into gateway_ai_sessions(owner_hash,session_id,updated_ms,payload,title) values(@o,@s,@u,@p,@t)",p);
        }
        if (!import || exists == 0 && clarification != null)
        {
            db.Ado.ExecuteCommand("delete from gateway_ai_clarifications where owner_hash=@o and session_id=@s", P("o", account), P("s", id));
            if (clarification != null)
                db.Ado.ExecuteCommand("""
                    insert into gateway_ai_clarifications(owner_hash,session_id,clarification_id,access_stamp,updated_ms)
                    values(@o,@s,@c,@a,@u)
                    """, P("o", account), P("s", id), P("c", clarification.Id), P("a", clarification.AccessStamp), P("u", updated));
        }
        return true;
    });

    public bool DeleteSession(string account, string id) => Write(db =>
    {
        db.Ado.ExecuteCommand("delete from gateway_ai_clarifications where owner_hash=@o and session_id=@s", P("o",account),P("s",id));
        db.Ado.ExecuteCommand("delete from gateway_ai_file_parts where file_id in (select file_id from gateway_ai_files where owner_hash=@o and session_id=@s)", P("o",account),P("s",id));
        db.Ado.ExecuteCommand("delete from gateway_ai_files where owner_hash=@o and session_id=@s", P("o",account),P("s",id));
        bool deleted = db.Ado.ExecuteCommand("delete from gateway_ai_sessions where owner_hash=@o and session_id=@s",P("o",account),P("s",id)) > 0;
        // A standby can still hold an old JSON file for a conversation deleted on the primary.
        if (deleted) RecordLegacyIdentity(db, account, id);
        return deleted;
    });

    private static bool RecordLegacyIdentity(ISqlSugarClient db, string account, string id)
    {
        var keys = new[] { P("o", account), P("s", id) };
        int inserted = db.Ado.ExecuteCommand("""
            insert into gateway_ai_legacy_imports(owner_hash,session_id)
                select @o,@s where not exists(select 1 from gateway_ai_legacy_imports where owner_hash=@o and session_id=@s)
            """, keys);
        return inserted != 0;
    }

    public void StoreFile(string id, string account, string session, string stamp, long expires,
        byte[] metadata, byte[]? preview, Stream? content, CancellationToken ct)
    {
        long length = content?.Length ?? 0;
        if (content != null) content.Position = 0;
        if (length > MaxFileBytes || preview?.Length > 4 * 1024 * 1024) throw new InvalidDataException("AI_FILE_SIZE");
        Write(db =>
        {
            ct.ThrowIfCancellationRequested();
            if (db.Ado.GetInt("select count(*) from gateway_ai_sessions where owner_hash=@o and session_id=@s",P("o",account),P("s",session)) != 1)
                throw new InvalidOperationException("AI_SESSION_NOT_FOUND");
            long size = length + (preview?.Length ?? 0);
            long used = Convert.ToInt64(db.Ado.GetScalar("select coalesce(sum(byte_count),0) from gateway_ai_files"));
            if (size > 0 && used + size > MaxStoredBytes) throw new InvalidDataException("AI_FILE_QUOTA");
            db.Ado.ExecuteCommand("insert into gateway_ai_files(file_id,owner_hash,session_id,access_stamp,expires_ms,byte_count,metadata,preview) values(@f,@o,@s,@a,@e,@n,@m,@v)",
                P("f",id),P("o",account),P("s",session),P("a",stamp),P("e",expires),P("n",size),P("m",metadata),new SugarParameter("@v",preview,typeof(byte[])));
            if (content != null)
            {
                byte[] buffer = new byte[ChunkSize];
                for (int i=0, count; (count=content.ReadAtLeast(buffer,buffer.Length,false)) > 0; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    db.Ado.ExecuteCommand("insert into gateway_ai_file_parts(file_id,seq,payload) values(@f,@i,@p)",
                        P("f",id),P("i",i),P("p",count==buffer.Length ? buffer : buffer[..count]));
                }
            }
            ct.ThrowIfCancellationRequested();
            return true;
        });
    }

    public AiArchiveFile? FileInfo(string account,string id,bool includePreview=false)
    {
        using var db=Open();
        var columns= includePreview ? "session_id,access_stamp,metadata,preview" : "session_id,access_stamp,metadata";
        var table=db.Ado.GetDataTable($"select {columns} from gateway_ai_files where owner_hash=@o and file_id=@f",P("o",account),P("f",id));
        if (table.Rows.Count == 0) return null;
        var row=table.Rows[0];
        return new((string)row[0],(string)row[1],(byte[])row[2],includePreview ? row[3] as byte[] : null);
    }

    public byte[] ReadContent(string account, string id, long expectedLength, CancellationToken ct = default)
    {
        if (expectedLength is < 0 or > MaxFileBytes) throw new InvalidDataException();
        using var db=Open();
        ct.ThrowIfCancellationRequested();
        var output = new byte[(int)expectedLength];
        int offset = 0;
        using var reader = db.Ado.GetDataReader("select p.payload from gateway_ai_file_parts p join gateway_ai_files f on f.file_id=p.file_id where f.owner_hash=@o and f.file_id=@f order by p.seq",P("o",account),P("f",id));
        while (reader.Read())
        {
            ct.ThrowIfCancellationRequested();
            var chunk = (byte[])reader[0];
            if (chunk.Length > output.Length - offset) throw new InvalidDataException("Invalid attachment size.");
            chunk.CopyTo(output, offset);
            offset += chunk.Length;
        }
        if (offset != output.Length) throw new InvalidDataException("Incomplete attachment.");
        return output;
    }

    public void PurgeExpired(long now)
    {
        using var check = Open();
        if (check.Ado.GetInt("select count(*) from gateway_ai_files where expires_ms<=@t",P("t",now)) == 0) return;
        Write(db =>
        {
            db.Ado.ExecuteCommand("delete from gateway_ai_file_parts where file_id in (select file_id from gateway_ai_files where expires_ms<=@t)",P("t",now));
            return db.Ado.ExecuteCommand("delete from gateway_ai_files where expires_ms<=@t",P("t",now));
        });
    }
}
