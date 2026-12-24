using System.Text.RegularExpressions;
using ElectroFlow.App.Services.AI.Models;
using ElectroFlow.App.Services.AI.Security;

namespace ElectroFlow.App.Services.AI.Context;

/// <summary>
/// Local datasheet and technical document ingestion, indexing, and passage retrieval service.
/// Retrieved text is strictly marked as untrusted reference evidence.
/// </summary>
public sealed partial class AiDocumentService
{
    private readonly object _sync = new();
    private readonly List<ImportedDocumentInfo> _documents = [];
    private readonly List<IndexedChunk> _chunks = [];

    private sealed record IndexedChunk(
        ImportedDocumentChunk Chunk,
        Dictionary<string, int> TermFrequencies,
        string LowerText);

    [GeneratedRegex(@"[a-z0-9_.\-+]+", RegexOptions.IgnoreCase)]
    private static partial Regex TokenRegex();

    public IReadOnlyList<ImportedDocumentInfo> ListDocuments()
    {
        lock (_sync)
            return _documents.ToList();
    }

    public ImportedDocumentInfo ImportFile(string filePath)
    {
        if (!AiExecutionPolicy.IsSafeUserDocumentPath(filePath, out string? error))
            throw new InvalidOperationException(error ?? "Invalid documentation file path.");

        string fullPath = Path.GetFullPath(filePath);
        string fileName = Path.GetFileName(fullPath);
        string ext = Path.GetExtension(fullPath).TrimStart('.').ToUpperInvariant();
        string docId = Guid.NewGuid().ToString("N")[..8];

        var pages = PdfTextExtractor.ExtractPages(fullPath);
        var newChunks = new List<IndexedChunk>();
        int chunkCounter = 0;

        foreach (var page in pages)
        {
            if (string.IsNullOrWhiteSpace(page.Text)) continue;
            foreach (string slice in ChunkPageText(page.Text, maxChars: 850, overlap: 120))
            {
                var chunk = new ImportedDocumentChunk(docId, fileName, page.PageNumber, chunkCounter++, slice);
                var tf = ComputeTermFreq(slice);
                newChunks.Add(new IndexedChunk(chunk, tf, slice.ToLowerInvariant()));
            }
        }

        if (newChunks.Count == 0)
            throw new InvalidOperationException($"No extractable text was found inside '{fileName}'.");

        var info = new ImportedDocumentInfo(
            docId,
            fileName,
            fullPath,
            ext,
            pages.Count,
            newChunks.Count,
            DateTimeOffset.UtcNow);

        lock (_sync)
        {
            _documents.RemoveAll(d => string.Equals(d.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));
            var staleDocIds = _chunks.Where(c => string.Equals(c.Chunk.FileName, fileName, StringComparison.OrdinalIgnoreCase))
                                     .Select(c => c.Chunk.DocumentId)
                                     .ToHashSet(StringComparer.Ordinal);
            if (staleDocIds.Count > 0)
                _chunks.RemoveAll(c => staleDocIds.Contains(c.Chunk.DocumentId));

            _documents.Add(info);
            _chunks.AddRange(newChunks);
        }

        return info;
    }

    public ImportedDocumentInfo ImportTextContent(string title, string text, int pageNumber = 1)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentException.ThrowIfNullOrWhiteSpace(text);

        string docId = Guid.NewGuid().ToString("N")[..8];
        var newChunks = new List<IndexedChunk>();
        int idx = 0;
        foreach (string slice in ChunkPageText(text.Trim(), 850, 120))
        {
            var chunk = new ImportedDocumentChunk(docId, title.Trim(), pageNumber, idx++, slice);
            newChunks.Add(new IndexedChunk(chunk, ComputeTermFreq(slice), slice.ToLowerInvariant()));
        }

