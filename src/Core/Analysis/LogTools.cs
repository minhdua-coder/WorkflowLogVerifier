using System.Text;
using System.Text.Json.Nodes;
using WorkflowLogVerifier.Core.Llm;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.Core.Analysis;

/// <summary>Bối cảnh dùng chung cho các tool của agent.</summary>
public sealed class ToolEnv
{
    public required LogStore Logs { get; init; }
    public required WorkflowDefinition Workflow { get; init; }
    public required ResultRepository Results { get; init; }
    /// <summary>Kết quả phân tích từng dòng log + ngữ cảnh tích luỹ (có thể null khi chưa dùng).</summary>
    public EventAnalysisRepository? EventResults { get; init; }
    /// <summary>Run mặc định khi agent không truyền run_id.</summary>
    public Func<string?> DefaultRunId { get; init; } = () => null;

    public string ResolveRun(JsonObject a)
    {
        var r = a.Str("run_id") ?? DefaultRunId();
        if (r == null)
        {
            if (Logs.Runs.Count == 1) return Logs.Runs[0].RunId;
            throw new ToolException("Cần truyền run_id. Gọi list_runs để xem các run.");
        }
        if (!Logs.HasRun(r))
            throw new ToolException($"Không có run_id '{r}'. Các run hiện có: {string.Join(", ", Logs.Runs.Select(x => x.RunId).Take(30))}");
        return r;
    }
}

public static class LogTools
{
    public const string SubmitVerdict = "submit_verdict";
    public const string SubmitEventAnalysis = "submit_event_analysis";

    public static List<AgentTool> BuildLogTools(ToolEnv env)
    {
        var runIdP = ("run_id", AgentTool.Str("workflow_run_id. Bỏ trống để dùng run đang phân tích."));
        return new List<AgentTool>
        {
            new()
            {
                Name = "get_node_events",
                Description = "Đọc log của MỘT node (lọc theo node_key), sắp theo thời gian tăng dần, có phân trang. Mỗi event hiển thị id, time, node_key, event_type và event_payload_json (rút gọn). Có thể đọc node khác với node đang phân tích để đối chiếu dữ liệu bàn giao.",
                Parameters = AgentTool.Obj(new[] { "node_key" },
                    ("node_key", AgentTool.Str("node_key cần đọc")),
                    runIdP,
                    ("event_type", AgentTool.Str("Chỉ lấy event_type này (tuỳ chọn)")),
                    ("page", AgentTool.Int("Trang, bắt đầu từ 1 (mặc định 1)")),
                    ("page_size", AgentTool.Int("Số event mỗi trang (mặc định 20, tối đa 50)")),
                    ("max_payload_chars", AgentTool.Int("Cắt payload mỗi event tới số ký tự này (mặc định 1500, tối đa 8000)"))),
                Handler = (a, ct) => Task.FromResult(GetNodeEvents(env, a))
            },
            new()
            {
                Name = "get_event",
                Description = "Đọc ĐẦY ĐỦ một event theo id (payload không bị cắt, có thể phân đoạn bằng offset).",
                Parameters = AgentTool.Obj(new[] { "id" },
                    ("id", AgentTool.Str("id của event")),
                    runIdP,
                    ("offset", AgentTool.Int("Vị trí ký tự bắt đầu đọc payload (mặc định 0)")),
                    ("max_chars", AgentTool.Int("Số ký tự tối đa trả về (mặc định 12000, tối đa 30000)"))),
                Handler = (a, ct) => Task.FromResult(GetEvent(env, a))
            },
            new()
            {
                Name = "search_events",
                Description = "Tìm event có chứa một đoạn văn bản (trong payload, event_type hoặc id), không phân biệt hoa thường. Dùng để lần theo một giá trị (mã đơn, id, tên trường...) qua các node.",
                Parameters = AgentTool.Obj(new[] { "text" },
                    ("text", AgentTool.Str("Đoạn văn bản cần tìm")),
                    runIdP,
                    ("node_key", AgentTool.Str("Chỉ tìm trong node này (tuỳ chọn)")),
                    ("event_type", AgentTool.Str("Chỉ tìm trong event_type này (tuỳ chọn)")),
                    ("limit", AgentTool.Int("Số kết quả tối đa (mặc định 15, tối đa 40)"))),
                Handler = (a, ct) => Task.FromResult(SearchEvents(env, a))
            },
            new()
            {
                Name = "get_run_overview",
                Description = "Tổng quan một run: với mỗi node trong workflow (và node lạ không có trong định nghĩa) cho biết số event, thời điểm đầu/cuối, thống kê event_type, số event có từ khoá nghi vấn (error/fail/timeout...).",
                Parameters = AgentTool.Obj(null, runIdP),
                Handler = (a, ct) => Task.FromResult(RunOverview(env, a))
            },
            new()
            {
                Name = "list_runs",
                Description = "Liệt kê các workflow_run_id có trong file log.",
                Parameters = AgentTool.Obj(null),
                Handler = (a, ct) => Task.FromResult(ListRuns(env))
            }
        };
    }

