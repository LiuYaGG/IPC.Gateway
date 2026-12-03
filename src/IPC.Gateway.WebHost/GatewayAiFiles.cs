using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Channels;
using IPC.Gateway.Core.Infrastructure.Persistence;
using IPC.Gateway.HighAvailability;

namespace IPC.Gateway.WebHost;

internal sealed class GatewayAiFiles(IServiceProvider services, GatewayAiFileGenerators generators, GatewayAiMcpExcel mcpExcel, GatewayHaClient ha,
    TimeProvider clock, ILogger<GatewayAiFiles> log) : BackgroundService
{
    internal sealed record Batch(string Owner, string Session, string Stamp, ClaimsPrincipal User, long Epoch, AiFilePlan Plan,
        IReadOnlyDictionary<string, AiFileFormat> Formats, int MaxMinutes, TimeZoneInfo Zone, bool English, AiFileAttachment[] Items);
    private sealed record Live(Batch Batch, AiFileAttachment Item);
    private readonly Channel<Batch> _queue = Channel.CreateUnbounded<Batch>(new() { SingleReader = true });
    private readonly SemaphoreSlim _slots = new(6, 6);
    private readonly SemaphoreSlim _downloads = new(3, 3);
    private readonly ConcurrentDictionary<string, Live> _live = new();
    private GatewayAiArchive Archive => services.GetRequiredService<GatewayAiArchive>();
    private static JsonSerializerOptions Json => GatewayAiFileGenerators.Json;

    public Batch Reserve(ClaimsPrincipal user, string owner, string session, AiFilePlan plan,
        IReadOnlyDictionary<string, AiFileFormat> formats, int maxMinutes, string? zoneId, bool english)
    {
        if (!AiFilePlan.Allowed(user)) throw Forbidden();
        TimeZoneInfo zone = TimeZoneInfo.Local;
        if (!string.IsNullOrWhiteSpace(zoneId) && !TimeZoneInfo.TryFindSystemTimeZoneById(zoneId, out zone!))
            throw new GatewayAiException("AI_FILE_ZONE", "客户端时区无效。", 422);
        string stem = string.Concat(plan.Title.Where(c => c >= ' ' && !"<>:\"/\\|?*".Contains(c))).Trim(' ', '.');
        if (stem.Length == 0) stem = plan.Source;
        if (System.Text.RegularExpressions.Regex.IsMatch(stem, @"^(CON|PRN|AUX|NUL|COM[0-9]|LPT[0-9])(?:\.|$)",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase)) stem = "_" + stem;
        var expires = clock.GetUtcNow().AddDays(7);
        var items = plan.Formats.Select(name => new AiFileAttachment(Guid.NewGuid().ToString("N"), stem + "." + name, name,
            formats[name].MimeType, "queued", expires)).ToArray();
        var batch = new Batch(GatewayAiConversationStore.Hash(owner), session, GatewayAiAccess.ReplayStamp(user),
            new ClaimsPrincipal(user.Identities.Select(i => new ClaimsIdentity(i))), ha.Epoch, plan, formats, maxMinutes, zone, english, items);
        if (!_slots.Wait(0)) throw new GatewayAiException("AI_FILE_BUSY", "文件生成队列已满，请稍后重试。", 429);
        foreach (var item in items) _live[item.Id] = new(batch, item);
        return batch;
    }

    public void Commit(Batch batch)
    {
        if (!_queue.Writer.TryWrite(batch)) Discard(batch);
    }

    public void Discard(Batch batch)
    {
        foreach (var item in batch.Items) _live.TryRemove(item.Id, out _);
        _slots.Release();
    }

    public AiFileAttachment ForMessage(ClaimsPrincipal user, string owner, AiFileAttachment saved)
    {
        if (saved.ExpiresAt <= clock.GetUtcNow()) return saved with { Status = "expired", HasPreview = false };
        try { return Status(user, owner, saved.Id); }
        catch (GatewayAiException e) when (e.Code == "AI_FILE_NOT_FOUND")
        { return saved with { Status = "failed", Error = "文件生成已中断，请重新生成。", HasPreview = false }; }
        catch (GatewayAiException e) when (e.Code == "AI_FILE_EXPIRED")
        { return saved with { Status = "expired", HasPreview = false }; }
    }

    public AiFileAttachment Status(ClaimsPrincipal user, string owner, string id)
    {
        Validate(user, id);
        if (_live.TryGetValue(id, out var live) && live.Batch.Owner == GatewayAiConversationStore.Hash(owner) &&
            live.Batch.Stamp == GatewayAiAccess.ReplayStamp(user) && ha.BusinessReady && live.Batch.Epoch == ha.Epoch)
            return live.Item;
        return Stored(user, owner, id, false).Item;
    }

    public async Task DownloadAsync(HttpContext context, string owner, string id)
    {
        Validate(context.User, id);
        if (!_downloads.Wait(0))
        {
            context.Response.Headers.RetryAfter = "2";
            throw new GatewayAiException("AI_FILE_DOWNLOAD_BUSY", "附件下载繁忙，请稍后重试。", 429);
        }
        try
        {
            var (item, _) = Stored(context.User, owner, id, false);
            if (item.Status != "ready" || !item.SizeBytes.HasValue) throw Missing();
            byte[] content = Archive.ReadContent(GatewayAiConversationStore.Hash(owner), id, item.SizeBytes.Value, context.RequestAborted);
            context.Response.Headers.CacheControl = "private, no-store";
            context.Response.Headers.XContentTypeOptions = "nosniff";
            await Results.File(content, item.MimeType, item.FileName).ExecuteAsync(context);
        }
        finally { _downloads.Release(); }
    }
    public JsonElement Preview(ClaimsPrincipal user, string owner, string id)
    {
        var (item, file) = Stored(user, owner, id, true);
        if (item.Status != "ready" || file.Preview == null) throw Missing();
        return JsonSerializer.Deserialize<JsonElement>(file.Preview, Json);
    }

    private (AiFileAttachment Item, AiArchiveFile Record) Stored(ClaimsPrincipal user, string owner, string id, bool preview)
    {
        Validate(user, id);
        var file = Archive.FileInfo(GatewayAiConversationStore.Hash(owner), id, preview) ?? throw Missing();
        if (file.AccessStamp != GatewayAiAccess.ReplayStamp(user)) throw Forbidden();
        var item = JsonSerializer.Deserialize<AiFileAttachment>(file.Metadata, Json) ?? throw Missing();
        if (item.ExpiresAt <= clock.GetUtcNow()) throw new GatewayAiException("AI_FILE_EXPIRED", "文件已过期，请重新生成。", 410);
        return (item, file);
    }
    private static void Validate(ClaimsPrincipal user, string id)
    {
        if (!AiFilePlan.Allowed(user)) throw Forbidden();
        if (!Guid.TryParseExact(id, "N", out _)) throw Missing();
    }
    private static GatewayAiException Missing() => new("AI_FILE_NOT_FOUND", "未找到此附件，生成中断时请重新生成。", 404);
    private static GatewayAiException Forbidden() => new("AI_FILE_FORBIDDEN", "当前账号没有查看或导出此文件的权限。", 403);

    protected override async Task ExecuteAsync(CancellationToken stop)
    {
        var maintenance = MaintainAsync(stop);
        try
        {
            await foreach (var batch in _queue.Reader.ReadAllAsync(stop))
            {
                try { await ProcessAsync(batch, stop); }
                catch (Exception ex) when (!stop.IsCancellationRequested) { log.LogWarning(ex, "AI export batch stopped."); }
                finally { Discard(batch); }
            }
        }
        finally { _queue.Writer.TryComplete(); await maintenance; }
    }

    private async Task MaintainAsync(CancellationToken stop)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        var next = DateTimeOffset.MinValue;
        while (await timer.WaitForNextTickAsync(stop))
        {
            if (!ha.BusinessReady || clock.GetUtcNow() < next) continue;
            try
            {
                services.GetRequiredService<GatewayAiConversationStore>().ImportLegacyFiles(stop);
                Archive.PurgeExpired(clock.GetUtcNow().ToUnixTimeMilliseconds());
                next = clock.GetUtcNow().AddMinutes(15);
            }
            catch (Exception ex) when (!stop.IsCancellationRequested) { log.LogWarning(ex, "AI archive maintenance will retry."); }
        }
    }

    private async Task ProcessAsync(Batch batch, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        var ct = timeout.Token;
        async Task Monitor()
        {
            try
            {
                while (!ct.IsCancellationRequested && ha.BusinessReady && ha.Epoch == batch.Epoch) await Task.Delay(300, ct);
                await timeout.CancelAsync();
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        }
        var monitor = Monitor();
        var remaining = batch.Items.ToList();
        try
        {
            ct.ThrowIfCancellationRequested();
            var plan = batch.Plan;
            foreach (var item in batch.Items) _live[item.Id] = new(batch, item with { Status = "running" });
            var source = services.GetRequiredService<GatewayAiFileData>();
            var data = await source.ReadAsync(batch.User, plan.Source, plan.Paths, plan.From, plan.To, batch.MaxMinutes, ct);
            foreach (var item in batch.Items)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var charts = item.Format switch { "csv" => [], "png" => plan.Charts.Take(1).ToArray(), _ => plan.Charts };
                    var report = GatewayAiFileData.Build(data, plan.Source, item.Format, plan.Title, charts, plan.GroupBy,
                        batch.Zone, batch.English, ct, plan.Columns, plan.Aggregation, item.Format == "xlsx" && plan.SheetLayout == "per-tag");
                    using var content = new MemoryStream();
                    var format = batch.Formats[item.Format];
                    if (format.UseMcp)
                        await mcpExcel.RenderAsync(report.Document, content, ct);
                    else
                        await generators.RenderAsync(format, report.Document, content, ct);
                    byte[]? preview = report.Preview == null ? null : JsonSerializer.SerializeToUtf8Bytes(report.Preview, Json);
                    var ready = item with { Status = "ready", SizeBytes = content.Length, HasPreview = preview != null };
                    content.Position = 0;
                    Store(ready, preview, content, ct);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested && ex is GatewayAiException or IOException or InvalidDataException)
                {
                    log.LogWarning(ex, "Could not generate AI attachment {Format}.", item.Format);
                    Store(item with { Status = "failed", Error = ErrorMessage(ex) }, null, null, ct);
                }
                remaining.Remove(item);
            }
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "AI export failed for session {SessionId}.", batch.Session);
            if (!stop.IsCancellationRequested && ha.BusinessReady && ha.Epoch == batch.Epoch)
            {
                string message = ErrorMessage(ex);
                foreach (var item in remaining) Store(item with { Status = "failed", Error = message }, null, null, stop);
            }
        }
        finally { await timeout.CancelAsync(); await monitor; }

        void Store(AiFileAttachment item, byte[]? preview, Stream? file, CancellationToken token)
        {
            if (!ha.BusinessReady || ha.Epoch != batch.Epoch) throw new InvalidOperationException("HA_NOT_ACTIVE");
            Archive.StoreFile(item.Id, batch.Owner, batch.Session, batch.Stamp, item.ExpiresAt.ToUnixTimeMilliseconds(),
                JsonSerializer.SerializeToUtf8Bytes(item, Json), preview, file, token);
            _live[item.Id] = new(batch, item);
        }
    }

    private static string ErrorMessage(Exception ex) => ex switch
    {
        GatewayAiException fault => fault.Message,
        OperationCanceledException => "文件生成超时，请缩小时间范围后重试。",
        InvalidDataException { Message: "AI_FILE_QUOTA" } => "附件存储已满，请删除不需要的会话或稍后重试。",
        InvalidDataException { Message: "AI_FILE_SIZE" } => "文件超过大小上限，请缩小导出范围。",
        _ => "文件生成失败，请检查图表条件和生成器状态后重试。"
    };
}
