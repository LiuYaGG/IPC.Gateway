using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace IPC.Gateway.WebHost;

internal sealed record AiKnowledgeDocument(string Id, string Title, DateTimeOffset UpdatedAt, int ChunkCount);
internal sealed record AiKnowledgeDocumentContent(string Id, string Title, string Text, DateTimeOffset UpdatedAt, int ChunkCount);

internal sealed partial class GatewayAiKnowledge(IConfiguration configuration, ILogger<GatewayAiKnowledge> log)
{
    public const int MaxTextLength = 128 * 1024;
    public const int MaxTitleLength = 160;
    private const int MaxDocuments = 100;
    private const int MaxCorpusLength = 1024 * 1024;
    private const int MaxSerializedBytes = 6 * (MaxTextLength + MaxTitleLength) + 4096;
    private const int ChunkSize = 850;
    private static readonly HashSet<string> CommonWords = new(StringComparer.Ordinal)
    {
        "an", "and", "are", "as", "at", "be", "can", "do", "for", "from", "how", "in", "is", "it", "of", "on",
        "or", "please", "should", "the", "to", "was", "were", "what", "when", "where", "which", "why", "with"
    };
    private readonly object _gate = new();
    private readonly string _directory = ResolveDirectory(configuration);
    private readonly Dictionary<string, IndexedDocument> _documents = new(StringComparer.Ordinal);
    private readonly Dictionary<string, HashSet<Chunk>> _index = new(StringComparer.Ordinal);
    private int _corpusLength;
    private bool _loaded;

    public IReadOnlyList<AiKnowledgeDocument> List()
    {
        lock (_gate)
        {
            EnsureLoaded();
            return _documents.Values.Select(document => document.Metadata)
                .OrderByDescending(document => document.UpdatedAt).ToArray();
        }
    }

