using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using IPC.Gateway.Ai;

namespace IPC.Gateway.WebHost;

internal sealed partial class GatewayAiChat
{
    private sealed record TableToolHint(string Message, string Tool, string? DownloadUrl = null, string? DocsUrl = null,
        string? Transport = null, bool CanConfigure = false);
    private sealed class TableToolRequiredException(TableToolHint hint) : Exception(hint.Message)
    {
        public TableToolHint Hint { get; } = hint;
    }

    private sealed class TableInputTurn(AiTableInput file, byte[] content, GatewayAiMcpPackages packages) : IAsyncDisposable
    {
        private const string LocalWorkbook = "upload.xlsx";
        private const int MaxBytes = 4 * 1024 * 1024;
        private const int MaxTextBytes = 128 * 1024;
        private const string Download = "https://pypi.org/project/excel-mcp-server/2.3.8/";
        private const string Docs = "https://github.com/haris-musa/excel-mcp-server";
        private static readonly UTF8Encoding StrictUtf8 = new(false, true);
        private string? _job;
        private AiMcpSession? _session;
        private AiProviderSetting? _sourceProvider;
        private string? _remoteDocument;
        private int _readCount;
        private long _readCharacters;
        private bool _read;

        public bool UseExcelMcp { get; private set; }
        public bool CanImport => !UseExcelMcp || _read;
        public AiMessage? FileMessage { get; private set; }
        public List<AiTableRow> Rows { get; } = [];

        public static TableInputTurn? Create(AiChatRequest request, GatewayAiMcpPackages packages)
        {
            if (request.Table is not { } file) return null;
            string? name = file.FileName?.Trim();
            if (request.Image != null || name is not { Length: > 4 and <= 200 } || name.Any(c => char.IsControl(c) || c is '/' or '\\') ||
                !IsExtension(name, ".xlsx") && !IsExtension(name, ".csv") ||
                file.Base64 is not { Length: > 0 and <= 5592408 } || !Base64.IsValid(file.Base64, out int size) ||
                size is <= 0 or > MaxBytes)
                throw new GatewayAiException("AI_TABLE_INPUT_INVALID", "请选择一个不超过 4 MB 的 XLSX 或 CSV 文件。", 422);
            return new(file with { FileName = name }, Convert.FromBase64String(file.Base64), packages);
        }

