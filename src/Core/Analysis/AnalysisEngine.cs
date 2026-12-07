using System.Text;
using WorkflowLogVerifier.Core.Llm;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.Core.Analysis;

/// <summary>Chạy agent phân tích từng node và toàn workflow, rồi lưu kết quả đã kiểm chứng trích dẫn.</summary>
public sealed class AnalysisEngine
{
    const int InlineBudgetChars = 24_000;

    readonly LogStore _logs;
    readonly WorkflowDefinition _wf;
    readonly ResultRepository _results;
    readonly LlmSettings _settings;
    readonly Func<LlmClient> _clientFactory;

    public AnalysisEngine(LogStore logs, WorkflowDefinition wf, ResultRepository results, LlmSettings settings,
                          Func<LlmClient>? clientFactory = null)
    {
        _logs = logs;
        _wf = wf;
        _results = results;
        _settings = settings;
        _clientFactory = clientFactory ?? (() => new LlmClient(settings));
    }

    ToolEnv Env(string runId) => new()
    {
        Logs = _logs,
        Workflow = _wf,
        Results = _results,
        DefaultRunId = () => runId
    };

    List<AgentTool> Tools(string runId)
    {
        var env = Env(runId);
        var tools = LogTools.BuildLogTools(env);
        tools.AddRange(LogTools.BuildSavedResultTools(env).Where(t => t.Name != "get_workflow_definition"));
        tools.Add(LogTools.BuildSubmitVerdictTool());
        return tools;
    }

    // ------------------------------------------------------------------ một node

    public async Task<NodeResult> AnalyzeNodeAsync(string runId, NodeSpec node, Action<string> trace, CancellationToken ct)
    {
        var events = _logs.GetNodeEvents(runId, node.Key);
        trace($"━━ Node '{node.Key}' (run {runId}): {events.Count} event");

        NodeResult result;
        if (events.Count == 0)
        {
            result = new NodeResult
            {
                RunId = runId,
                NodeKey = node.Key,
                NodeName = node.Name,
                Verdict = Verdict.NoData,
                EventCount = 0,
                Summary = $"Không có event nào với node_key='{node.Key}' trong run này. Nếu node này bắt buộc phải chạy thì đây là lỗi (node không được thực thi hoặc log bị thiếu); nếu node có điều kiện/nhánh thì có thể bình thường.",
                Model = "(không gọi LLM)"
            };
        }
        else
        {
            var system = Prompts.NodeSystem(_settings, _wf, node, runId);
            var user = BuildNodeUserMessage(runId, node, events);
            using var client = _clientFactory();
            var loop = new AgentLoop(client, _settings);
            var run = await loop.RunAsync(system, user, Tools(runId), LogTools.SubmitVerdict, trace, ct);
            result = EvidenceVerifier.BuildResult(run.TerminalArgs!, _logs, runId, node.Key, node.Name, events.Count, _settings.Model);
            result.TotalTokens = run.TotalTokens;
        }

        _results.Upsert(result);
        var bad = result.UnverifiedEvidenceCount;
        trace($"   Kết luận: {result.Verdict}" + (bad > 0 ? $" — ⚠ {bad} trích dẫn không khớp log" : ""));
        return result;
    }