    public static List<AgentTool> BuildSavedResultTools(ToolEnv env)
    {
        return new List<AgentTool>
        {
            new()
            {
                Name = "list_saved_results",
                Description = "Liệt kê kết quả phân tích ĐÃ LƯU của một run (verdict + tóm tắt từng node và tổng kết workflow).",
                Parameters = AgentTool.Obj(null, ("run_id", AgentTool.Str("workflow_run_id (bỏ trống = run hiện tại; 'all' = mọi run)"))),
                Handler = (a, ct) => Task.FromResult(ListSaved(env, a))
            },
            new()
            {
                Name = "get_saved_result",
                Description = "Đọc chi tiết kết quả phân tích đã lưu của một node (hoặc '__workflow__' cho tổng kết toàn workflow): tóm tắt, các phép kiểm tra, vấn đề, bằng chứng (event id + quote).",
                Parameters = AgentTool.Obj(new[] { "node_key" },
                    ("node_key", AgentTool.Str("node_key hoặc __workflow__")),
                    ("run_id", AgentTool.Str("workflow_run_id (bỏ trống = run hiện tại)"))),
                Handler = (a, ct) => Task.FromResult(GetSaved(env, a))
            },
            new()
            {
                Name = "search_saved_results",
                Description = "Tìm theo từ khoá trong TẤT CẢ kết quả phân tích đã lưu (tóm tắt, vấn đề, quote...). Dùng đầu tiên khi người dùng hỏi về một chủ đề.",
                Parameters = AgentTool.Obj(new[] { "query" },
                    ("query", AgentTool.Str("Từ khoá, cách nhau bằng dấu cách")),
                    ("run_id", AgentTool.Str("Giới hạn trong một run (tuỳ chọn)")),
                    ("limit", AgentTool.Int("Số kết quả tối đa (mặc định 8)"))),
                Handler = (a, ct) => Task.FromResult(SearchSaved(env, a))
            },
            new()
            {
                Name = "get_workflow_definition",
                Description = "Đọc định nghĩa workflow do người dùng mô tả (các node, thứ tự, ý nghĩa, input/output kỳ vọng).",
                Parameters = AgentTool.Obj(null),
                Handler = (a, ct) => Task.FromResult(WorkflowText(env.Workflow))
            }
        };
    }

