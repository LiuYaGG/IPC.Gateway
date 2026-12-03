using System.Data.Common;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;
using IPC.Gateway.Scripting.Models;

namespace IPC.Gateway.WebHost;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
internal sealed record AiScriptConnectionPlan(
    string? Host,
    int? Port,
    string? Database,
    string? FilePath,
    string? UserId,
    string? Authentication,
    string? Instance,
    string? ServiceName,
    string? TlsMode,
    bool? TrustServerCertificate);

internal static class GatewayAiScriptConnectionString
{
    public static PreparedScriptConnection Prepare(ScriptDatabaseProvider provider, AiScriptConnectionPlan plan, bool english)
    {
        if (!Enum.IsDefined(provider))
            throw Invalid(english, "Unsupported script database provider.", "当前脚本数据库类型不受支持。");

        string? host = Normalize(plan.Host, 255, english);
        string? database = Normalize(plan.Database, 256, english);
        string? filePath = Normalize(plan.FilePath, 4096, english);
        string? userId = Normalize(plan.UserId, 256, english);
        string? instance = Normalize(plan.Instance, 128, english);
        string? serviceName = Normalize(plan.ServiceName, 256, english);
        string authentication = Normalize(plan.Authentication, 24, english)?.ToLowerInvariant()
            ?? (provider == ScriptDatabaseProvider.Sqlite ? "none" : "password");
        string tlsMode = Normalize(plan.TlsMode, 24, english)?.ToLowerInvariant() ?? "default";
        if (tlsMode == "require")
            tlsMode = "required";

        if (authentication is not ("none" or "password" or "integrated"))
            throw Invalid(english, "Invalid script database authentication.", "脚本数据库认证方式无效。");
        if (tlsMode is not ("default" or "required" or "verify-ca" or "verify-full"))
            throw Invalid(english, "Invalid database TLS mode.", "数据库 TLS 模式无效。");

        DbConnectionStringBuilder builder = new();
        if (provider == ScriptDatabaseProvider.Sqlite)
        {
            if (filePath is null)
                throw Invalid(english, "Specify the SQLite file path.", "请指定 SQLite 数据库的文件路径。");
            if (host is not null || plan.Port.HasValue || database is not null || instance is not null || serviceName is not null
                || userId is not null || authentication != "none" || tlsMode != "default" || plan.TrustServerCertificate.HasValue)
                throw Invalid(english, "Use only a file path and no authentication for SQLite.", "SQLite 只需文件路径，认证方式应为无认证。");

            builder["Data Source"] = filePath;
            return new PreparedScriptConnection(provider, builder.ConnectionString, null, null, null, english);
        }

        if (filePath is not null || (instance is not null && provider != ScriptDatabaseProvider.SqlServer)
            || (serviceName is not null && provider != ScriptDatabaseProvider.Oracle))
            throw Invalid(english, "File paths, instance names and service names must match the database provider.", "文件路径、实例名和服务名需与数据库类型匹配。");
        if (authentication == "integrated" && (provider != ScriptDatabaseProvider.SqlServer || userId is not null))
            throw Invalid(english, "Integrated authentication in this form requires SQL Server without a database username.", "此表单的集成认证仅适用于 SQL Server，且无需填写数据库用户名。");
        if (authentication == "none" && provider is ScriptDatabaseProvider.SqlServer or ScriptDatabaseProvider.Oracle or ScriptDatabaseProvider.Dameng)
            throw Invalid(english, "Specify a supported authentication mode for this database.", "请为该数据库选择受支持的认证方式。");
        if (plan.TrustServerCertificate.HasValue && provider != ScriptDatabaseProvider.SqlServer)
            throw Invalid(english, "Trust Server Certificate in this form only applies to SQL Server.", "此表单中的信任服务器证书选项仅适用于 SQL Server。");

        string networkHost = NormalizeHost(host, english, out string hostForEndpoint);
        if (plan.Port is < 1 or > 65535)
            throw Invalid(english, "The database port must be between 1 and 65535.", "数据库端口必须在 1 至 65535 之间。");
        int port = plan.Port ?? DefaultPort(provider, tlsMode);
        string portText = port.ToString(CultureInfo.InvariantCulture);
        string userNameKey = "User Id";

        switch (provider)
        {
            case ScriptDatabaseProvider.SqlServer:
                if (instance is not null && (!IsEndpointIdentifier(instance) || plan.Port.HasValue))
                    throw Invalid(english, "Use a valid SQL Server named instance or a TCP port.", "SQL Server 请选择有效的命名实例或指定 TCP 端口，两者只填一项。");
                builder["Server"] = instance is null ? $"{hostForEndpoint},{portText}" : $"{hostForEndpoint}\\{instance}";
                builder["Database"] = RequireDatabase(database, english);
                if (authentication == "integrated")
                    builder["Integrated Security"] = true;
                break;
            case ScriptDatabaseProvider.PostgreSql:
                builder["Host"] = networkHost;
                builder["Port"] = port;
                builder["Database"] = RequireDatabase(database, english);
                userNameKey = "Username";
                break;
            case ScriptDatabaseProvider.MySql:
                builder["Server"] = networkHost;
                builder["Port"] = port;
                builder["Database"] = RequireDatabase(database, english);
                break;
            case ScriptDatabaseProvider.Oracle:
                if (serviceName is not null && database is not null && !serviceName.Equals(database, StringComparison.OrdinalIgnoreCase))
                    throw Invalid(english, "Specify one Oracle service name.", "请指定一个 Oracle 服务名。");
                string oracleService = serviceName ?? database ?? string.Empty;
                if (!IsEndpointIdentifier(oracleService))
                    throw Invalid(english, "Specify a valid Oracle service name.", "请指定有效的 Oracle 服务名。");
                string oracleEndpoint = $"{hostForEndpoint}:{portText}/{oracleService}";
                builder["Data Source"] = tlsMode == "default" ? oracleEndpoint : $"tcps://{oracleEndpoint}?ssl_server_dn_match=yes";
                break;
            case ScriptDatabaseProvider.Dameng:
                builder["Server"] = networkHost;
                builder["Port"] = port;
                if (database is not null)
                    builder["Database"] = database;
                break;
            case ScriptDatabaseProvider.KingbaseEs:
                builder["Server"] = networkHost;
                builder["Port"] = port;
                builder["Database"] = RequireDatabase(database, english);
                break;
            case ScriptDatabaseProvider.ClickHouse:
                builder["Host"] = hostForEndpoint;
                builder["Port"] = port;
                builder["Database"] = database ?? "default";
                userNameKey = "Username";
                break;
            default:
                throw Invalid(english, "Unsupported script database provider.", "当前脚本数据库类型不受支持。");
        }

        ApplyTls(builder, provider, tlsMode, plan.TrustServerCertificate, english);
        return new PreparedScriptConnection(
            provider,
            builder.ConnectionString,
            authentication == "integrated" ? null : userNameKey,
            userId,
            authentication == "password" ? "Password" : null,
            english,
            provider == ScriptDatabaseProvider.SqlServer && tlsMode != "verify-full" ? plan.TrustServerCertificate ?? false : null);
    }

