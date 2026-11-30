using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.WebSockets;
using System.Xml;
using System.Xml.Linq;

namespace IPC.Gateway.NativePlcPlugins.Robots;

internal sealed class AbbSubscription : IDisposable
{
    private sealed record Entry(string? Value, long Tick);
    internal sealed record Lookup(string? FreshValue, Action<string> Refresh);
    private readonly HttpClient http;
    private readonly CookieContainer cookies;
    private readonly bool v2;
    private readonly IReadOnlyDictionary<string, string> fields;
    private readonly TimeSpan timeout;
    private readonly CancellationTokenSource stop = new();
    private readonly Task worker;
    private volatile ConcurrentDictionary<string, Entry>? live;
    private volatile string status = "Starting subscription";
    public string Status => status;

    internal AbbSubscription(HttpClient http, CookieContainer cookies, bool v2, IReadOnlyDictionary<string, string> fields, int timeoutMs)
    {
        this.http = http;
        this.cookies = cookies;
        this.v2 = v2;
        this.fields = fields;
        timeout = TimeSpan.FromMilliseconds(timeoutMs);
        worker = Run(stop.Token);
    }

    internal Lookup? Probe(string path)
    {
        var current = live;
        if (current == null || !current.TryGetValue(path, out var before)) return null;
        var fresh = Stopwatch.GetElapsedTime(before.Tick) < TimeSpan.FromSeconds(30) ? before.Value : null;
        return new(fresh, value => current.TryUpdate(path, new Entry(value, Stopwatch.GetTimestamp()), before));
    }

    internal void Invalidate(string path)
    {
        var current = live;
        if (current != null && fields.ContainsKey(path)) current[path] = new(null, Stopwatch.GetTimestamp());
    }