    /// <summary>Tool tra cứu kết quả phân tích TỪNG DÒNG LOG đã lưu và ngữ cảnh tích luỹ của run.</summary>
    public static List<AgentTool> BuildEventAnalysisTools(ToolEnv env)
    {
        var runIdP = ("run_id", AgentTool.Str("workflow_run_id (bỏ trống = run hiện tại)"));
        return new List<AgentTool>
        {
            new()
            {
                Name = "list_event_analyses",
                Description = "Liệt kê kết quả phân tích ĐÃ LƯU của từng dòng log (theo thời gian tăng dần): verdict + tóm tắt 1 dòng. Có thể lọc theo node_key/verdict và phân trang. Dùng để xem lại chuyện gì đã xảy ra ở các bước trước.",
                Parameters = AgentTool.Obj(null,
                    runIdP,
                    ("node_key", AgentTool.Str("Chỉ lấy event của node này (tuỳ chọn)")),
                    ("verdict", AgentTool.Str("Chỉ lấy verdict này (tuỳ chọn)", "pass", "warning", "fail", "inconclusive")),
                    ("offset", AgentTool.Int("Bỏ qua bao nhiêu kết quả đầu (mặc định 0)")),
                    ("limit", AgentTool.Int("Số kết quả tối đa (mặc định 30, tối đa 100)"))),
                Handler = (a, ct) => Task.FromResult(ListEventAnalyses(env, a))
            },
            new()
            {
                Name = "get_event_analysis",
                Description = "Đọc chi tiết kết quả phân tích đã lưu của MỘT dòng log theo id: tóm tắt, phép kiểm tra, vấn đề, node liên quan, dữ kiện ghi nhận, bằng chứng.",
                Parameters = AgentTool.Obj(new[] { "id" }, ("id", AgentTool.Str("id của event")), runIdP),
                Handler = (a, ct) => Task.FromResult(GetEventAnalysis(env, a))
            },
            new()
            {
                Name = "search_event_analyses",
                Description = "Tìm theo từ khoá trong kết quả phân tích từng dòng log đã lưu (tóm tắt, vấn đề, dữ kiện, quote...).",
                Parameters = AgentTool.Obj(new[] { "query" },
                    ("query", AgentTool.Str("Từ khoá, cách nhau bằng dấu cách")),
                    runIdP,
                    ("node_key", AgentTool.Str("Giới hạn trong node này (tuỳ chọn)")),
                    ("limit", AgentTool.Int("Số kết quả tối đa (mặc định 10)"))),
                Handler = (a, ct) => Task.FromResult(SearchEventAnalyses(env, a))
            },
            new()
            {
                Name = "get_run_context",
                Description = "Đọc NGỮ CẢNH TÍCH LUỸ của một run: tóm tắt toàn run và trạng thái từng node (do agent cập nhật sau mỗi dòng log).",
                Parameters = AgentTool.Obj(null, runIdP),
                Handler = (a, ct) => Task.FromResult(GetRunContext(env, a))
            }
        };
    }

    static EventAnalysisRepository Repo(ToolEnv env)
        => env.EventResults ?? throw new ToolException("Chưa có kết quả phân tích từng dòng log.");

    static string RunOrDefault(ToolEnv env, JsonObject a)
        => a.Str("run_id") ?? env.DefaultRunId() ?? (env.Logs.Runs.Count == 1 ? env.Logs.Runs[0].RunId : throw new ToolException("Cần run_id."));

    static string ListEventAnalyses(ToolEnv env, JsonObject a)
    {
        var run = RunOrDefault(env, a);
        IEnumerable<EventAnalysis> list = Repo(env).ForRun(run);
        var node = a.Str("node_key");
        if (node != null) list = list.Where(x => LogStore.KeyEquals(x.NodeKey, node));
        var verdict = a.Str("verdict");
        if (verdict != null) list = list.Where(x => string.Equals(x.Verdict.ToString(), verdict, StringComparison.OrdinalIgnoreCase));
        var all = list.ToList();
        if (all.Count == 0) return $"Chưa có kết quả phân tích từng dòng log nào cho run '{run}'" + (node != null ? $", node '{node}'" : "") + ".";
        var offset = Math.Max(0, a.Int("offset", 0));
        var limit = Math.Clamp(a.Int("limit", 30), 1, 100);
        var sb = new StringBuilder();
        sb.AppendLine($"Run {run}: {all.Count} kết quả (hiện {Math.Min(limit, Math.Max(0, all.Count - offset))} từ vị trí {offset}; thời gian tăng dần)");
        foreach (var x in all.Skip(offset).Take(limit)) sb.AppendLine("- " + EventAnalysisFormatter.OneLine(x));
        if (offset + limit < all.Count) sb.AppendLine($"(còn tiếp: gọi lại với offset={offset + limit})");
        return sb.ToString();
    }

