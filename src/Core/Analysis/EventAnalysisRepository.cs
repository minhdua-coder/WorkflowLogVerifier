using System.Text;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.Core.Analysis;

/// <summary>Kho kết quả phân tích từng dòng log + ngữ cảnh tích luỹ của từng run (bọc danh sách trong ProjectData).</summary>
public sealed class EventAnalysisRepository
{
    readonly List<EventAnalysis> _items;
    readonly List<RunContext> _contexts;
    readonly object _lock = new();

    /// <summary>Phát ra mỗi khi có thay đổi (có thể từ luồng nền).</summary>
    public event Action? Changed;

    public EventAnalysisRepository(List<EventAnalysis> items, List<RunContext> contexts)
    {
        _items = items;
        _contexts = contexts;
        // sau khi nạp từ JSON, Dictionary mất bộ so sánh không phân biệt hoa thường
        foreach (var c in _contexts)
            c.NodeStates = new Dictionary<string, string>(c.NodeStates, StringComparer.OrdinalIgnoreCase);
    }

    public EventAnalysis? Get(string runId, string eventId)
    {
        lock (_lock) return _items.FirstOrDefault(a => a.RunId == runId && a.EventId == eventId);
    }

    /// <summary>Tìm theo id event; nếu có nhiều run trùng id thì ưu tiên run <paramref name="preferredRun"/>.</summary>
    public EventAnalysis? Find(string eventId, string? preferredRun)
    {
        lock (_lock)
        {
            var list = _items.Where(a => a.EventId == eventId).ToList();
            if (list.Count == 0) return null;
            return list.FirstOrDefault(a => a.RunId == preferredRun) ?? list[0];
        }
    }

    public List<EventAnalysis> ForRun(string runId)
    {
        lock (_lock) return _items.Where(a => a.RunId == runId).OrderBy(a => a.Seq).ToList();
    }

    public IReadOnlyList<EventAnalysis> Snapshot()
    {
        lock (_lock) return _items.ToList();
    }

    public int Count(string runId)
    {
        lock (_lock) return _items.Count(a => a.RunId == runId);
    }

