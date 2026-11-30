using System.Globalization;
using System.Net;
using System.Xml;
using System.Xml.Linq;
using IPC.Plc.Communication.Core;

namespace IPC.Gateway.NativePlcPlugins.Robots;

public sealed class AbbIrc5Driver() : AbbRwsDriver(false);
public sealed class AbbOmniCoreDriver() : AbbRwsDriver(true);

public abstract class AbbRwsDriver(bool v2) : RobotDriver(v2 ? "native.abb-rws2" : "native.abb-rws1",
    v2 ? "ABB OmniCore RWS 2 (HTTPS)" : "ABB IRC5 RWS 1", v2 ? 443 : 80, NetworkTransport.Tcp, true)
{
    public override IPlcClient CreateClient(PlcConnectionOptions o) => new AbbSession(o, this, v2);
    public override IList<PlcConnectionParameterDefinition> GetConnectionParameters()
    {
        var p = base.GetConnectionParameters();
        p.Add(new() { Key = "username", Label = "控制器用户名", ParameterType = "text", Required = true });
        p.Add(new() { Key = "password", Label = "控制器密码", ParameterType = "password", Required = true, Secret = true });
        p.Add(new() { Key = "driverOptions.rwsSubscriptions", Label = "事件订阅地址（I/O、RAPID 持久变量，逗号分隔）", ParameterType = "text" });
        p.Add(new() { Key = "driverOptions.rwsLogLanguage", Label = "控制器事件文本语言（两位语言代码）", ParameterType = "text", DefaultValue = "en" });
        return p;
    }
    public override IReadOnlyDictionary<PlcDataType, string> GetTagAddressExamples() => new Dictionary<PlcDataType, string>
    {
        [PlcDataType.String] = "STATE",
        [PlcDataType.Bool] = "IO/Local/DRV_1/diReady",
        [PlcDataType.Int32] = "RAPID/T_ROB1/MainModule/count",
        [PlcDataType.Double] = "RAPID/T_ROB1/MainModule/value"
    };
    internal override void Check(PlcConnectionOptions o, string a, PlcDataType t, int n, int offset)
    {
        if (offset == 0 && n == 1)
        {
            if (a is "STATE" or "MODE" or "EXECUTION" or "SUBSCRIPTION" && t == PlcDataType.String) return;
            if (a.StartsWith("ELOG/", StringComparison.Ordinal) && AbbEventAddress.Parse(a).Type == t) return;
            string[] p = a.Split('/');
            if (p.Length == 4 && p[0] is "IO" or "RAPID" && p.Skip(1).All(s => s.Length is > 0 and <= 128 &&
                    s.All(c => char.IsLetterOrDigit(c) || c == '_' || c == '-')) && GetTagAddressExamples().ContainsKey(t)) return;
        }
        throw new PlcTagException("ABB 地址或类型不匹配，例如 STATE、IO/网络/单元/信号、RAPID/任务/模块/变量、ELOG/0/LATEST/Code。");
    }
}
internal sealed class AbbSession(PlcConnectionOptions o, AbbRwsDriver driver, bool v2) : RobotSession(o, driver)
{
    private HttpClient? http;
    private AbbSubscription? subscription;
    private string logLanguage = "en";
    protected override async ValueTask Open(CancellationToken ct)
    {
        logLanguage = RobotDriver.Option(Options, "rwsLogLanguage", "en");
        if (logLanguage.Length != 2 || !logLanguage.All(char.IsAsciiLetter)) throw new ArgumentException("RWS 事件文本语言应为两位字母，如 en、zh。");
        var uri = new UriBuilder(v2 ? "https" : "http", Options.Host, Options.Port).Uri;
        var credentials = new CredentialCache();
        credentials.Add(uri, v2 ? "Basic" : "Digest", new NetworkCredential(Options.Username, Options.Password));
        var cookies = new CookieContainer();
        http = new HttpClient(new HttpClientHandler { Credentials = credentials, CookieContainer = cookies, AllowAutoRedirect = false, UseProxy = false })
        { BaseAddress = uri, MaxResponseContentBufferSize = 262144, Timeout = Timeout.InfiniteTimeSpan };
        http.DefaultRequestHeaders.Accept.ParseAdd(v2 ? "application/xhtml+xml;v=2.0" : "application/xhtml+xml");
        _ = await ReadValue("STATE", PlcDataType.String, 1, 0, ct);
        var addresses = RobotDriver.Option(Options, "rwsSubscriptions", "").Split([',', '\r', '\n'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.Ordinal).ToArray();
        if (addresses.Length > 1000) throw new ArgumentException("ABB 每组最多订阅 1000 个中优先级资源。");
        if (addresses.Length == 0) return;
        var paths = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var address in addresses)
        {
            driver.Check(Options, address, PlcDataType.String, 1, 0);
            if (!address.StartsWith("RAPID/", StringComparison.Ordinal) && !address.StartsWith("IO/", StringComparison.Ordinal))
                throw new ArgumentException("ABB 事件订阅仅接受 I/O 信号与 RAPID 持久变量地址。");
            var (path, field) = Resource(address);
            paths.Add("/" + path + (field == "value" ? ";value" : ";state"), field);
        }
        subscription = new AbbSubscription(http, cookies, v2, paths, Math.Clamp(Options.TimeoutMilliseconds, 100, 60000));
    }
    protected override void Close() { subscription?.Dispose(); subscription = null; http?.Dispose(); http = null; }
    private (string Path, string Field) Resource(string a)
    {
        if (a == "STATE") return (v2 ? "rw/panel/ctrl-state" : "rw/panel/ctrlstate", "ctrlstate");
        if (a == "MODE") return ("rw/panel/opmode", "opmode");
        if (a == "EXECUTION") return ("rw/rapid/execution", "ctrlexecstate");
        var parts = a.Split('/').Select(Uri.EscapeDataString).ToArray();
        if (parts[0] == "IO") return ("rw/iosystem/signals/" + string.Join('/', parts.Skip(1)), "lvalue");
        var path = string.Join('/', parts);
        return (v2 ? "rw/rapid/symbol/" + path + "/data" : "rw/rapid/symbol/data/" + path, "value");
    }
    protected override async ValueTask<object> ReadValue(string a, PlcDataType t, int count, int offset, CancellationToken ct)
    {
        if (a == "SUBSCRIPTION") return subscription?.Status ?? "Polling";
        if (a.StartsWith("ELOG/", StringComparison.Ordinal)) return await ReadEvent(AbbEventAddress.Parse(a), ct);
        var (path, field) = Resource(a);
        var probe = subscription?.Probe("/" + path + (field == "value" ? ";value" : ";state"));
        if (probe?.FreshValue is { } cached) return ConvertValue(a, t, cached);
        var root = await GetXml(path, ct);
        string value = Field(root, field);
        probe?.Refresh(value);
        return ConvertValue(a, t, value);
    }
    private async ValueTask<XElement> GetXml(string path, CancellationToken ct)
    {
        using var response = await http!.GetAsync(path, ct);
        CheckStatus(response);
        await using var content = await response.Content.ReadAsStreamAsync(ct);
        using var reader = XmlReader.Create(content, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 262144 });
        try { return XElement.Load(reader); }
        catch (XmlException e) { throw new InvalidDataException("Malformed ABB RWS XHTML response.", e); }
    }
    private static string Field(XElement root, string field)
    {
        var span = root.Descendants().FirstOrDefault(e => e.Name.LocalName == "span" &&
            ((string?)e.Attribute("class"))?.Replace("-", "", StringComparison.Ordinal) == field);
        if (span == null) throw new PlcTagException($"ABB RWS response does not contain {field}.");
        return span.Value;
    }
    private async ValueTask<object> ReadEvent(AbbEventAddress address, CancellationToken ct)
    {
        string domain = "rw/elog/" + address.Domain.ToString(CultureInfo.InvariantCulture);
        if (address.Field == "numevts")
            return ParseScalar(Field(await GetXml(domain + "?resource=count", ct), address.Field), address.Type);

        XElement message;
        int sequence;
        if (address.Sequence is null)
        {
            // RW6 has no documented result limit. Stop consuming its response after the first event.
            string path = domain + (v2 ? "?order=lifo&limit=1" : "?order=lifo");
            using var response = await http!.GetAsync(path, HttpCompletionOption.ResponseHeadersRead, ct);
            CheckStatus(response);
            using var cancel = ct.Register(response.Dispose);
            await using var stream = await response.Content.ReadAsStreamAsync(ct);
            using var reader = XmlReader.Create(stream, new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 262144 });
            while (await reader.ReadAsync() && !(reader.NodeType == XmlNodeType.Element && reader.LocalName == "li" && reader.GetAttribute("class") == "elog-message-li")) { }
            if (reader.EOF) throw new PlcTagException("ABB 事件域当前无记录。");
            message = (XElement)await XNode.ReadFromAsync(reader, ct);
            string? title = (string?)message.Attribute("title");
            if (title == null || !title.StartsWith("/" + domain + "/", StringComparison.Ordinal) ||
                !int.TryParse(title.AsSpan(domain.Length + 2), NumberStyles.None, CultureInfo.InvariantCulture, out sequence))
                throw new InvalidDataException("Invalid ABB elog message sequence.");
        }
        else
        {
            sequence = address.Sequence.Value;
            message = await GetEventDetail(domain, sequence, address.Localized, ct);
        }
        if (address.Field == "sequence") return sequence;
        if (address.Sequence is null && address.Localized) message = await GetEventDetail(domain, sequence, true, ct);
        return ParseScalar(Field(message, address.Field), address.Type);
    }
    private ValueTask<XElement> GetEventDetail(string domain, int sequence, bool localized, CancellationToken ct) =>
        GetXml(domain + "/" + sequence.ToString(CultureInfo.InvariantCulture) + (localized ? "?lang=" + logLanguage.ToLowerInvariant() : ""), ct);
    private static object ConvertValue(string a, PlcDataType t, string value)
    {
        if (t == PlcDataType.String && a.StartsWith("RAPID/", StringComparison.Ordinal) && value.Length >= 2 && value[0] == '"' && value[^1] == '"')
            value = value[1..^1];
        return ParseScalar(value, t);
    }
    protected override async ValueTask SetValue(string a, PlcDataType t, string text, CancellationToken ct)
    {
        if (!a.StartsWith("RAPID/", StringComparison.Ordinal)) throw new PlcTagException("仅 ABB RAPID 变量支持写入。");
        string formatted;
        if (t == PlcDataType.String)
        {
            if (text.Length > 1024 || text.Any(c => char.IsControl(c) || c == '"' || c == '\\')) throw new PlcTagException("不支持该 RAPID 字符串。");
            formatted = "\"" + text + "\"";
        }
        else
        {
            object parsed = ParseScalar(text, t);
            formatted = parsed is bool b ? (b ? "TRUE" : "FALSE") : Convert.ToString(parsed, CultureInfo.InvariantCulture)!;
        }
        using var form = new FormUrlEncodedContent([new KeyValuePair<string, string>("value", formatted)]);
        if (v2) form.Headers.ContentType!.Parameters.Add(new("v", "2.0"));
        var target = Resource(a).Path + (v2 ? "?mastership=implicit" : "?action=set");
        await PlcHaWrite.BeforeSegmentAsync();
        using var result = await http!.PostAsync(target, form, ct);
        CheckStatus(result);
        if (result.StatusCode != HttpStatusCode.NoContent) throw new InvalidDataException("Unexpected ABB RAPID write acknowledgement.");
        subscription?.Invalidate("/" + Resource(a).Path + ";value");
    }
    private static void CheckStatus(HttpResponseMessage r)
    {
        if (r.IsSuccessStatusCode) return;
        if (r.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.NotFound or HttpStatusCode.Forbidden)
            throw new PlcTagException($"ABB RWS HTTP {(int)r.StatusCode} {r.ReasonPhrase}.");
        r.EnsureSuccessStatusCode();
    }
}