    private static void ApplyTls(DbConnectionStringBuilder builder, ScriptDatabaseProvider provider, string mode, bool? trust, bool english)
    {
        if (provider != ScriptDatabaseProvider.SqlServer && mode == "default")
            return;

        switch (provider)
        {
            case ScriptDatabaseProvider.SqlServer when mode != "verify-ca" && (mode != "verify-full" || trust != true):
                builder["Encrypt"] = true;
                if (mode == "verify-full")
                    builder["TrustServerCertificate"] = false;
                return;
            case ScriptDatabaseProvider.PostgreSql or ScriptDatabaseProvider.KingbaseEs when mode is "required" or "verify-full":
                // The versions shipped with the gateway validate certificates in Require mode.
                builder["SSL Mode"] = "Require";
                builder["Trust Server Certificate"] = false;
                return;
            case ScriptDatabaseProvider.MySql:
                builder["SSL Mode"] = mode == "verify-ca" ? "VerifyCA" : "VerifyFull";
                return;
            case ScriptDatabaseProvider.ClickHouse when mode is "required" or "verify-full":
                builder["Protocol"] = "https";
                return;
            case ScriptDatabaseProvider.Oracle when mode is "required" or "verify-full":
                // The Easy Connect descriptor already selects TCPS and enforces server DN matching.
                return;
            default:
                throw Invalid(english, "This TLS mode is unsupported by the database driver. Check the database connection settings.", "该数据库驱动不支持此 TLS 模式，请核对数据库连接设置。");
        }
    }

    private static string? Normalize(string? value, int maximum, bool english)
    {
        if (value is null)
            return null;
        if (value.Length > maximum || value.Any(char.IsControl))
            throw Invalid(english, "A database connection field is too long or contains control characters.", "数据库连接参数过长或包含控制字符。");
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string NormalizeHost(string? host, bool english, out string endpoint)
    {
        if (host is not null)
        {
            if (!host.Contains('%') && IPAddress.TryParse(host, out IPAddress? address))
            {
                string ip = address.ToString();
                endpoint = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{ip}]" : ip;
                return ip;
            }
            if (Uri.CheckHostName(host) == UriHostNameType.Dns)
            {
                endpoint = host;
                return host;
            }
        }

        throw Invalid(english, "Specify one database hostname or IP address and provide the port separately.", "请填写一个数据库主机名或 IP 地址，端口请单独填写。");
    }

    private static string RequireDatabase(string? database, bool english) => database
        ?? throw Invalid(english, "Specify the database name.", "请指定数据库名称。");