    public void Upsert(EventAnalysis a)
    {
        lock (_lock)
        {
            _items.RemoveAll(x => x.RunId == a.RunId && x.EventId == a.EventId);
            _items.Add(a);
        }
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ ngữ cảnh

    public RunContext? GetContext(string runId)
    {
        lock (_lock) return _contexts.FirstOrDefault(c => c.RunId == runId);
    }

    public void SetContext(RunContext c)
    {
        lock (_lock)
        {
            _contexts.RemoveAll(x => x.RunId == c.RunId);
            _contexts.Add(c);
        }
        Changed?.Invoke();
    }

    public void RemoveRun(string runId)
    {
        lock (_lock)
        {
            _items.RemoveAll(x => x.RunId == runId);
            _contexts.RemoveAll(x => x.RunId == runId);
        }
        Changed?.Invoke();
    }

    /// <summary>Xoá kết quả từ event thứ <paramref name="fromSeq"/> trở đi (để chạy lại từ đó).</summary>
    public void RemoveFrom(string runId, int fromSeq)
    {
        lock (_lock) _items.RemoveAll(x => x.RunId == runId && x.Seq >= fromSeq);
        Changed?.Invoke();
    }

    /// <summary>Xoá các kết quả của run thoả điều kiện; trả về số kết quả đã xoá.</summary>
    public int RemoveWhere(string runId, Func<EventAnalysis, bool> predicate)
    {
        int n;
        lock (_lock) n = _items.RemoveAll(x => x.RunId == runId && predicate(x));
        if (n > 0) Changed?.Invoke();
        return n;
    }

    public void Clear()
    {
        lock (_lock) { _items.Clear(); _contexts.Clear(); }
        Changed?.Invoke();
    }

    // ------------------------------------------------------------------ tìm kiếm

    public List<(EventAnalysis a, int score, string snippet)> Search(string query, string? runId, string? nodeKey, int limit)
    {
        var tokens = query.ToLowerInvariant()
            .Split(new[] { ' ', '\t', ',', ';', '\n' }, StringSplitOptions.RemoveEmptyEntries);
        var hits = new List<(EventAnalysis, int, string)>();
        foreach (var a in Snapshot())
        {
            if (runId != null && a.RunId != runId) continue;
            if (!string.IsNullOrWhiteSpace(nodeKey) && !LogStore.KeyEquals(a.NodeKey, nodeKey)) continue;
            var text = EventAnalysisFormatter.ToText(a);
            var lower = text.ToLowerInvariant();
            var score = tokens.Count(t => lower.Contains(t));
            if (tokens.Length == 0 || score == 0) continue;
            var first = tokens.First(t => lower.Contains(t));
            var idx = lower.IndexOf(first, StringComparison.Ordinal);
            var from = Math.Max(0, idx - 100);
            hits.Add((a, score, text.Substring(from, Math.Min(260, text.Length - from)).Replace("\n", " ")));
        }
        return hits.OrderByDescending(h => h.Item2).ThenBy(h => h.Item1.Seq).Take(limit).ToList();
    }
}

public static class EventAnalysisFormatter
{
    public static string ToText(EventAnalysis a)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"[event:{a.EventId}] #{a.Seq} node={a.NodeKey} type={a.EventType} time={a.Time}");
        sb.AppendLine($"run={a.RunId} | verdict={a.Verdict} | analyzed={a.AnalyzedAtUtc:u} | model={a.Model}");
        if (a.InBatch) sb.AppendLine($"Lô #{a.BatchNo}: {a.BatchSize} event liên tiếp cùng node được phân tích chung; các mục dưới (trừ nhận xét riêng) là kết luận chung của lô.");
        if (!string.IsNullOrWhiteSpace(a.Note)) sb.AppendLine($"Nhận xét riêng event này: {a.Note}");
        sb.AppendLine($"Tóm tắt{(a.InBatch ? " (cả lô)" : "")}: {a.Summary}");
        if (a.Checks.Count > 0)
        {
            sb.AppendLine("Các phép kiểm tra:");
            foreach (var c in a.Checks)
                sb.AppendLine($"  - [{c.Status}] {c.Name}: {c.Detail}" + (c.EvidenceIds.Count > 0 ? $" (evidence: {string.Join(", ", c.EvidenceIds.Select(i => "[event:" + i + "]"))})" : ""));
        }
        if (a.Issues.Count > 0)
        {
            sb.AppendLine("Vấn đề:");
            foreach (var i in a.Issues)
                sb.AppendLine($"  - ({i.Severity}) {i.Description}" + (i.EvidenceIds.Count > 0 ? $" (evidence: {string.Join(", ", i.EvidenceIds.Select(x => "[event:" + x + "]"))})" : ""));
        }
        if (a.RelatedNodes.Count > 0)
            sb.AppendLine("Node liên quan: " + a.RelatedText);
        if (a.Facts.Count > 0)
        {
            sb.AppendLine("Dữ kiện ghi nhận:");
            foreach (var f in a.Facts) sb.AppendLine("  - " + f);
        }
        if (a.Evidence.Count > 0)
        {
            sb.AppendLine("Bằng chứng:");
            foreach (var e in a.Evidence)
                sb.AppendLine($"  - [event:{e.EventId}] node={e.NodeKey} type={e.EventType} | {e.StatusText}" +
                              (string.IsNullOrWhiteSpace(e.Quote) ? "" : $" | quote: \"{e.Quote}\"") +
                              (string.IsNullOrWhiteSpace(e.Note) ? "" : $" | ghi chú: {e.Note}"));
        }
        return sb.ToString();
    }

    /// <summary>Một dòng cho MỘT event (dùng nhận xét riêng nếu có, không thì digest/summary).</summary>
    public static string OneLine(EventAnalysis a)
    {
        var text = !string.IsNullOrWhiteSpace(a.Note) ? a.Note : string.IsNullOrWhiteSpace(a.Digest) ? a.Summary : a.Digest;
        return $"[event:{a.EventId}] #{a.Seq} {a.NodeKey}/{a.EventType} {a.Verdict}" +
               (a.Issues.Count > 0 ? $" ⚠{a.Issues.Count}" : "") + $" — {JsonUtil.Truncate(text.Replace("\n", " "), 200)}";
    }

    /// <summary>Mỗi lô chỉ lấy một đại diện (event đầu lô): phần chung của lô (issues, facts, digest…) không bị đếm lặp.</summary>
    public static List<EventAnalysis> Reps(IEnumerable<EventAnalysis> list)
    {
        var seen = new HashSet<int>();
        return list.Where(a => a.BatchNo <= 0 || seen.Add(a.BatchNo)).ToList();
    }

    /// <summary>Một dòng cho MỘT lô (nhiều event liên tiếp cùng node gộp lại); lô 1 event thì như <see cref="OneLine"/>.</summary>
    public static string BatchLine(IReadOnlyList<EventAnalysis> group)
    {
        var f = group[0];
        if (group.Count == 1) return OneLine(f);
        var worst = group.Select(g => g.Verdict).OrderBy(VerdictRank).First();
        var issues = f.Issues.Count;
        var types = string.Join(",", group.Select(g => g.EventType).Distinct().Take(4));
        return $"[event:{f.EventId}…{group[^1].EventId}] #{f.Seq}–#{group[^1].Seq} {f.NodeKey} ({group.Count} event: {types}) {worst}" +
               (issues > 0 ? $" ⚠{issues}" : "") +
               $" — {JsonUtil.Truncate((string.IsNullOrWhiteSpace(f.Digest) ? f.Summary : f.Digest).Replace("\n", " "), 200)}";
    }

    /// <summary>Nhóm các kết quả liên tiếp cùng lô thành từng dòng (cũ → mới).</summary>
    public static List<string> BatchLines(IEnumerable<EventAnalysis> items)
    {
        var lines = new List<string>();
        var cur = new List<EventAnalysis>();
        void Flush() { if (cur.Count > 0) lines.Add(BatchLine(cur)); cur = new List<EventAnalysis>(); }
        foreach (var a in items)
        {
            if (cur.Count > 0 && !(a.BatchNo > 0 && a.BatchNo == cur[0].BatchNo)) Flush();
            cur.Add(a);
        }
        Flush();
        return lines;
    }

    static int VerdictRank(Verdict v) => v switch { Verdict.Fail => 0, Verdict.Warning => 1, Verdict.Inconclusive => 2, _ => 3 };

    public static string ContextText(RunContext? c, IEnumerable<string>? onlyNodes = null)
    {
        if (c == null) return "(chưa có ngữ cảnh tích luỹ — chưa phân tích run này theo từng dòng log)";
        var sb = new StringBuilder();
        sb.AppendLine($"Ngữ cảnh tích luỹ của run {c.RunId}: đã phân tích {c.ProcessedCount}/{c.TotalEvents} event" +
                      (c.Completed ? " (hoàn tất)" : "") + $", event cuối: {c.LastEventId}");
        sb.AppendLine(c.ExcludedNodes.Count == 0
            ? "Phạm vi: phân tích TẤT CẢ node."
            : $"Phạm vi: người dùng KHÔNG chọn các node [{string.Join(", ", c.ExcludedNodes)}] — {c.SkippedCount} event của chúng bị bỏ qua, không có kết quả phân tích (không phải lỗi của log).");
        sb.AppendLine("Tóm tắt toàn run: " + (string.IsNullOrWhiteSpace(c.RunState) ? "(trống)" : c.RunState));
        var nodes = onlyNodes?.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var kv in c.NodeStates)
            if (nodes == null || nodes.Contains(kv.Key))
                sb.AppendLine($"- Trạng thái node {kv.Key}: {kv.Value}");
        return sb.ToString();
    }
}