    public AiKnowledgeDocumentContent? Get(string id)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (!_documents.TryGetValue(id, out var document)) return null;
            var metadata = document.Metadata;
            return new(metadata.Id, metadata.Title, document.Text, metadata.UpdatedAt, metadata.ChunkCount);
        }
    }

    public AiKnowledgeDocument Save(string title, string text)
    {
        var stored = CreateDocument(title, text);
        var document = BuildDocument(Guid.NewGuid().ToString("N"), stored);
        lock (_gate)
        {
            EnsureLoaded();
            EnsureCapacity(stored.Text.Length, replacing: null);
            WriteDocument(document.Metadata.Id, stored, overwrite: false);
            AddDocument(document);
            return document.Metadata;
        }
    }

    public AiKnowledgeDocument? Update(string id, string title, string text)
    {
        if (!Guid.TryParseExact(id, "N", out _)) return null;
        var stored = CreateDocument(title, text);
        var document = BuildDocument(id, stored);
        lock (_gate)
        {
            EnsureLoaded();
            if (!_documents.TryGetValue(id, out var previous)) return null;
            EnsureCapacity(stored.Text.Length, previous);
            WriteDocument(id, stored, overwrite: true);
            RemoveDocument(previous);
            AddDocument(document);
            return document.Metadata;
        }
    }

    public bool Delete(string id)
    {
        lock (_gate)
        {
            EnsureLoaded();
            if (!_documents.TryGetValue(id, out var document)) return false;
            File.Delete(DocumentPath(id));
            RemoveDocument(document);
            return true;
        }
    }

    public IReadOnlyList<AiEvidence> Search(string text, int limit)
    {
        if (string.IsNullOrWhiteSpace(text) || limit <= 0) return [];
        var terms = Terms(text[..Math.Min(text.Length, 4096)], limit: 160);
        terms.ExceptWith(CommonWords);
        if (terms.Count == 0) return [];
        bool singleHanOnly = terms.All(term => term.StartsWith("c:", StringComparison.Ordinal));
        lock (_gate)
        {
            EnsureLoaded();
            var scores = new Dictionary<Chunk, double>();
            var matchingPassages = new HashSet<Chunk>();
            foreach (string term in terms)
            {
                if (!_index.TryGetValue(term, out var posting)) continue;
                // Narrower matches contribute more, especially CJK bigrams.
                bool singleHan = term.StartsWith("c:", StringComparison.Ordinal);
                double weight = (singleHan ? 0.2 : 1.0) / Math.Sqrt(posting.Count);
                foreach (var chunk in posting)
                {
                    if (!singleHan || singleHanOnly) matchingPassages.Add(chunk);
                    scores[chunk] = scores.GetValueOrDefault(chunk) + weight;
                }
            }
            return scores.Where(entry => matchingPassages.Contains(entry.Key))
                .OrderByDescending(entry => entry.Value).ThenBy(entry => entry.Key.Document.Id, StringComparer.Ordinal)
                .ThenBy(entry => entry.Key.Number).Take(Math.Min(limit, 16))
                .Select(entry =>
                {
                    var chunk = entry.Key;
                    return new AiEvidence("knowledge", chunk.Document.Title, $"{chunk.Document.Id}:{chunk.Number}",
                        chunk.Document.UpdatedAt, Path: $"L{chunk.FirstLine}–L{chunk.LastLine}", Text: chunk.Text);
                }).ToArray();
        }
    }

    private void EnsureLoaded()
    {
        if (_loaded) return;
        if (Directory.Exists(_directory))
        {
            foreach (string path in Directory.EnumerateFiles(_directory, "*.json"))
            {
                if (_documents.Count == MaxDocuments) break;
                string name = Path.GetFileNameWithoutExtension(path);
                if (!Guid.TryParseExact(name, "N", out _)) continue;
                try
                {
                    var info = new FileInfo(path);
                    if (info.Length > MaxSerializedBytes || (info.Attributes & FileAttributes.ReparsePoint) != 0) continue;
                    using var stream = File.OpenRead(path);
                    var document = JsonSerializer.Deserialize<StoredDocument>(stream);
                    if (document?.Title is { Length: > 0 and <= MaxTitleLength } &&
                        document.Text is { Length: > 0 and <= MaxTextLength } && !_documents.ContainsKey(name))
                    {
                        EnsureCapacity(document.Text.Length, replacing: null);
                        AddDocument(BuildDocument(name, document));
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or GatewayAiException)
                {
                    log.LogWarning(ex, "Could not read local AI knowledge document {DocumentId}.", name);
                }
            }
        }
        _loaded = true;
    }

    private void AddDocument(IndexedDocument document)
    {
        _documents.Add(document.Metadata.Id, document);
        _corpusLength += document.Text.Length;
        foreach (var chunk in document.Chunks)
        {
            foreach (string term in chunk.Terms)
            {
                if (!_index.TryGetValue(term, out var posting)) _index[term] = posting = new();
                posting.Add(chunk);
            }
        }
    }

    private void RemoveDocument(IndexedDocument document)
    {
        foreach (var chunk in document.Chunks)
        {
            foreach (string term in chunk.Terms)
            {
                var posting = _index[term];
                posting.Remove(chunk);
                if (posting.Count == 0) _index.Remove(term);
            }
        }
        _documents.Remove(document.Metadata.Id);
        _corpusLength -= document.Text.Length;
    }

    private void EnsureCapacity(int textLength, IndexedDocument? replacing)
    {
        if ((replacing == null && _documents.Count >= MaxDocuments) ||
            _corpusLength - (replacing?.Text.Length ?? 0) + textLength > MaxCorpusLength)
            throw new GatewayAiException("AI_KNOWLEDGE_FULL", "The local knowledge base has reached its storage limit.", 409);
    }

    private static StoredDocument CreateDocument(string title, string text)
    {
        if (string.IsNullOrWhiteSpace(title) || title.Length > MaxTitleLength || title.Any(char.IsControl) ||
            string.IsNullOrWhiteSpace(text) || text.Length > MaxTextLength || text.Contains('\0'))
            throw new GatewayAiException("AI_KNOWLEDGE_INVALID", "A document requires a valid title and non-empty text within the size limits.");
        return new(title.Trim(), text.TrimStart('\uFEFF'), DateTimeOffset.UtcNow);
    }

    private void WriteDocument(string id, StoredDocument stored, bool overwrite)
    {
        Directory.CreateDirectory(_directory);
        string temporary = Path.Combine(_directory, Guid.NewGuid().ToString("N") + ".tmp");
        try
        {
            var options = new FileStreamOptions { Mode = FileMode.CreateNew, Access = FileAccess.Write, Share = FileShare.None };
            if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            using (var stream = new FileStream(temporary, options))
            {
                JsonSerializer.Serialize(stream, stored);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, DocumentPath(id), overwrite);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private string DocumentPath(string id) => Path.Combine(_directory, id + ".json");

    private static IndexedDocument BuildDocument(string id, StoredDocument stored)
    {
        string text = stored.Text.ReplaceLineEndings("\n");
        var passages = new List<(int First, int Last, string Text)>();
        int start = 0, line = 1;
        while (start < text.Length)
        {
            int end = Math.Min(start + ChunkSize, text.Length);
            if (end < text.Length)
            {
                int newline = text.LastIndexOf('\n', end - 1, end - start);
                if (newline - start >= ChunkSize / 2) end = newline + 1;
                else if (char.IsHighSurrogate(text[end - 1])) end--;
            }
            var span = text.AsSpan(start, end - start);
            int nextLine = line + span.Count('\n');
            if (!span.Trim().IsEmpty)
                passages.Add((line, nextLine - (span[^1] == '\n' ? 1 : 0), span.Trim().ToString()));
            line = nextLine;
            start = end;
        }
        if (passages.Count == 0) throw new GatewayAiException("AI_KNOWLEDGE_INVALID", "The document contains no text.");
        var metadata = new AiKnowledgeDocument(id, stored.Title, stored.UpdatedAt, passages.Count);
        // Check the whole document before indexing. A secret body can span chunks that contain no identifying marker.
        if (ContainsProtectedMaterial(stored.Title) || ContainsProtectedMaterial(text))
            return new IndexedDocument(metadata, stored.Text, []);

        var titleTerms = Terms(stored.Title);
        var chunks = passages.Select((part, i) =>
        {
            var terms = Terms(part.Text);
            terms.UnionWith(titleTerms);
            return new Chunk(metadata, i + 1, part.First, part.Last, part.Text, terms);
        }).ToArray();
        return new IndexedDocument(metadata, stored.Text, chunks);
    }

    internal static bool ContainsProtectedMaterial(string value) =>
        ProtectedAssignment().IsMatch(value) || GatewayAiModelData.CleanText(value) != value;

    [GeneratedRegex("""(?<![\w-])["']?(?:password(?:hash|salt)?|passphrase|client[_ -]?secret|secret[_ -]?access[_ -]?key|access[_ -]?key[_ -]?id|private[_ -]?key(?:pem)?|trusted[_ -]?public[_ -]?key(?:pem)?|api[_ -]?key|(?:access|session|refresh)[_ -]?token|token[_ -]?hash|connection[_ -]?string|authorization|cookie|signature(?:value|base64)?|certificate(?:pem|data)|密码|私钥|令牌|签名内容|证书内容)["']?[ \t]*[:=：]""",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ProtectedAssignment();

    private static HashSet<string> Terms(string text, int limit = int.MaxValue)
    {
        var terms = new HashSet<string>(StringComparer.Ordinal);
        var word = new StringBuilder();
        Rune? previousHan = null;
        foreach (Rune value in text.EnumerateRunes())
        {
            bool han = value.Value is >= 0x3400 and <= 0x9FFF or >= 0xF900 and <= 0xFAFF or >= 0x20000 and <= 0x323AF;
            if (han || !Rune.IsLetterOrDigit(value))
            {
                if (word.Length > 1) terms.Add(word.ToString());
                word.Clear();
            }
            if (han)
            {
                terms.Add("c:" + value);
                if (previousHan is { } prior) terms.Add("b:" + prior.ToString() + value);
                previousHan = value;
            }
            else
            {
                previousHan = null;
                if (Rune.IsLetterOrDigit(value) && word.Length < 64) word.Append(Rune.ToLowerInvariant(value));
            }
            if (terms.Count >= limit) return terms;
        }
        if (word.Length > 1) terms.Add(word.ToString());
        return terms;
    }

    private static string ResolveDirectory(IConfiguration configuration)
    {
        string? configured = configuration["Gateway:Ai:KnowledgeDirectory"];
        if (!string.IsNullOrWhiteSpace(configured))
            return Path.GetFullPath(configured.Trim().Replace('\\', Path.DirectorySeparatorChar), AppContext.BaseDirectory);
        string? history = configuration["Gateway:History:Directory"];
        string historyPath = Path.GetFullPath(string.IsNullOrWhiteSpace(history) ? "Data/History" :
            history.Trim().Replace('\\', Path.DirectorySeparatorChar), AppContext.BaseDirectory);
        string root = Path.GetDirectoryName(Path.TrimEndingDirectorySeparator(historyPath)) ?? AppContext.BaseDirectory;
        return Path.Combine(root, "Ai", "Knowledge");
    }

    private sealed record StoredDocument(string Title, string Text, DateTimeOffset UpdatedAt);
    private sealed record IndexedDocument(AiKnowledgeDocument Metadata, string Text, Chunk[] Chunks);
    private sealed class Chunk(AiKnowledgeDocument document, int number, int firstLine, int lastLine, string text, HashSet<string> terms)
    {
        public AiKnowledgeDocument Document { get; } = document;
        public int Number { get; } = number;
        public int FirstLine { get; } = firstLine;
        public int LastLine { get; } = lastLine;
        public string Text { get; } = text;
        public HashSet<string> Terms { get; } = terms;
    }
}
