using System.Text;
using System.Text.Json.Nodes;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.Core.Analysis;

/// <summary>
/// Chuyển tham số submit_verdict thành NodeResult và KIỂM CHỨNG mọi trích dẫn với log thật:
/// id có tồn tại không, thuộc run nào, node_key/event_type thật là gì, quote có nằm trong log không.
/// </summary>
public static class EvidenceVerifier
{
    public static NodeResult BuildResult(JsonObject args, LogStore logs, string runId, string nodeKey, string nodeName, int eventCount, string model)
    {
        var r = new NodeResult
        {
            RunId = runId,
            NodeKey = nodeKey,
            NodeName = nodeName,
            EventCount = eventCount,
            Model = model,
            AnalyzedAtUtc = DateTime.UtcNow,
            Verdict = (args.Str("verdict") ?? "").ToLowerInvariant() switch
            {
                "pass" => Verdict.Pass,
                "warning" => Verdict.Warning,
                "fail" => Verdict.Fail,
                _ => Verdict.Inconclusive
            },
            Summary = args.Str("summary") ?? "",
            InputObserved = args.Str("input_observed") ?? "",
            OutputObserved = args.Str("output_observed") ?? ""
        };

        if (args["checks"] is JsonArray checks)
            foreach (var c in checks.OfType<JsonObject>())
                r.Checks.Add(new CheckItem
                {
                    Name = c.Str("name") ?? "",
                    Detail = c.Str("detail") ?? "",
                    Status = (c.Str("status") ?? "").ToLowerInvariant() switch
                    {
                        "pass" => CheckStatus.Pass,
                        "fail" => CheckStatus.Fail,
                        "warn" or "warning" => CheckStatus.Warn,
                        _ => CheckStatus.Unknown
                    },
                    EvidenceIds = Normalize(c.StrList("evidence_ids"))
                });

        if (args["issues"] is JsonArray issues)
            foreach (var i in issues.OfType<JsonObject>())
                r.Issues.Add(new IssueItem
                {
                    Severity = (i.Str("severity") ?? "minor").ToLowerInvariant(),
                    Description = i.Str("description") ?? "",
                    EvidenceIds = Normalize(i.StrList("evidence_ids"))
                });

        if (args["evidence"] is JsonArray ev)
            foreach (var e in ev.OfType<JsonObject>())
            {
                var id = Normalize(new List<string> { e.Str("event_id") ?? e.Str("id") ?? "" }).FirstOrDefault();
                if (string.IsNullOrEmpty(id)) continue;
                r.Evidence.Add(new EvidenceItem
                {
                    EventId = id,
                    Quote = (e.Str("quote") ?? "").Trim(),
                    Note = e.Str("note") ?? ""
                });
            }

        // Mọi id được tham chiếu trong checks/issues mà chưa có trong evidence → thêm (không quote).
        var referenced = r.Checks.SelectMany(c => c.EvidenceIds).Concat(r.Issues.SelectMany(i => i.EvidenceIds)).Distinct();
        foreach (var id in referenced)
            if (!r.Evidence.Any(e => e.EventId == id))
                r.Evidence.Add(new EvidenceItem { EventId = id });

        Verify(r, logs, runId);
        return r;
    }

    static List<string> Normalize(List<string> ids)
        => ids.Select(i => i.Trim().TrimStart('#').Trim())
              .Where(i => i.Length > 0).Distinct().ToList();

    public static void Verify(NodeResult r, LogStore logs, string runId)
    {
        foreach (var ev in r.Evidence)
        {
            var e = logs.FindById(ev.EventId, runId);
            if (e == null) { ev.Status = EvidenceStatus.NotFound; continue; }
            ev.RunId = e.WorkflowRunId;
            ev.NodeKey = e.NodeKey;
            ev.EventType = e.EventType;
            ev.Time = e.CreatedAtRaw;
            if (e.WorkflowRunId != runId) { ev.Status = EvidenceStatus.OtherRun; continue; }
            if (string.IsNullOrWhiteSpace(ev.Quote)) { ev.Status = EvidenceStatus.NoQuote; continue; }
            ev.Status = QuoteMatches(e, ev.Quote) ? EvidenceStatus.Verified : EvidenceStatus.QuoteMismatch;
        }
    }

    /// <summary>
    /// Quote khớp nếu mọi đoạn (tách bởi "..." hoặc "…") xuất hiện trong payload/event_type/node_key,
    /// so sánh không phân biệt hoa thường và bỏ qua khoảng trắng.
    /// </summary>
    public static bool QuoteMatches(LogEvent e, string quote)
    {
        var hay = new[]
        {
            Squash(e.PayloadText),                              // dạng agent được thấy (đã giải mã sâu)
            Squash(JsonUtil.PrettyJson(e.PayloadJson)),         // dạng người dùng thấy trong khung chi tiết
            Squash(e.PayloadJson),                              // nguyên văn CSV
            Squash(JsonUtil.CompactJsonRaw(e.PayloadJson)),     // JSON rút gọn nhưng chưa giải mã
            Squash(JsonUtil.DecodeEscapes(e.PayloadJson)),
            Squash(e.EventType),
            Squash(e.NodeKey),
            Squash(e.EventType + " " + e.PayloadText)
        };
        var parts = quote.Split(new[] { "...", "…" }, StringSplitOptions.RemoveEmptyEntries)
                         .Select(Squash).Where(p => p.Length >= 2).ToList();
        if (parts.Count == 0) return false;
        return parts.All(p => hay.Any(h => h.Contains(p, StringComparison.Ordinal)));
    }

    static string Squash(string s)
    {
        var sb = new StringBuilder(s.Length);
        foreach (var c in s)
            if (!char.IsWhiteSpace(c)) sb.Append(char.ToLowerInvariant(c));
        return sb.ToString();
    }
}
