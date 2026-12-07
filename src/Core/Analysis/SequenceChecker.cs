using System.Text;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.Core.Analysis;

public sealed class SequenceReport
{
    public List<CheckItem> Checks { get; } = new();
    public List<EvidenceItem> Evidence { get; } = new();
    public bool HasFailure => Checks.Any(c => c.Status == CheckStatus.Fail);

    public string ToPromptText()
    {
        var sb = new StringBuilder();
        foreach (var c in Checks)
            sb.AppendLine($"- [{c.Status}] {c.Name}: {c.Detail}" + (c.EvidenceIds.Count > 0 ? $" (event id: {string.Join(", ", c.EvidenceIds)})" : ""));
        return sb.ToString();
    }
}

/// <summary>Kiểm tra tất định (không dùng LLM): thiếu node, node lạ, sai thứ tự chạy, thời gian lỗi.</summary>
public static class SequenceChecker
{
    /// <param name="excluded">Node người dùng không chọn phân tích: không tính là thiếu node, không xét thứ tự/từ khoá lỗi của chúng.</param>
    public static SequenceReport Check(LogStore logs, WorkflowDefinition wf, string runId, IReadOnlyCollection<string>? excluded = null)
    {
        var rep = new SequenceReport();
        var events = logs.GetRunEvents(runId);
        bool Ex(string key) => excluded != null && excluded.Any(x => LogStore.KeyEquals(x, key));
        var selected = wf.Nodes.Where(n => !Ex(n.Key)).ToList();
        var skippedNodes = wf.Nodes.Where(n => Ex(n.Key)).Select(n => n.Key).ToList();
        void AddEv(LogEvent e, string note)
        {
            if (rep.Evidence.Any(x => x.EventId == e.Id)) return;
            rep.Evidence.Add(new EvidenceItem
            {
                EventId = e.Id, RunId = e.WorkflowRunId, NodeKey = e.NodeKey, EventType = e.EventType,
                Time = e.CreatedAtRaw, Note = note, Status = EvidenceStatus.NoQuote
            });
        }

        // 1. Thiếu node
        var present = new List<(NodeSpec spec, LogEvent first, LogEvent last)>();
        var missing = new List<NodeSpec>();
        foreach (var n in selected)
        {
            var list = logs.GetNodeEvents(runId, n.Key);
            if (list.Count == 0) missing.Add(n);
            else present.Add((n, list[0], list[^1]));
        }
        rep.Checks.Add(missing.Count == 0
            ? new CheckItem
            {
                Name = "Đủ node", Status = CheckStatus.Pass,
                Detail = skippedNodes.Count == 0
                    ? $"Cả {wf.Nodes.Count} node đều có log."
                    : $"Cả {selected.Count} node được chọn đều có log (không xét node bỏ chọn: {string.Join(", ", skippedNodes)})."
            }
            : new CheckItem
            {
                Name = "Đủ node",
                Status = CheckStatus.Fail,
                Detail = $"Không có log cho: {string.Join(", ", missing.Select(m => m.Key))}. (Nếu node có điều kiện/nhánh thì có thể là bình thường.)"
            });

        // 2. Node lạ
        var unknown = logs.Runs.First(r => r.RunId == runId).NodeKeys
            .Where(k => wf.Find(k) == null).ToList();
        if (unknown.Count > 0)
        {
            var c = new CheckItem
            {
                Name = "Node ngoài định nghĩa",
                Status = CheckStatus.Warn,
                Detail = $"Log có node_key không nằm trong định nghĩa workflow: {string.Join(", ", unknown)}."
            };
            foreach (var k in unknown)
            {
                var e = events.First(x => LogStore.KeyEquals(x.NodeKey, k));
                c.EvidenceIds.Add(e.Id);
                AddEv(e, $"event đầu tiên của node lạ '{k}'");
            }
            rep.Checks.Add(c);
        }

        // 3. Thứ tự
        var orderIssues = new List<string>();
        var orderEvidence = new List<string>();
        for (var i = 0; i < present.Count; i++)
            for (var j = i + 1; j < present.Count; j++)
            {
                var a = present[i];
                var b = present[j];
                if (a.first.CreatedAt.HasValue && b.first.CreatedAt.HasValue && b.first.CreatedAt < a.first.CreatedAt)
                {
                    orderIssues.Add($"'{b.spec.Key}' (thứ {b.spec.Order}) bắt đầu lúc {b.first.CreatedAtRaw} TRƯỚC '{a.spec.Key}' (thứ {a.spec.Order}) lúc {a.first.CreatedAtRaw}");
                    orderEvidence.Add(a.first.Id);
                    orderEvidence.Add(b.first.Id);
                    AddEv(a.first, $"event đầu tiên của node '{a.spec.Key}'");
                    AddEv(b.first, $"event đầu tiên của node '{b.spec.Key}'");
                }
            }
        rep.Checks.Add(orderIssues.Count == 0
            ? new CheckItem { Name = "Thứ tự chạy", Status = CheckStatus.Pass, Detail = "Thời điểm bắt đầu của các node tuân theo thứ tự đã định nghĩa." }
            : new CheckItem
            {
                Name = "Thứ tự chạy",
                Status = CheckStatus.Fail,
                Detail = string.Join("; ", orderIssues.Take(6)),
                EvidenceIds = orderEvidence.Distinct().Take(12).ToList()
            });

        // 4. Thời gian
        var bad = events.Where(e => !e.CreatedAt.HasValue).ToList();
        if (bad.Count > 0)
        {
            var c = new CheckItem
            {
                Name = "Định dạng thời gian",
                Status = CheckStatus.Warn,
                Detail = $"{bad.Count} event có create_at không hợp lệ nên thứ tự dựa vào id/dòng CSV."
            };
            foreach (var e in bad.Take(3)) { c.EvidenceIds.Add(e.Id); AddEv(e, "create_at không parse được"); }
            rep.Checks.Add(c);
        }

        // 5. Dấu hiệu lỗi trong toàn run
        var sus = new List<(string key, NodeStats st)>();
        foreach (var k in logs.Runs.First(r => r.RunId == runId).NodeKeys.Where(k => !Ex(k)))
        {
            var st = logs.GetNodeStats(runId, k);
            if (st.SuspiciousCount > 0) sus.Add((k, st));
        }
        if (sus.Count > 0)
        {
            var c = new CheckItem
            {
                Name = "Từ khoá lỗi trong log",
                Status = CheckStatus.Warn,
                Detail = "Có event chứa từ khoá nghi vấn (error/fail/timeout…; có thể là false positive): " +
                         string.Join("; ", sus.Select(s => $"{s.key}: {s.st.SuspiciousCount}"))
            };
            foreach (var (_, st) in sus)
                foreach (var id in st.SuspiciousIds.Take(2))
                {
                    c.EvidenceIds.Add(id);
                    var e = logs.FindById(id, runId);
                    if (e != null) AddEv(e, "event chứa từ khoá nghi vấn");
                }
            rep.Checks.Add(c);
        }

        return rep;
    }
}