    static string GetEventAnalysis(ToolEnv env, JsonObject a)
    {
        var id = a.Str("id") ?? throw new ToolException("Thiếu id.");
        var x = Repo(env).Find(id, a.Str("run_id") ?? env.DefaultRunId());
        return x == null ? $"Chưa có kết quả phân tích đã lưu cho event id='{id}' (có thể event này chưa được duyệt tới)." : EventAnalysisFormatter.ToText(x);
    }

    static string SearchEventAnalyses(ToolEnv env, JsonObject a)
    {
        var q = a.Str("query") ?? throw new ToolException("Thiếu query.");
        var run = a.Str("run_id") ?? env.DefaultRunId();
        var hits = Repo(env).Search(q, run, a.Str("node_key"), Math.Clamp(a.Int("limit", 10), 1, 30));
        if (hits.Count == 0) return $"Không có kết quả phân tích từng dòng log nào khớp '{q}'.";
        var sb = new StringBuilder();
        foreach (var (x, score, snip) in hits)
            sb.AppendLine($"- [event:{x.EventId}] #{x.Seq} {x.NodeKey}/{x.EventType} {x.Verdict} khớp={score}: …{snip}…");
        sb.AppendLine("Dùng get_event_analysis để xem chi tiết.");
        return sb.ToString();
    }

    static string GetRunContext(ToolEnv env, JsonObject a)
        => EventAnalysisFormatter.ContextText(Repo(env).GetContext(RunOrDefault(env, a)));

    // ------------------------------------------------------------------ handlers

    static string GetNodeEvents(ToolEnv env, JsonObject a)
    {
        var run = env.ResolveRun(a);
        var node = a.Str("node_key") ?? throw new ToolException("Thiếu node_key.");
        var type = a.Str("event_type");
        var page = Math.Max(1, a.Int("page", 1));
        var size = Math.Clamp(a.Int("page_size", 20), 1, 50);
        var maxPayload = Math.Clamp(a.Int("max_payload_chars", 1500), 100, 8000);

        var list = env.Logs.GetNodeEvents(run, node, type);
        if (list.Count == 0)
        {
            var present = env.Logs.Runs.First(r => r.RunId == run).NodeKeys;
            return $"Không có event nào cho node_key='{node}'" + (type != null ? $", event_type='{type}'" : "") +
                   $" trong run '{run}'. node_key có trong run này: {string.Join(", ", present)}";
        }
        var pages = (list.Count + size - 1) / size;
        if (page > pages) return $"Trang {page} vượt quá số trang ({pages}). Tổng {list.Count} event.";
        var slice = list.Skip((page - 1) * size).Take(size).ToList();
        var sb = new StringBuilder();
        sb.AppendLine($"run={run} node={node} event_type={(type ?? "*")} | tổng={list.Count} | trang {page}/{pages} (event {(page - 1) * size + 1}-{(page - 1) * size + slice.Count}, thời gian tăng dần)");
        foreach (var e in slice) sb.AppendLine(LogStore.FormatEvent(e, maxPayload));
        if (page < pages) sb.AppendLine($"(còn trang {page + 1}…{pages})");
        return sb.ToString();
    }