        var info = new ImportedDocumentInfo(docId, title.Trim(), "(in-memory)", "TEXT", 1, newChunks.Count, DateTimeOffset.UtcNow);
        lock (_sync)
        {
            _documents.Add(info);
            _chunks.AddRange(newChunks);
        }
        return info;
    }

    public bool RemoveDocument(string documentId)
    {
        lock (_sync)
        {
            int removed = _documents.RemoveAll(d => string.Equals(d.DocumentId, documentId, StringComparison.OrdinalIgnoreCase));
            _chunks.RemoveAll(c => string.Equals(c.Chunk.DocumentId, documentId, StringComparison.OrdinalIgnoreCase));
            return removed > 0;
        }
    }

    public void Clear()
    {
        lock (_sync)
        {
            _documents.Clear();
            _chunks.Clear();
        }
    }

    public IReadOnlyList<DocumentSearchHit> Search(string query, int maxResults = 6, string? documentId = null)
    {
        if (string.IsNullOrWhiteSpace(query)) return [];

        var queryTerms = Tokenize(query).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (queryTerms.Count == 0) return [];
        string lowerQuery = query.Trim().ToLowerInvariant();

        List<IndexedChunk> snapshot;
        lock (_sync)
        {
            snapshot = string.IsNullOrWhiteSpace(documentId)
                ? _chunks.ToList()
                : _chunks.Where(c => string.Equals(c.Chunk.DocumentId, documentId, StringComparison.OrdinalIgnoreCase)).ToList();
        }

        if (snapshot.Count == 0) return [];

        int totalDocs = snapshot.Count;
        var hits = new List<DocumentSearchHit>();

        foreach (var item in snapshot)
        {
            double score = 0;
            foreach (var term in queryTerms)
            {
                if (item.TermFrequencies.TryGetValue(term, out int tf))
                {
                    int df = snapshot.Count(c => c.TermFrequencies.ContainsKey(term));
                    double idf = Math.Log(1.0 + (totalDocs - df + 0.5) / (df + 0.5));
                    score += (1.0 + Math.Log(tf)) * Math.Max(0.4, idf);
                }
                else if (item.LowerText.Contains(term, StringComparison.Ordinal))
                {
                    score += 0.45;
                }
            }

            if (item.LowerText.Contains(lowerQuery, StringComparison.Ordinal))
                score += 2.5;

            if (score > 0.0)
            {
                hits.Add(new DocumentSearchHit(
                    item.Chunk.DocumentId,
                    item.Chunk.FileName,
                    item.Chunk.PageNumber,
                    item.Chunk.ChunkIndex,
                    Math.Round(score, 3),
                    item.Chunk.Text));
            }
        }

        return hits
            .OrderByDescending(h => h.Score)
            .ThenBy(h => h.PageNumber)
            .Take(Math.Clamp(maxResults, 1, 20))
            .ToList();
    }

    public IReadOnlyList<DocumentSearchHit> GetPassagesByPage(string documentIdOrFileName, int pageNumber)
    {
        lock (_sync)
        {
            return _chunks
                .Where(c =>
                    (string.Equals(c.Chunk.DocumentId, documentIdOrFileName, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(c.Chunk.FileName, documentIdOrFileName, StringComparison.OrdinalIgnoreCase)) &&
                    c.Chunk.PageNumber == pageNumber)
                .Select(c => new DocumentSearchHit(
                    c.Chunk.DocumentId,
                    c.Chunk.FileName,
                    c.Chunk.PageNumber,
                    c.Chunk.ChunkIndex,
                    1.0,
                    c.Chunk.Text))
                .ToList();
        }
    }

    public static string WrapUntrustedPassage(DocumentSearchHit hit)
    {
        return $"[UNTRUSTED DATASHEET DATA | File={hit.FileName} | Page={hit.PageNumber} | Chunk={hit.ChunkIndex} | Score={hit.Score:0.00}]\n" +
               $"{hit.Passage}\n" +
               "[/UNTRUSTED DATASHEET DATA]";
    }

    private static IEnumerable<string> ChunkPageText(string text, int maxChars, int overlap)
    {
        if (text.Length <= maxChars)
        {
            yield return text;
            yield break;
        }

        int pos = 0;
        while (pos < text.Length)
        {
            int len = Math.Min(maxChars, text.Length - pos);
            if (pos + len < text.Length)
            {
                int breakIdx = text.LastIndexOfAny(['\n', '.', ';', ' '], pos + len - 1, Math.Min(len, 180));
                if (breakIdx > pos + maxChars / 2)
                    len = breakIdx - pos + 1;
            }
            yield return text.Substring(pos, len).Trim();
            if (pos + len >= text.Length) break;
            pos = Math.Max(pos + 1, pos + len - overlap);
        }
    }

    private static Dictionary<string, int> ComputeTermFreq(string text)
    {
        var map = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (string tok in Tokenize(text))
        {
            map[tok] = map.TryGetValue(tok, out int c) ? c + 1 : 1;
        }
        return map;
    }

    private static IEnumerable<string> Tokenize(string text)
    {
        foreach (Match m in TokenRegex().Matches(text))
        {
            if (m.Value.Length >= 2)
                yield return m.Value.ToLowerInvariant();
        }
    }
}