    private static bool IsEndpointIdentifier(string value) => value.Length > 0
        && value.All(character => char.IsAsciiLetterOrDigit(character) || character is '_' or '.' or '-' or '$');

    private static int DefaultPort(ScriptDatabaseProvider provider, string tlsMode) => provider switch
    {
        ScriptDatabaseProvider.SqlServer => 1433,
        ScriptDatabaseProvider.PostgreSql => 5432,
        ScriptDatabaseProvider.MySql => 3306,
        ScriptDatabaseProvider.Oracle => 1521,
        ScriptDatabaseProvider.Dameng => 5236,
        ScriptDatabaseProvider.KingbaseEs => 54321,
        ScriptDatabaseProvider.ClickHouse => tlsMode == "default" ? 8123 : 8443,
        _ => throw new ArgumentOutOfRangeException(nameof(provider))
    };

    private static GatewayAiException Invalid(bool english, string englishMessage, string chineseMessage) =>
        new("AI_SCRIPT_CONNECTION_PLAN_INVALID", english ? englishMessage : chineseMessage, 422);
}

internal sealed class PreparedScriptConnection(
    ScriptDatabaseProvider provider,
    string baseString,
    string? userNameKey,
    string? userId,
    string? passwordKey,
    bool english,
    bool? sqlServerTrustCertificate = null)
{
    private string? _password;

    public string Preview => Compose(userNameKey is null ? null : "********", passwordKey is null ? null : "********");
    public bool? SqlServerTrustCertificate { get; } = sqlServerTrustCertificate;
    public bool RequiresUserName => userNameKey is not null && userId is null;
    public bool HasBoundPassword => _password is not null;

    public void BindPassword(string? password, string? existingConnectionPreview)
    {
        if (passwordKey is null) return;
        if (string.IsNullOrEmpty(password) || (existingConnectionPreview is not null && !string.Equals(Preview, existingConnectionPreview, StringComparison.Ordinal)))
            throw new GatewayAiException("AI_SCRIPT_CONNECTION_PASSWORD_MISSING", english
                ? "For password authentication, provide the database password once in the conversation as `database password=...`. The gateway captures it privately. Alternatively, specify integrated authentication if supported."
                : "账号密码登录需要一次数据库密码。可在对话中使用 `数据库密码=...` 提供，网关会在本地接收。若数据库支持，也可指定集成认证。", 422);
        if (!ValidCredential(password, 4096))
            throw Invalid(english ? "The supplied database password is invalid." : "本次提供的数据库密码格式无效。");
        if (CannotRepresentCredential(password)) throw Incompatible();
        _password = password;
    }

    public string Build(string? userName, bool? trustServerCertificate = null)
    {
        string? actualUserName = userNameKey is null ? null : userId ?? userName;
        if (userNameKey is not null && !ValidCredential(actualUserName, 256))
            throw Invalid(english ? "Enter a valid database username." : "请输入有效的数据库用户名。");
        if (passwordKey is not null && _password is null)
            throw Invalid(english ? "This operation no longer has its database password." : "此操作的数据库密码已过期，请重新准备操作。");
        if (CannotRepresentCredential(actualUserName)) throw Incompatible();
        return Compose(actualUserName, _password, trustServerCertificate ?? SqlServerTrustCertificate);
    }

    private string Compose(string? userName, string? password, bool? trustServerCertificate = null)
    {
        DbConnectionStringBuilder builder = new() { ConnectionString = baseString };
        if (trustServerCertificate.HasValue)
            builder["TrustServerCertificate"] = trustServerCertificate.Value;
        if (userNameKey is not null)
            builder[userNameKey] = userName;
        if (passwordKey is not null)
            builder[passwordKey] = password;
        return builder.ConnectionString;
    }

    private static bool ValidCredential(string? value, int maximum) => !string.IsNullOrWhiteSpace(value)
        && value.Length <= maximum && !value.Contains('\0');

    private bool CannotRepresentCredential(string? value)
    {
        if (value is null)
            return false;

        // These drivers cannot round-trip the affected values through their connection-string parsers.
        bool hasSurroundingWhitespace = value.AsSpan().Trim().Length != value.Length;
        return (provider is ScriptDatabaseProvider.Dameng or ScriptDatabaseProvider.Oracle && hasSurroundingWhitespace)
            || (provider == ScriptDatabaseProvider.Oracle && value.Contains('\'') && value.Contains('"'));
    }

    private GatewayAiException Incompatible() => Invalid(english
        ? "The database driver cannot represent this credential in a connection string. Use an account with a compatible username and password."
        : "当前数据库驱动无法在连接字符串中保留此凭据。请选择用户名和密码格式与驱动兼容的账号。");

    private static GatewayAiException Invalid(string message) => new("AI_SCRIPT_CONNECTION_CREDENTIALS_REQUIRED", message, 422);
}