    string BuildNodeUserMessage(string runId, NodeSpec node, List<LogEvent> events)
    {
        var st = _logs.GetNodeStats(runId, node.Key);
        var sb = new StringBuilder();
        sb.AppendLine($"Hãy kiểm định node '{node.Key}' của run '{runId}'.");
        sb.AppendLine();
        sb.AppendLine("## Thống kê log của node (đã lọc theo node_key)");
        sb.AppendLine($"- Số event: {st.Count}; từ {st.FirstTime} (id {st.FirstId}) đến {st.LastTime} (id {st.LastId})");
        sb.AppendLine($"- event_type: {string.Join(", ", st.EventTypeCounts.Select(k => $"{k.Key}×{k.Value}"))}");
        sb.AppendLine($"- Event chứa từ khoá nghi vấn (error/fail/timeout…, có thể false positive): {st.SuspiciousCount}" +
                      (st.SuspiciousCount > 0 ? $" — id {string.Join(", ", st.SuspiciousIds)}" : ""));

        // Kết quả node trước (nếu đã phân tích) để đối chiếu bàn giao dữ liệu
        var idx = _wf.Nodes.ToList().FindIndex(n => LogStore.KeyEquals(n.Key, node.Key));
        if (idx > 0)
        {
            var prev = _wf.Nodes[idx - 1];
            var pr = _results.Get(runId, prev.Key);
            sb.AppendLine();
            sb.AppendLine($"## Node liền trước: {prev.Key}");
            sb.AppendLine(pr == null
                ? "(chưa có kết quả phân tích; có thể đọc log của node này bằng get_node_events)"
                : $"Kết luận đã lưu: {pr.Verdict}. Tóm tắt: {pr.Summary}\nOutput quan sát được: {pr.OutputObserved}");
        }

        sb.AppendLine();
        if (st.TotalPayloadChars <= InlineBudgetChars)
        {
            sb.AppendLine("## Toàn bộ event của node (thời gian tăng dần)");
            foreach (var e in events) sb.AppendLine(LogStore.FormatEvent(e, InlineBudgetChars));
        }
        else
        {
            sb.AppendLine($"## Log quá dài để đưa hết ({st.TotalPayloadChars:N0} ký tự payload). Dưới đây là 5 event đầu và 5 event cuối; hãy dùng get_node_events / get_event / search_events để đọc phần còn lại.");
            foreach (var e in events.Take(5)) sb.AppendLine(LogStore.FormatEvent(e, 1200));
            if (events.Count > 10) sb.AppendLine($"… ({events.Count - 10} event ở giữa) …");
            foreach (var e in events.Skip(Math.Max(5, events.Count - 5))) sb.AppendLine(LogStore.FormatEvent(e, 1200));
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ toàn workflow

    public async Task<NodeResult> AnalyzeWorkflowAsync(string runId, Action<string> trace, CancellationToken ct)
    {
        trace($"━━ Tổng kết workflow (run {runId})");
        var seq = SequenceChecker.Check(_logs, _wf, runId);
        var info = _logs.Runs.First(r => r.RunId == runId);

        var system = Prompts.WorkflowSystem(_settings, _wf, runId);
        var sb = new StringBuilder();
        sb.AppendLine($"Hãy đánh giá TOÀN BỘ lần chạy workflow_run_id='{runId}' ({info.EventCount} event, {info.StartText} → {info.EndText}).");
        sb.AppendLine();
        sb.AppendLine("## Kết quả kiểm tra tất định (do ứng dụng tính từ log)");
        sb.Append(seq.ToPromptText());
        sb.AppendLine();
        sb.AppendLine("## Kết luận từng node đã lưu");
        foreach (var n in _wf.Nodes)
        {
            var r = _results.Get(runId, n.Key);
            if (r == null) { sb.AppendLine($"- {n.Order}. {n.Key}: (chưa phân tích)"); continue; }
            sb.AppendLine($"- {n.Order}. {n.Key}: {r.Verdict} — {r.Summary.Replace("\n", " ")}");
            foreach (var i in r.Issues) sb.AppendLine($"    • ({i.Severity}) {i.Description} [event: {string.Join(",", i.EvidenceIds)}]");
        }
        sb.AppendLine();
        sb.AppendLine("Dùng get_run_overview / get_node_events / get_event / search_events để kiểm tra lại các điểm nghi vấn, đặc biệt dữ liệu bàn giao giữa các node và kết quả cuối cùng so với mục tiêu workflow. Sau đó gọi submit_verdict.");

        using var client = _clientFactory();
        var loop = new AgentLoop(client, _settings);
        var run = await loop.RunAsync(system, sb.ToString(), Tools(runId), LogTools.SubmitVerdict, trace, ct);
        var result = EvidenceVerifier.BuildResult(run.TerminalArgs!, _logs, runId, NodeResult.WorkflowKey, _wf.Name, info.EventCount, _settings.Model);
        result.TotalTokens = run.TotalTokens;

        // Ghép kết quả kiểm tra tất định vào đầu danh sách.
        result.Checks.InsertRange(0, seq.Checks);
        foreach (var e in seq.Evidence)
        {
            var existing = result.Evidence.FirstOrDefault(x => x.EventId == e.EventId);
            if (existing == null)
            {
                e.Status = EvidenceStatus.Verified;
                e.Quote = "";
                result.Evidence.Add(e);
            }
        }
        // Không để agent đánh "pass" khi kiểm tra thứ tự thất bại.
        if (seq.HasFailure && result.Verdict == Verdict.Pass) result.Verdict = Verdict.Warning;

        _results.Upsert(result);
        trace($"   Kết luận: {result.Verdict}");
        return result;
    }

    // ------------------------------------------------------------------ tất cả

    public async Task AnalyzeAllAsync(string runId, Action<string> trace, Action<int, int> progress, CancellationToken ct)
    {
        var nodes = _wf.Nodes.ToList();
        var total = nodes.Count + 1;
        for (var i = 0; i < nodes.Count; i++)
        {
            progress(i, total);
            try { await AnalyzeNodeAsync(runId, nodes[i], trace, ct); }
            catch (AgentException ex)
            {
                // Agent không nộp được kết luận → lưu 'chưa kết luận' rồi đi tiếp. Lỗi LLM/mạng/xác thực thì dừng hẳn.
                trace($"   ⚠ {ex.Message}");
                _results.Upsert(new NodeResult
                {
                    RunId = runId, NodeKey = nodes[i].Key, NodeName = nodes[i].Name, Verdict = Verdict.Inconclusive,
                    EventCount = _logs.GetNodeEvents(runId, nodes[i].Key).Count, Model = _settings.Model,
                    Summary = "Phân tích không hoàn tất: " + ex.Message
                });
            }
        }
        progress(nodes.Count, total);
        await AnalyzeWorkflowAsync(runId, trace, ct);
        progress(total, total);
    }
}

public static class Prompts
{
    public static string NodeSystem(LlmSettings s, WorkflowDefinition wf, NodeSpec node, string runId)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Bạn là agent QA chuyên kiểm định log thực thi của một workflow. Hãy viết kết luận bằng: {s.OutputLanguage}.");
        sb.AppendLine();
        sb.AppendLine("# Mục tiêu");
        sb.AppendLine($"Xác định node \"{node.Key}\" trong lần chạy workflow_run_id=\"{runId}\" có hoạt động ĐÚNG như đặc tả hay không, chỉ dựa trên log CSV (cột: id, workflow_run_id, node_key, event_type, event_payload_json, create_at).");
        sb.AppendLine();
        sb.AppendLine("# Mô tả workflow");
        sb.AppendLine(string.IsNullOrWhiteSpace(wf.Description) ? "(người dùng chưa mô tả)" : wf.Description);
        sb.AppendLine();
        sb.AppendLine("# Các node theo thứ tự chạy (▶ = node đang kiểm tra)");
        foreach (var n in wf.Nodes)
            sb.AppendLine($"{(LogStore.KeyEquals(n.Key, node.Key) ? "▶" : " ")} {n.Order}. {n.Key}" + (string.IsNullOrWhiteSpace(n.Name) ? "" : $" — {n.Name}"));
        sb.AppendLine();
        sb.AppendLine("# Đặc tả node đang kiểm tra");
        sb.AppendLine($"- node_key: {node.Key}");
        sb.AppendLine($"- Tên: {Or(node.Name)}");
        sb.AppendLine($"- Ý nghĩa/nhiệm vụ: {Or(node.Description)}");
        sb.AppendLine($"- Input kỳ vọng: {Or(node.Inputs)}");
        sb.AppendLine($"- Output kỳ vọng: {Or(node.Outputs)}");
        sb.AppendLine($"- event_type kỳ vọng: {Or(node.EventTypes)}");
        sb.AppendLine($"- Tiêu chí đạt / ghi chú: {Or(node.Criteria)}");
        sb.AppendLine();
        sb.AppendLine(Rules);
        return sb.ToString();
    }

    public static string WorkflowSystem(LlmSettings s, WorkflowDefinition wf, string runId)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Bạn là agent QA chuyên kiểm định log thực thi của một workflow. Hãy viết kết luận bằng: {s.OutputLanguage}.");
        sb.AppendLine();
        sb.AppendLine("# Mục tiêu");
        sb.AppendLine($"Đưa ra KẾT LUẬN TỔNG THỂ cho lần chạy workflow_run_id=\"{runId}\": workflow có chạy đúng thứ tự, dữ liệu có được bàn giao đúng giữa các node, và kết quả cuối có đạt mục tiêu hay không. Các node đã được phân tích riêng; bạn tổng hợp và kiểm tra chéo giữa các node.");
        sb.AppendLine("Kết luận tổng thể không được tốt hơn node tệ nhất trừ khi có lý do rõ ràng (vd. lỗi được retry thành công).");
        sb.AppendLine();
        sb.AppendLine("# Định nghĩa workflow");
        sb.AppendLine(LogTools.WorkflowText(wf));
        sb.AppendLine(Rules);
        return sb.ToString();
    }

