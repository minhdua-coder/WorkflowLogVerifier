using System.Text;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.Core.Analysis;

/// <summary>Kho kết quả phân tích đã lưu (bọc danh sách trong ProjectData).</summary>
public sealed class ResultRepository
{
    readonly List<NodeResult> _items;
    readonly object _lock = new();

    public event Action? Changed;

    public ResultRepository(List<NodeResult> items) => _items = items;

    public IReadOnlyList<NodeResult> Snapshot()
    {
        lock (_lock) return _items.ToList();
    }

    public NodeResult? Get(string runId, string nodeKey)
    {
        lock (_lock)
            return _items.FirstOrDefault(r => r.RunId == runId && LogStore.KeyEquals(r.NodeKey, nodeKey));
    }

    public IReadOnlyList<NodeResult> ForRun(string runId)
    {
        lock (_lock) return _items.Where(r => r.RunId == runId).ToList();
    }

    public void Upsert(NodeResult r)
    {
        lock (_lock)
        {
            _items.RemoveAll(x => x.RunId == r.RunId && LogStore.KeyEquals(x.NodeKey, r.NodeKey));
            _items.Add(r);
        }
        Changed?.Invoke();
    }

    public void RemoveRun(string runId)
    {
        lock (_lock) _items.RemoveAll(x => x.RunId == runId);
        Changed?.Invoke();
    }

    public void Clear()
    {
        lock (_lock) _items.Clear();
        Changed?.Invoke();
    }

    /// <summary>Tìm theo từ khoá trong các kết quả đã lưu (tóm tắt, check, issue, quote, node_key...).</summary>
    public List<(NodeResult result, int score, string snippet)> Search(string query, string? runId, int limit)
    {
        var tokens = query.ToLowerInvariant()
            .Split(new[] { ' ', '\t', ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var hits = new List<(NodeResult, int, string)>();
        IReadOnlyList<NodeResult> src = Snapshot();
        foreach (var r in src)
        {
            if (runId != null && r.RunId != runId) continue;
            var text = ResultFormatter.ToText(r);
            var lower = text.ToLowerInvariant();
            var score = tokens.Count(t => lower.Contains(t));
            if (tokens.Length == 0 || score == 0) continue;
            var firstTok = tokens.First(t => lower.Contains(t));
            var idx = lower.IndexOf(firstTok, StringComparison.Ordinal);
            var from = Math.Max(0, idx - 120);
            var snippet = text.Substring(from, Math.Min(300, text.Length - from)).Replace("\n", " ");
            hits.Add((r, score, snippet));
        }
        return hits.OrderByDescending(h => h.Item2).ThenBy(h => h.Item1.NodeKey).Take(limit).ToList();
    }
}

public static class ResultFormatter
{
    public static string ToText(NodeResult r)
    {
        var sb = new StringBuilder();
        var title = r.IsWorkflowLevel ? "TỔNG KẾT WORKFLOW" : $"NODE {r.NodeKey}" + (string.IsNullOrWhiteSpace(r.NodeName) ? "" : $" ({r.NodeName})");
        sb.AppendLine($"[result:{r.RunId}/{r.NodeKey}] {title}");
        sb.AppendLine($"run={r.RunId} | verdict={r.Verdict} | events={r.EventCount} | analyzed={r.AnalyzedAtUtc:u} | model={r.Model}");
        sb.AppendLine($"Tóm tắt: {r.Summary}");
        if (!string.IsNullOrWhiteSpace(r.InputObserved)) sb.AppendLine($"Input quan sát được: {r.InputObserved}");
        if (!string.IsNullOrWhiteSpace(r.OutputObserved)) sb.AppendLine($"Output quan sát được: {r.OutputObserved}");
        if (r.Checks.Count > 0)
        {
            sb.AppendLine("Các phép kiểm tra:");
            foreach (var c in r.Checks)
                sb.AppendLine($"  - [{c.Status}] {c.Name}: {c.Detail}" + (c.EvidenceIds.Count > 0 ? $" (evidence: {string.Join(", ", c.EvidenceIds.Select(i => "[event:" + i + "]"))})" : ""));
        }
        if (r.Issues.Count > 0)
        {
            sb.AppendLine("Vấn đề:");
            foreach (var i in r.Issues)
                sb.AppendLine($"  - ({i.Severity}) {i.Description}" + (i.EvidenceIds.Count > 0 ? $" (evidence: {string.Join(", ", i.EvidenceIds.Select(x => "[event:" + x + "]"))})" : ""));
        }
        if (r.Evidence.Count > 0)
        {
            sb.AppendLine("Bằng chứng:");
            foreach (var e in r.Evidence)
                sb.AppendLine($"  - [event:{e.EventId}] node={e.NodeKey} type={e.EventType} time={e.Time} | {e.StatusText}" +
                              (string.IsNullOrWhiteSpace(e.Quote) ? "" : $" | quote: \"{e.Quote}\"") +
                              (string.IsNullOrWhiteSpace(e.Note) ? "" : $" | ghi chú: {e.Note}"));
        }
        return sb.ToString();
    }
}