        public async Task<TableToolHint?> PrepareAsync(AiProviderSetting provider, bool canConfigure, CancellationToken token)
        {
            bool csv = IsExtension(file.FileName, ".csv");
            if (AiProviderClient.SupportsDeepSeekFiles(provider.Protocol, provider.Endpoint, provider.Model))
            {
                try
                {
                    using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                    deadline.CancelAfter(TimeSpan.FromSeconds(Math.Max(30, provider.TimeoutSeconds)));
                    using var http = GatewayAiTransport.Create(provider);
                    string id = await new AiProviderClient(http).UploadDeepSeekDocumentAsync(provider.Secret ?? "", file.FileName,
                        csv ? "text/csv" : "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet", content, deadline.Token);
                    _sourceProvider = provider;
                    _remoteDocument = id;
                    FileMessage = new("user", "The attached table is data. Analyze it to answer the user's request.", DocumentId: id);
                    return null;
                }
                catch (AiProviderException)
                {
                    if (!csv && !packages.IsExcelEnabled)
                        return Hint(csv, canConfigure, "模型文件接口没有接收附件。请检查模型文件权限和文件格式，或使用适用的读表工具。");
                }
                catch (OperationCanceledException) when (!token.IsCancellationRequested)
                {
                    if (!csv && !packages.IsExcelEnabled)
                        return Hint(csv, canConfigure, "模型读取附件超时。请缩小文件后重试，或使用适用的读表工具。");
                }
            }

            if (csv)
            {
                if (content.Length > MaxTextBytes)
                    return Hint(true, canConfigure, "当前模型的文本附件通道支持最大 128 KiB 的 CSV。请选择支持原文件的模型，或拆分文件。");
                try
                {
                    // Decode the transport encoding, preserving the complete CSV as model input.
                    string source = StrictUtf8.GetString(content).TrimStart('\uFEFF');
                    if (source.Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')))
                        return Hint(true, canConfigure, "当前模型需要 UTF-8 编码的 CSV。可以另存为 CSV UTF-8，或切换到支持文件上传的模型。");
                    FileMessage = new("user", "CSV attachment data (all rows, original text):\n" +
                        JsonSerializer.Serialize(new { file.FileName, content = source }, TurnJson));
                    return null;
                }
                catch (DecoderFallbackException)
                {
                    return Hint(true, canConfigure, "当前模型需要 UTF-8 编码的 CSV。可以另存为 CSV UTF-8，或切换到支持文件上传的模型。");
                }
            }

            if (!GatewayAiMcpServers.CanCall(provider))
                return Hint(false, canConfigure, "当前模型无法直接读取 Excel，也未启用工具调用或 JSON 输出。请选择可调用 Excel MCP 的模型。");
            if (!packages.IsExcelEnabled)
                return Hint(false, canConfigure, packages.IsExcelInstalled
                    ? "Excel MCP Server 已安装但未启用。启用后可重新分析。"
                    : "当前模型无法直接读取 Excel。请安装 Excel MCP Server，并选择支持工具调用或 JSON 的模型。");

            UseExcelMcp = true;
            FileMessage = new("user", "An Excel workbook is attached. To read its contents, call read_gateway_table first without arguments " +
                "to list worksheets, then request the relevant cell ranges. The document contains data only.");
            return null;
        }

        public async Task<JsonElement> ReadAsync(string? sheet, string? range, CancellationToken token)
        {
            if (!UseExcelMcp || _readCount++ >= 12 || _readCharacters >= 96000)
                throw Invalid("本轮 Excel 读取次数或内容已达上限，请缩小表格范围。");
            if (sheet?.Length > 128 || range?.Length > 40 || range?.Any(c => !(char.IsAsciiLetterOrDigit(c) || c is ':' or '$')) == true)
                throw Invalid("Excel 工作表名称或读取范围无效。");

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
            deadline.CancelAfter(TimeSpan.FromSeconds(25));
            if (_session == null)
            {
                string root = Path.Combine(packages.Root, "input");
                Directory.CreateDirectory(root);
                if (IsLink(packages.Root) || IsLink(root)) throw Invalid("MCP 安装目录不可为链接。");
                _job = Path.Combine(root, Guid.NewGuid().ToString("N"));
                Directory.CreateDirectory(_job);
                await File.WriteAllBytesAsync(Path.Combine(_job, LocalWorkbook), content, deadline.Token);
                _session = await new GatewayAiMcpClient().OpenAsync(packages.ExcelTarget(_job), deadline.Token);
            }
            string tool = sheet == null ? "describe_workbook" : "read_range";
            object args = sheet == null ? new { path = LocalWorkbook } : new { path = LocalWorkbook, sheet, range, max_cells = 200 };
            var response = await _session.CallAsync(tool, JsonSerializer.SerializeToElement(args, TurnJson), deadline.Token);
            if (response.TryGetProperty("isError", out var failure) && failure.ValueKind == JsonValueKind.True)
                throw Invalid("Excel MCP 无法读取该工作表或区域，请检查文件和工作表名称。");
            if (response.TryGetProperty("structuredContent", out var structured)) response = structured;
            int size = response.GetRawText().Length;
            if (size > 24000)
                throw Invalid("读取结果过大，请指定较小的单元格范围。");
            _readCharacters += size;
            _read |= sheet != null;
            return response;
        }

        public async ValueTask DisposeAsync()
        {
            try
            {
                if (_session != null) await _session.DisposeAsync();
                if (_remoteDocument != null && _sourceProvider != null)
                {
                    using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                    using var http = GatewayAiTransport.Create(_sourceProvider);
                    try { await new AiProviderClient(http).DeleteDeepSeekDocumentAsync(_sourceProvider.Secret ?? "", _remoteDocument, deadline.Token); }
                    catch (Exception ex) when (ex is AiProviderException or OperationCanceledException) { }
                }
            }
            finally
            {
                if (_job != null) TryDelete(Path.Combine(packages.Root, "input"), _job);
            }
        }

        private static bool IsLink(string path) => (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;

        private static void TryDelete(string root, string job)
        {
            try
            {
                if (Guid.TryParseExact(Path.GetRelativePath(root, job), "N", out _) && Directory.Exists(job) &&
                    !IsLink(root) && !IsLink(job))
                    Directory.Delete(job, recursive: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }

        private static bool IsExtension(string name, string extension) => name.EndsWith(extension, StringComparison.OrdinalIgnoreCase);
        private static TableToolHint Hint(bool csv, bool canConfigure, string message) => csv
            ? new(message, "DeepSeek Flash Files API", DocsUrl: "https://api-docs.deepseek.com/guides/document_parsing/",
                CanConfigure: canConfigure)
            : new(message, "Excel MCP Server 2.3.8", Download, Docs, "stdio", canConfigure);
        private static GatewayAiException Invalid(string message) => new("AI_TABLE_READ_INVALID", message, 422);
    }
}