    static string Or(string v) => string.IsNullOrWhiteSpace(v) ? "(không mô tả)" : v;

    const string Rules = @"# Cách làm việc
1. Đọc log của node (đã lọc theo node_key, sắp theo thời gian tăng dần). Nếu không đủ, dùng get_node_events để phân trang, get_event để đọc payload đầy đủ, search_events để lần theo một giá trị.
2. Đối chiếu: (a) input thực tế so với input kỳ vọng; (b) output thực tế so với output kỳ vọng; (c) chuỗi event_type hợp lý (bắt đầu → kết thúc), có lỗi/exception/timeout/retry bất thường không; (d) dữ liệu node trước bàn giao có khớp input của node này không (đọc log node trước bằng get_node_events với node_key tương ứng).
3. Không suy đoán ngoài log. Thiếu thông tin → dùng 'inconclusive' hoặc 'warning' và nói rõ thiếu gì. Từ khoá như 'error' có thể chỉ là tên trường (vd ""error"": null) — hãy đọc ngữ cảnh.
4. MỌI nhận định (kể cả 'đạt') phải có bằng chứng: event id THẬT + quote nguyên văn (≤200 ký tự) copy chính xác từ event_payload_json hoặc event_type. Tuyệt đối không bịa id hoặc quote. Có thể dùng ""..."" để bỏ đoạn giữa quote. Ứng dụng sẽ đối chiếu từng quote với log và đánh dấu trích dẫn sai.
5. Khi xong, gọi submit_verdict đúng 1 lần.

# Thang kết luận
- pass: mọi yêu cầu được thoả mãn, có bằng chứng.
- warning: chạy xong nhưng có điểm bất thường/không chắc chắn cần người xem lại.
- fail: có lỗi rõ ràng (sai output, thiếu bước, exception không xử lý, sai dữ liệu bàn giao…).
- inconclusive: log không đủ để kết luận.";
}