    static string GetEvent(ToolEnv env, JsonObject a)
    {
        var id = a.Str("id") ?? throw new ToolException("Thiếu id.");
        var pref = a.Str("run_id") ?? env.DefaultRunId();
        var e = env.Logs.FindById(id, pref) ?? throw new ToolException($"Không có event id='{id}'.");
        var offset = Math.Max(0, a.Int("offset", 0));
        var max = Math.Clamp(a.Int("max_chars", 12000), 500, 30000);
        var payload = e.PayloadText;
        var sb = new StringBuilder();
        sb.AppendLine($"[id={e.Id}] run={e.WorkflowRunId} time={e.CreatedAtRaw} node={e.NodeKey} type={e.EventType} (payload dài {payload.Length:N0} ký tự)");
        if (offset >= payload.Length && payload.Length > 0) return sb + "offset vượt quá độ dài payload.";
        var len = Math.Min(max, payload.Length - offset);
        sb.AppendLine("payload: " + payload.Substring(offset, len));
        if (offset + len < payload.Length) sb.AppendLine($"(còn tiếp: gọi lại với offset={offset + len})");
        return sb.ToString();
    }

    static string SearchEvents(ToolEnv env, JsonObject a)
    {
        var text = a.Str("text") ?? throw new ToolException("Thiếu text.");
        var run = env.ResolveRun(a);
        var limit = Math.Clamp(a.Int("limit", 15), 1, 40);
        var hits = env.Logs.Search(run, a.Str("node_key"), a.Str("event_type"), text).ToList();
        if (hits.Count == 0) return $"Không tìm thấy '{text}' trong run '{run}'.";
        var sb = new StringBuilder();
        sb.AppendLine($"Tìm '{text}' trong run {run}: {hits.Count} event khớp (hiện {Math.Min(limit, hits.Count)}, thời gian tăng dần)");
        foreach (var e in hits.Take(limit))
        {
            var p = e.PayloadText;
            var idx = p.IndexOf(text, StringComparison.OrdinalIgnoreCase);
            string snip;
            if (idx < 0) snip = JsonUtil.Truncate(p, 200);
            else
            {
                var from = Math.Max(0, idx - 160);
                var to = Math.Min(p.Length, idx + text.Length + 160);
                snip = (from > 0 ? "…" : "") + p.Substring(from, to - from) + (to < p.Length ? "…" : "");
            }
            sb.AppendLine($"[id={e.Id}] time={e.CreatedAtRaw} node={e.NodeKey} type={e.EventType}\n  …{snip}");
        }
        return sb.ToString();
    }

    static string RunOverview(ToolEnv env, JsonObject a)
    {
        var run = env.ResolveRun(a);
        var info = env.Logs.Runs.First(r => r.RunId == run);
        var sb = new StringBuilder();
        sb.AppendLine($"Run {run}: {info.EventCount} event, từ {info.StartText} đến {info.EndText}");
        var defined = env.Workflow.Nodes.Select(n => n.Key).ToList();
        foreach (var key in defined.Concat(info.NodeKeys.Where(k => !defined.Any(d => LogStore.KeyEquals(d, k)))))
        {
            var isDefined = defined.Any(d => LogStore.KeyEquals(d, key));
            var st = env.Logs.GetNodeStats(run, key);
            sb.Append($"- {key}{(isDefined ? "" : "  (KHÔNG có trong định nghĩa workflow)")}: ");
            if (st.Count == 0) { sb.AppendLine("không có event."); continue; }
            sb.AppendLine($"{st.Count} event, {st.FirstTime} (id {st.FirstId}) → {st.LastTime} (id {st.LastId}); " +
                          $"event_type: {string.Join(", ", st.EventTypeCounts.Select(k => $"{k.Key}×{k.Value}"))}; " +
                          $"nghi vấn: {st.SuspiciousCount}" + (st.SuspiciousCount > 0 ? $" (id {string.Join(",", st.SuspiciousIds)})" : ""));
        }
        return sb.ToString();
    }

    static string ListRuns(ToolEnv env)
    {
        if (env.Logs.Runs.Count == 0) return "Chưa nạp file log.";
        var sb = new StringBuilder();
        foreach (var r in env.Logs.Runs)
            sb.AppendLine($"- {r.RunId}: {r.EventCount} event, {r.StartText} → {r.EndText}, nodes: {r.NodeKeysText}");
        return sb.ToString();
    }