    private async Task Run(CancellationToken token)
    {
        while (!token.IsCancellationRequested)
        {
            try { await Listen(token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
            catch (Exception error)
            {
                status = error is HttpRequestException { StatusCode: { } code } ? $"Polling (subscription HTTP {(int)code})" : $"Polling (subscription {error.GetType().Name})";
            }
            try { await Task.Delay(TimeSpan.FromSeconds(5), token).ConfigureAwait(false); }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { return; }
        }
    }

    private async Task Listen(CancellationToken token)
    {
        using var connect = CancellationTokenSource.CreateLinkedTokenSource(token);
        connect.CancelAfter(timeout);
        var parameters = new List<KeyValuePair<string, string>>(fields.Count * 3);
        foreach (var (i, path) in fields.Keys.Index())
        {
            string index = (i + 1).ToString(CultureInfo.InvariantCulture);
            parameters.Add(new("resources", index));
            parameters.Add(new(index, path));
            parameters.Add(new(index + "-p", "1"));
        }
        using var body = new FormUrlEncodedContent(parameters);
        if (v2) body.Headers.ContentType!.Parameters.Add(new("v", "2.0"));
        using var reply = await http.PostAsync("subscription", body, connect.Token).ConfigureAwait(false);
        reply.EnsureSuccessStatusCode();
        if (reply.StatusCode != HttpStatusCode.Created) throw new InvalidDataException("Unexpected RWS subscription status.");
        string? location = reply.Headers.Location?.ToString();
        string? group = null;
        try
        {
            // The controller returns both an initial event document and a poll URI.
            // Save the group ID before decoding the document so a malformed reply can still be cleaned up.
            if (location != null) group = PollUri(location).Segments[^1];
            var current = new ConcurrentDictionary<string, Entry>(StringComparer.Ordinal);
            foreach (var field in fields.Keys) current[field] = new(null, 0);
            using var initial = await reply.Content.ReadAsStreamAsync(connect.Token).ConfigureAwait(false);
            if (reply.Content.Headers.ContentLength != 0 && (!initial.CanSeek || initial.Length != 0))
            {
                var xml = ReadXml(initial);
                location ??= xml.Descendants().FirstOrDefault(e => e.Name.LocalName == "a" && (string?)e.Attribute("rel") is "events" or "poll")?.Attribute("href")?.Value;
                Update(current, xml);
            }
            var poll = PollUri(location);
            group = poll.Segments[^1];
            using var ws = new ClientWebSocket();
            ws.Options.Proxy = null;
            ws.Options.Cookies = cookies;
            ws.Options.AddSubProtocol(v2 ? "rws_subscription" : "robapi2_subscription");
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(10);
            ws.Options.KeepAliveTimeout = TimeSpan.FromSeconds(10);
            await ws.ConnectAsync(poll, connect.Token).ConfigureAwait(false);
            live = current;
            status = $"Subscribed ({fields.Count})";
            byte[] buffer = new byte[8192];
            using var message = new MemoryStream();
            while (true)
            {
                var part = await ws.ReceiveAsync(buffer.AsMemory(), token).ConfigureAwait(false);
                if (part.MessageType != WebSocketMessageType.Text) throw new IOException("ABB subscription ended.");
                if (message.Length + part.Count > 1024 * 1024) throw new InvalidDataException("ABB subscription message exceeds 1 MiB.");
                message.Write(buffer, 0, part.Count);
                if (!part.EndOfMessage) continue;
                message.Position = 0;
                Update(current, ReadXml(message));
                message.SetLength(0);
            }
        }
        finally
        {
            live = null;
            if (group != null)
            {
                using var cleanup = new CancellationTokenSource(TimeSpan.FromMilliseconds(Math.Min(800, timeout.TotalMilliseconds)));
                try { using var deleted = await http.DeleteAsync("subscription/" + group, cleanup.Token).ConfigureAwait(false); }
                catch (Exception e) when (e is HttpRequestException or OperationCanceledException or ObjectDisposedException) { }
            }
        }
    }

    private Uri PollUri(string? location)
    {
        var origin = http.BaseAddress!;
        var wsBase = new UriBuilder(origin) { Scheme = v2 ? "wss" : "ws", Port = origin.Port }.Uri;
        if (location == null || !Uri.TryCreate(wsBase, location, out var poll) || poll.Scheme != wsBase.Scheme ||
           !string.Equals(poll.IdnHost, origin.IdnHost, StringComparison.OrdinalIgnoreCase) || poll.UserInfo.Length != 0 ||
           poll.Segments.Length != 3 || poll.Segments[1] != "poll/" || !uint.TryParse(poll.Segments[2], NumberStyles.None, CultureInfo.InvariantCulture, out _))
            throw new InvalidDataException("Invalid ABB subscription poll address.");
        return poll;
    }

    private static XElement ReadXml(Stream stream)
    {
        using var reader = XmlReader.Create(stream, new XmlReaderSettings
        { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = 1024 * 1024 });
        return XElement.Load(reader);
    }

    private void Update(ConcurrentDictionary<string, Entry> current, XElement xml)
    {
        foreach (var item in xml.Descendants().Where(x => x.Name.LocalName == "li"))
        {
            var href = item.Elements().FirstOrDefault(x => x.Name.LocalName == "a" && (string?)x.Attribute("rel") == "self")?.Attribute("href")?.Value;
            string? title = (string?)item.Attribute("title");
            string? path = null;
            if (href != null && Uri.TryCreate(http.BaseAddress, href, out var resource)) path = resource.AbsolutePath;
            // RAPID events may carry the link and the new value in two adjacent <li> elements.
            if (title != null && title.StartsWith("RAPID/", StringComparison.Ordinal))
                path = v2 ? "/rw/rapid/symbol/" + title + "/data;value" : "/rw/rapid/symbol/data/" + title + ";value";
            if (path == null || !fields.TryGetValue(path, out var field)) continue;
            var value = item.Elements().FirstOrDefault(x => x.Name.LocalName == "span" && (string?)x.Attribute("class") == field)?.Value;
            current[path] = new(value, Stopwatch.GetTimestamp());
        }
    }

    public void Dispose()
    {
        stop.Cancel();
        try { worker.GetAwaiter().GetResult(); } finally { stop.Dispose(); }
    }
}