    static string ListSaved(ToolEnv env, JsonObject a)
    {
        var run = a.Str("run_id");
        IEnumerable<NodeResult> items;
        if (string.Equals(run, "all", StringComparison.OrdinalIgnoreCase)) items = env.Results.Snapshot();
        else
        {
            run ??= env.DefaultRunId() ?? (env.Logs.Runs.Count == 1 ? env.Logs.Runs[0].RunId : null);
            if (run == null) items = env.Results.Snapshot();
            else items = env.Results.ForRun(run);
        }
        var list = items.OrderBy(r => r.RunId).ThenBy(r => r.IsWorkflowLevel ? 1 : 0).ToList();
        if (list.Count == 0) return "Chưa có kết quả phân tích nào được lưu.";
        var sb = new StringBuilder();
        foreach (var r in list)
            sb.AppendLine($"- [result:{r.RunId}/{r.NodeKey}] verdict={r.Verdict} | issues={r.Issues.Count} | {JsonUtil.Truncate(r.Summary.Replace("\n", " "), 220)}");
        return sb.ToString();
    }

    static string GetSaved(ToolEnv env, JsonObject a)
    {
        var node = a.Str("node_key") ?? throw new ToolException("Thiếu node_key.");
        var run = a.Str("run_id") ?? env.DefaultRunId() ?? (env.Logs.Runs.Count == 1 ? env.Logs.Runs[0].RunId : null)
                  ?? throw new ToolException("Cần run_id.");
        var r = env.Results.Get(run, node);
        if (r == null)
        {
            var have = env.Results.ForRun(run).Select(x => x.NodeKey);
            return $"Chưa có kết quả đã lưu cho node '{node}' của run '{run}'. Đã có: {string.Join(", ", have)}";
        }
        return ResultFormatter.ToText(r);
    }

    static string SearchSaved(ToolEnv env, JsonObject a)
    {
        var q = a.Str("query") ?? throw new ToolException("Thiếu query.");
        var hits = env.Results.Search(q, a.Str("run_id"), Math.Clamp(a.Int("limit", 8), 1, 20));
        if (hits.Count == 0) return $"Không có kết quả đã lưu nào khớp '{q}'. Có thể thử từ khoá khác hoặc đọc log gốc bằng search_events.";
        var sb = new StringBuilder();
        foreach (var (r, score, snip) in hits)
            sb.AppendLine($"- [result:{r.RunId}/{r.NodeKey}] verdict={r.Verdict} khớp={score}: …{snip}…");
        sb.AppendLine("Dùng get_saved_result để xem chi tiết.");
        return sb.ToString();
    }

    public static string WorkflowText(WorkflowDefinition wf)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Workflow: {wf.Name}");
        if (!string.IsNullOrWhiteSpace(wf.Description)) sb.AppendLine($"Mô tả: {wf.Description}");
        sb.AppendLine("Các node theo thứ tự chạy:");
        foreach (var n in wf.Nodes)
        {
            sb.AppendLine($"{n.Order}. node_key={n.Key}" + (string.IsNullOrWhiteSpace(n.Name) ? "" : $" ({n.Name})"));
            if (!string.IsNullOrWhiteSpace(n.Description)) sb.AppendLine($"   Ý nghĩa: {n.Description}");
            if (!string.IsNullOrWhiteSpace(n.Inputs)) sb.AppendLine($"   Input kỳ vọng: {n.Inputs}");
            if (!string.IsNullOrWhiteSpace(n.Outputs)) sb.AppendLine($"   Output kỳ vọng: {n.Outputs}");
            if (!string.IsNullOrWhiteSpace(n.EventTypes)) sb.AppendLine($"   event_type kỳ vọng: {n.EventTypes}");
            if (!string.IsNullOrWhiteSpace(n.Criteria)) sb.AppendLine($"   Tiêu chí/ghi chú: {n.Criteria}");
        }
        return sb.ToString();
    }

    // ------------------------------------------------------------------ submit_event_analysis

    /// <summary>Tool kết thúc cho lượt phân tích MỘT dòng log: kết luận + cập nhật ngữ cảnh cho lượt sau.</summary>
    public static AgentTool BuildSubmitEventAnalysisTool()
    {
        var ids = AgentTool.Arr(AgentTool.Str("event id"), "Danh sách id của event làm bằng chứng");
        var schema = AgentTool.Obj(new[] { "verdict", "summary", "digest", "run_state", "node_state" },
            ("verdict", AgentTool.Str("Kết luận chung cho CẢ LÔ event đang phân tích (= mức xấu nhất trong các event): pass | warning | fail | inconclusive", "pass", "warning", "fail", "inconclusive")),
            ("summary", AgentTool.Str("1-4 câu: cả lô event này nói lên điều gì, đúng/sai so với đặc tả node, mô tả tổng thể và kết quả các bước trước.")),
            ("events", AgentTool.Arr(AgentTool.Obj(new[] { "event_id", "verdict", "note" },
                ("event_id", AgentTool.Str("id của event trong lô")),
                ("verdict", AgentTool.Str("Kết luận cho RIÊNG event này: pass | warning | fail | inconclusive", "pass", "warning", "fail", "inconclusive")),
                ("note", AgentTool.Str("Nhận xét ngắn ≤140 ký tự riêng cho event này (nó là gì, có bất thường không)"))),
                "BẮT BUỘC: một mục cho MỖI event trong lô (đủ và đúng id), theo thứ tự thời gian")),
            ("checks", AgentTool.Arr(AgentTool.Obj(new[] { "name", "status", "detail", "evidence_ids" },
                ("name", AgentTool.Str("Tên phép kiểm tra, vd: 'Input khớp output node trước'")),
                ("status", AgentTool.Str("pass | fail | warn | unknown", "pass", "fail", "warn", "unknown")),
                ("detail", AgentTool.Str("Kỳ vọng gì, thực tế thế nào")),
                ("evidence_ids", ids)),
                "Các phép kiểm tra đã thực hiện cho event này (bỏ trống nếu event chỉ mang tính thủ tục)")),
            ("issues", AgentTool.Arr(AgentTool.Obj(new[] { "severity", "description", "evidence_ids" },
                ("severity", AgentTool.Str("critical | major | minor | info", "critical", "major", "minor", "info")),
                ("description", AgentTool.Str("Mô tả vấn đề")),
                ("evidence_ids", ids)),
                "Vấn đề MỚI phát hiện ở event này (để trống nếu không có)")),
            ("evidence", AgentTool.Arr(AgentTool.Obj(new[] { "event_id", "quote" },
                ("event_id", AgentTool.Str("id của event trong log (event hiện tại hoặc event trước đó)")),
                ("quote", AgentTool.Str("Trích NGUYÊN VĂN ≤200 ký tự từ event_payload_json hoặc event_type của event đó")),
                ("note", AgentTool.Str("Đoạn trích chứng minh điều gì"))),
                "Bằng chứng: mọi evidence_ids ở trên phải có mặt ở đây")),
            ("related_nodes", AgentTool.Arr(AgentTool.Obj(new[] { "node_key", "relation" },
                ("node_key", AgentTool.Str("node_key của node liên quan")),
                ("relation", AgentTool.Str("Quan hệ, vd: 'nhận output của', 'bàn giao cho', 'retry của', 'cùng mã đơn với'")),
                ("note", AgentTool.Str("Ghi chú ngắn (tuỳ chọn)"))),
                "Event này liên quan tới node nào khác (trước/sau/song song)? Để trống nếu chỉ liên quan node của chính nó")),
            ("facts", AgentTool.Arr(AgentTool.Str("Một dữ kiện ≤200 ký tự"),
                "Tối đa 5 dữ kiện quan trọng rút từ event cần mang theo cho các bước sau (mã đơn, tổng tiền, trạng thái, tham số...)")),
            ("digest", AgentTool.Str("MỘT dòng ≤160 ký tự tóm tắt event; sẽ được đưa vào ngữ cảnh các lượt sau")),
            ("run_state", AgentTool.Str("VIẾT LẠI toàn bộ tóm tắt tình trạng run đến hết event này (≤1200 ký tự): đã xảy ra gì, node nào xong/đang chạy, vấn đề đang mở, việc cần xác nhận về sau. Phải giữ lại mọi vấn đề đang mở từ ngữ cảnh cũ trừ khi đã được giải quyết.")),
            ("node_state", AgentTool.Str("VIẾT LẠI trạng thái của node chứa event này đến hết event này (≤500 ký tự): node đã làm gì, input/output đã thấy, đúng/sai.")));
        return new AgentTool
        {
            Name = SubmitEventAnalysis,
            Description = "Nộp kết quả phân tích lô event hiện tại (một hoặc nhiều event liên tiếp cùng node) KÈM cập nhật ngữ cảnh cho lượt sau. Gọi đúng MỘT lần.",
            Parameters = schema,
            Handler = (a, ct) => Task.FromResult("ok")
        };
    }

    // ------------------------------------------------------------------ submit_verdict

    public static AgentTool BuildSubmitVerdictTool()
    {
        var ids = AgentTool.Arr(AgentTool.Str("event id"), "Danh sách id của event làm bằng chứng");
        var schema = AgentTool.Obj(new[] { "verdict", "summary", "checks", "evidence" },
            ("verdict", AgentTool.Str("Kết luận cuối: pass | warning | fail | inconclusive", "pass", "warning", "fail", "inconclusive")),
            ("summary", AgentTool.Str("Tóm tắt kết luận 2-6 câu, nêu rõ lý do.")),
            ("input_observed", AgentTool.Str("Input thực tế quan sát được trong log (ngắn gọn)")),
            ("output_observed", AgentTool.Str("Output thực tế quan sát được trong log (ngắn gọn)")),
            ("checks", AgentTool.Arr(AgentTool.Obj(new[] { "name", "status", "detail", "evidence_ids" },
                ("name", AgentTool.Str("Tên phép kiểm tra, vd: 'Input đúng kỳ vọng'")),
                ("status", AgentTool.Str("pass | fail | warn | unknown", "pass", "fail", "warn", "unknown")),
                ("detail", AgentTool.Str("Giải thích cụ thể: kỳ vọng gì, thực tế thế nào")),
                ("evidence_ids", ids)),
                "Các phép kiểm tra đã thực hiện (cả đạt lẫn không đạt)")),
            ("issues", AgentTool.Arr(AgentTool.Obj(new[] { "severity", "description", "evidence_ids" },
                ("severity", AgentTool.Str("critical | major | minor | info", "critical", "major", "minor", "info")),
                ("description", AgentTool.Str("Mô tả vấn đề")),
                ("evidence_ids", ids)),
                "Các vấn đề phát hiện (để trống nếu không có)")),
            ("evidence", AgentTool.Arr(AgentTool.Obj(new[] { "event_id", "quote" },
                ("event_id", AgentTool.Str("id của event trong log")),
                ("quote", AgentTool.Str("Trích NGUYÊN VĂN ≤200 ký tự từ event_payload_json hoặc event_type của event đó")),
                ("note", AgentTool.Str("Đoạn trích này chứng minh điều gì"))),
                "Bằng chứng: mọi evidence_ids ở trên phải có mặt ở đây")));
        return new AgentTool
        {
            Name = SubmitVerdict,
            Description = "Nộp kết luận cuối cùng. Chỉ gọi MỘT lần khi đã đọc đủ log.",
            Parameters = schema,
            Handler = (a, ct) => Task.FromResult("ok")
        };
    }
}
