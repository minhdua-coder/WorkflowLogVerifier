using System.Text;
using WorkflowLogVerifier.Core.Llm;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.Core.Analysis;

/// <summary>
/// Phân tích một run bằng cách DUYỆT TUẦN TỰ TỪNG DÒNG LOG theo thời gian. Với mỗi event, agent được cung cấp:
/// node của event + mô tả node, mô tả tổng thể workflow, kết quả các bước trước (ngữ cảnh tích luỹ), node liên quan.
/// Kết quả từng event và ngữ cảnh tích luỹ được lưu lại để đính vào lượt phân tích tiếp theo.
/// Sau khi duyệt hết: gộp theo node và đánh giá tổng thể workflow.
/// </summary>
public sealed class AnalysisEngine
{
    /// <summary>Số ký tự payload của event hiện tại đưa thẳng vào prompt (phần còn lại đọc bằng get_event).</summary>
    public const int PayloadBudget = 6000;
    public const int RecentWindow = 8;
    public const int SameNodeWindow = 5;
    public const int MaxOpenIssues = 25;
    const int MaxStepsPerEvent = 6;
    const int MaxConsecutiveFailures = 3;

    readonly LogStore _logs;
    readonly WorkflowDefinition _wf;
    readonly ResultRepository _results;
    readonly EventAnalysisRepository _events;
    readonly LlmSettings _settings;
    readonly Func<LlmClient> _clientFactory;

    public AnalysisEngine(LogStore logs, WorkflowDefinition wf, ResultRepository results, EventAnalysisRepository events,
                          LlmSettings settings, Func<LlmClient>? clientFactory = null)
    {
        _logs = logs;
        _wf = wf;
        _results = results;
        _events = events;
        _settings = settings;
        _clientFactory = clientFactory ?? (() => new LlmClient(settings));
    }

    IReadOnlyList<string> _excluded = Array.Empty<string>();

    /// <summary>
    /// Các node KHÔNG được chọn phân tích (mặc định rỗng = phân tích tất cả). Event của những node này bị bỏ qua
    /// (không gọi LLM, không có kết quả), và danh sách này được đưa vào ngữ cảnh cho LLM biết phạm vi phân tích.
    /// </summary>
    public IReadOnlyList<string> ExcludedNodes
    {
        get => _excluded;
        set => _excluded = (value ?? Array.Empty<string>()).Where(s => !string.IsNullOrWhiteSpace(s))
                                                           .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }

    public bool IsExcluded(string nodeKey) => _excluded.Any(x => LogStore.KeyEquals(x, nodeKey));

    static bool SameNodes(IEnumerable<string> a, IEnumerable<string> b)
        => a.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(b);

    ToolEnv Env(string runId) => new()
    {
        Logs = _logs,
        Workflow = _wf,
        Results = _results,
        EventResults = _events,
        DefaultRunId = () => runId
    };

    // Tool cho lượt phân tích MỘT event: đọc log gốc khi cần + tra lại kết quả các bước trước + nộp kết quả.
    List<AgentTool> EventTools(string runId)
    {
        var env = Env(runId);
        var tools = LogTools.BuildLogTools(env).Where(t => t.Name is "get_event" or "get_node_events" or "search_events").ToList();
        tools.AddRange(LogTools.BuildEventAnalysisTools(env).Where(t => t.Name != "get_run_context"));
        tools.Add(LogTools.BuildSubmitEventAnalysisTool());
        return tools;
    }

    // Tool cho bước tổng kết workflow.
    List<AgentTool> WorkflowTools(string runId)
    {
        var env = Env(runId);
        var tools = LogTools.BuildLogTools(env);
        tools.AddRange(LogTools.BuildSavedResultTools(env).Where(t => t.Name != "get_workflow_definition"));
        tools.AddRange(LogTools.BuildEventAnalysisTools(env));
        tools.Add(LogTools.BuildSubmitVerdictTool());
        return tools;
    }

    // ================================================================== duyệt từng dòng log

    /// <summary>
    /// Duyệt toàn bộ event của run theo thời gian. <paramref name="restart"/>=false: tiếp tục từ event chưa được phân tích
    /// (dùng ngữ cảnh đã lưu). Xong thì gộp theo node và tổng kết workflow.
    /// </summary>
    public async Task AnalyzeRunAsync(string runId, bool restart, Action<string> trace, Action<int, int> progress, CancellationToken ct)
    {
        var all = _logs.GetRunEvents(runId).ToList();
        // Chỉ các event của node ĐƯỢC CHỌN mới được phân tích; idx = vị trí thật trong run (để Seq/trích dẫn ổn định).
        var work = new List<(LogEvent ev, int idx)>();
        for (var k = 0; k < all.Count; k++)
            if (!IsExcluded(all[k].NodeKey)) work.Add((all[k], k));
        var skipped = all.Count - work.Count;
        var total = work.Count + 1;
        if (restart)
        {
            _events.RemoveRun(runId);
            _results.RemoveRun(runId);
        }
        else
        {
            var removed = _events.RemoveWhere(runId, a => IsExcluded(a.NodeKey));
            if (removed > 0) trace($"ℹ Đã xoá {removed} kết quả cũ của các node bỏ chọn ({string.Join(", ", _excluded)}).");
        }

        // Phần đã phân tích liên tục từ đầu (trong số event được chọn)
        var existing = _events.ForRun(runId).ToDictionary(a => a.EventId);
        var start = 0;
        while (start < work.Count && existing.ContainsKey(work[start].ev.Id)) start++;
        if (start < work.Count) _events.RemoveFrom(runId, work[start].idx + 1); // bỏ kết quả "mồ côi" sau chỗ đứt (nếu có)

        var ctx = _events.GetContext(runId);
        if (ctx == null || ctx.ProcessedCount != start || !SameNodes(ctx.ExcludedNodes, _excluded))
        {
            ctx = RebuildContext(runId, work.Count, start);
            if (start > 0) trace($"ℹ Khôi phục ngữ cảnh từ {start} kết quả đã lưu (không có ngữ cảnh khớp hoặc phạm vi node đã đổi).");
        }
        ctx.TotalEvents = work.Count;
        ctx.SkippedCount = skipped;
        ctx.ExcludedNodes = _excluded.ToList();
        ctx.Completed = false;
        _events.SetContext(ctx);

        var system = Prompts.EventSystem(_settings, _wf, runId, work.Count, _excluded, skipped);
        if (skipped > 0)
            trace($"ℹ Phạm vi: bỏ qua {skipped} event của node không chọn ({string.Join(", ", _excluded)}); phân tích {work.Count}/{all.Count} event.");
        if (start > 0) trace($"▶ Tiếp tục từ event thứ {start + 1}/{work.Count} (đã có {start} kết quả).");
        else trace($"▶ Duyệt {work.Count} event của run {runId} theo thời gian.");

        var failures = 0;
        for (var w = start; w < work.Count; w++)
        {
            ct.ThrowIfCancellationRequested();
            progress(w, total);
            var (ev, i) = work[w];
            EventAnalysis a;
            try
            {
                a = await AnalyzeEventAsync(runId, all, i, ctx, system, trace, ct);
                failures = 0;
            }
            catch (AgentException ex)
            {
                // Agent không nộp được kết quả cho event này → lưu 'chưa kết luận' rồi đi tiếp. Lỗi LLM/mạng/xác thực thì dừng hẳn.
                trace($"   ⚠ {ex.Message}");
                a = new EventAnalysis
                {
                    RunId = runId, EventId = ev.Id, Seq = i + 1, NodeKey = ev.NodeKey, EventType = ev.EventType, Time = ev.CreatedAtRaw,
                    Verdict = Verdict.Inconclusive, Model = _settings.Model,
                    Summary = "Phân tích không hoàn tất: " + ex.Message,
                    Digest = "(không phân tích được event này)"
                };
                if (++failures >= MaxConsecutiveFailures)
                {
                    _events.Upsert(a);
                    throw new AgentException($"Dừng: {failures} event liên tiếp không phân tích được. Lỗi gần nhất: {ex.Message}");
                }
            }
            _events.Upsert(a);

            ctx.ProcessedCount = w + 1;
            ctx.LastEventId = ev.Id;
            ctx.UpdatedUtc = DateTime.UtcNow;
            _events.SetContext(ctx);
        }

        ctx.Completed = true;
        _events.SetContext(ctx);
        await FinalizeAsync(runId, trace, progress, ct, work.Count, total);
    }

    /// <summary>Gộp kết quả từng event thành kết luận theo node rồi đánh giá tổng thể (không duyệt lại log).</summary>
    public async Task FinalizeAsync(string runId, Action<string> trace, Action<int, int>? progress, CancellationToken ct,
                                    int? done = null, int? total = null)
    {
        var n = _logs.GetRunEvents(runId).Count(e => !IsExcluded(e.NodeKey));
        BuildNodeResults(runId, trace);
        progress?.Invoke(done ?? n, total ?? n + 1);
        await AnalyzeWorkflowAsync(runId, trace, ct);
        progress?.Invoke(total ?? n + 1, total ?? n + 1);
    }

    RunContext RebuildContext(string runId, int totalToAnalyze, int processed)
    {
        var ctx = new RunContext { RunId = runId, TotalEvents = totalToAnalyze, ProcessedCount = processed };
        var list = _events.ForRun(runId); // các kết quả còn lại đều là phần liên tục đã phân tích, thuộc node được chọn
        if (list.Count > 0)
        {
            ctx.LastEventId = list[^1].EventId;
            ctx.RunState = "(khôi phục từ kết quả đã lưu) " + string.Join(" | ", list.TakeLast(15).Select(a => $"#{a.Seq} {a.NodeKey}: {a.Digest}"));
            foreach (var g in list.GroupBy(a => a.NodeKey, StringComparer.OrdinalIgnoreCase))
                ctx.NodeStates[g.Key] = string.Join(" | ", g.TakeLast(4).Select(a => a.Digest));
        }
        return ctx;
    }

    // ------------------------------------------------------------------ một event

    async Task<EventAnalysis> AnalyzeEventAsync(string runId, List<LogEvent> events, int index, RunContext ctx,
                                                string system, Action<string> trace, CancellationToken ct)
    {
        var ev = events[index];
        trace($"━━ #{index + 1}/{events.Count}  id={ev.Id}  node={ev.NodeKey}  type={ev.EventType}");

        var user = BuildEventPrompt(runId, events, index, ctx);
        var s = _settings.Clone();
        s.MaxToolSteps = Math.Min(Math.Max(3, s.MaxToolSteps), MaxStepsPerEvent);

        using var client = _clientFactory();
        var loop = new AgentLoop(client, s);
        var run = await loop.RunAsync(system, user, EventTools(runId), LogTools.SubmitEventAnalysis, trace, ct);
        var args = run.TerminalArgs!;

        var a = ToAnalysis(args, ev, index + 1, runId);
        a.TotalTokens = run.TotalTokens;

        // cập nhật ngữ cảnh tích luỹ cho lượt sau
        var rs = args.Str("run_state");
        ctx.RunState = JsonUtil.Truncate(string.IsNullOrWhiteSpace(rs)
            ? (ctx.RunState + " | " + a.Digest).Trim(' ', '|')
            : rs, 2500);
        var ns = args.Str("node_state");
        if (!string.IsNullOrWhiteSpace(ns)) ctx.NodeStates[ev.NodeKey] = JsonUtil.Truncate(ns, 900);

        var bad = a.UnverifiedEvidenceCount;
        trace($"   → {a.Verdict}: {JsonUtil.Truncate(a.Digest.Replace("\n", " "), 160)}" + (bad > 0 ? $" — ⚠ {bad} trích dẫn không khớp log" : ""));
        return a;
    }

    EventAnalysis ToAnalysis(System.Text.Json.Nodes.JsonObject args, LogEvent ev, int seq, string runId)
    {
        var nr = EvidenceVerifier.BuildResult(args, _logs, runId, ev.NodeKey, "", 1, _settings.Model);
        var a = new EventAnalysis
        {
            RunId = runId,
            EventId = ev.Id,
            Seq = seq,
            NodeKey = ev.NodeKey,
            EventType = ev.EventType,
            Time = ev.CreatedAtRaw,
            Verdict = nr.Verdict,
            Summary = nr.Summary,
            Checks = nr.Checks,
            Issues = nr.Issues,
            Evidence = nr.Evidence,
            Model = _settings.Model,
            AnalyzedAtUtc = DateTime.UtcNow,
            Digest = JsonUtil.Truncate((args.Str("digest") ?? nr.Summary).Replace("\n", " "), 220)
        };
        foreach (var f in args.StrList("facts").Take(5)) a.Facts.Add(JsonUtil.Truncate(f, 260));

        if (args["related_nodes"] is System.Text.Json.Nodes.JsonArray rel)
            foreach (var r in rel.OfType<System.Text.Json.Nodes.JsonObject>())
            {
                var key = r.Str("node_key");
                if (string.IsNullOrWhiteSpace(key)) continue;
                var known = _wf.Find(key)?.Key ?? key;
                if (LogStore.KeyEquals(known, ev.NodeKey) && string.IsNullOrWhiteSpace(r.Str("relation"))) continue;
                a.RelatedNodes.Add(new RelatedNodeRef { NodeKey = known, Relation = r.Str("relation") ?? "", Note = r.Str("note") ?? "" });
            }
        return a;
    }

    // ------------------------------------------------------------------ prompt cho một event

    /// <summary>Dựng tin nhắn người dùng cho lượt phân tích event thứ <paramref name="index"/> (0-based).</summary>
    public string BuildEventPrompt(string runId, List<LogEvent> events, int index, RunContext ctx)
    {
        var ev = events[index];
        var prior = _events.ForRun(runId).Where(a => a.Seq <= index).ToList(); // kết quả các event đã duyệt, theo thời gian
        var sb = new StringBuilder();

        // ---- vị trí
        sb.AppendLine("## Vị trí");
        sb.AppendLine($"Event #{index + 1}/{events.Count} của run {runId} (theo thời gian, đếm cả event của node bỏ chọn). Đã phân tích {prior.Count} event trước đó.");
        if (_excluded.Count > 0)
            sb.AppendLine($"Phạm vi phân tích: người dùng KHÔNG chọn node [{string.Join(", ", _excluded)}] — event của chúng bị bỏ qua (không có kết quả phân tích). " +
                          "Đừng coi việc thiếu kết quả của các node đó là lỗi; chỉ phân tích event hiện tại thuộc node được chọn.");
        else
            sb.AppendLine("Phạm vi phân tích: tất cả node của workflow đều được chọn.");
        sb.AppendLine();

        // ---- event hiện tại
        sb.AppendLine("## Event hiện tại cần phân tích");
        sb.AppendLine($"[id={ev.Id}] time={ev.CreatedAtRaw} node={ev.NodeKey} type={ev.EventType}");
        if (index > 0)
        {
            var p = events[index - 1];
            sb.AppendLine($"Event liền trước trong run: [id={p.Id}] node={p.NodeKey} type={p.EventType}{Delta(p, ev)}" +
                          (IsExcluded(p.NodeKey) ? " ⚠ node này BỎ CHỌN — event không được phân tích, chỉ để tham chiếu (đọc bằng get_event nếu cần)" : ""));
        }
        else sb.AppendLine("Đây là event ĐẦU TIÊN của run.");
        var prevSame = events.Take(index).LastOrDefault(e => LogStore.KeyEquals(e.NodeKey, ev.NodeKey));
        sb.AppendLine(prevSame == null
            ? "Đây là event đầu tiên của node này trong run."
            : $"Event trước của CÙNG node: [id={prevSame.Id}] type={prevSame.EventType}{Delta(prevSame, ev)}");
        sb.AppendLine("payload (đã giải mã JSON lồng/escape):");
        sb.AppendLine(JsonUtil.Truncate(ev.PayloadText, PayloadBudget, $"dùng get_event id=\"{ev.Id}\" để đọc đầy đủ"));
        sb.AppendLine();

        // ---- node chứa event
        var nodes = _wf.Nodes.ToList();
        var nodeIdx = nodes.FindIndex(n => LogStore.KeyEquals(n.Key, ev.NodeKey));
        var spec = nodeIdx >= 0 ? nodes[nodeIdx] : null;
        sb.AppendLine($"## Node chứa event này: {ev.NodeKey}" + (spec != null ? $" (node {spec.Order}/{nodes.Count} trong workflow)" : ""));
        if (spec == null)
            sb.AppendLine("⚠ node_key này KHÔNG có trong định nghĩa workflow (node lạ). Hãy nêu rõ điều này.");
        else
        {
            sb.AppendLine($"- Tên: {Or(spec.Name)}");
            sb.AppendLine($"- Ý nghĩa/nhiệm vụ: {Or(spec.Description)}");
            sb.AppendLine($"- Input kỳ vọng: {Or(spec.Inputs)}");
            sb.AppendLine($"- Output kỳ vọng: {Or(spec.Outputs)}");
            sb.AppendLine($"- event_type kỳ vọng: {Or(spec.EventTypes)}");
            sb.AppendLine($"- Tiêu chí đạt / ghi chú: {Or(spec.Criteria)}");
            if (nodeIdx > 0)
                sb.AppendLine($"- Node liền trước theo workflow: {nodes[nodeIdx - 1].Key}{Mark(nodes[nodeIdx - 1].Key)} — {Or(nodes[nodeIdx - 1].Name)}; output kỳ vọng của nó: {Or(nodes[nodeIdx - 1].Outputs)}");
            if (nodeIdx >= 0 && nodeIdx < nodes.Count - 1)
                sb.AppendLine($"- Node liền sau theo workflow: {nodes[nodeIdx + 1].Key}{Mark(nodes[nodeIdx + 1].Key)} — {Or(nodes[nodeIdx + 1].Name)}; input kỳ vọng của nó: {Or(nodes[nodeIdx + 1].Inputs)}");
        }
        sb.AppendLine();

        // ---- ngữ cảnh tích luỹ
        sb.AppendLine("## Ngữ cảnh tích luỹ từ các bước trước");
        if (prior.Count == 0)
        {
            sb.AppendLine("(chưa có — đây là event đầu tiên được phân tích)");
            return sb.ToString();
        }
        sb.AppendLine("### Tóm tắt toàn run đến nay");
        sb.AppendLine(string.IsNullOrWhiteSpace(ctx.RunState) ? "(trống)" : ctx.RunState);

        sb.AppendLine();
        sb.AppendLine("### Trạng thái các node đã xuất hiện (▶ = node của event hiện tại)");
        if (ctx.NodeStates.Count == 0) sb.AppendLine("(chưa có)");
        foreach (var kv in ctx.NodeStates)
            sb.AppendLine($"- {(LogStore.KeyEquals(kv.Key, ev.NodeKey) ? "▶ " : "")}{kv.Key}: {kv.Value}");

        var open = prior.SelectMany(a => a.Issues.Where(i => i.Severity != "info").Select(i => (a, i)))
                        .OrderBy(x => SeverityRank(x.i.Severity)).ThenByDescending(x => x.a.Seq)
                        .Take(MaxOpenIssues).ToList();
        sb.AppendLine();
        sb.AppendLine("### Vấn đề đã ghi nhận từ các event trước (kiểm tra xem event này có giải quyết/làm rõ/làm xấu thêm không)");
        if (open.Count == 0) sb.AppendLine("(chưa có)");
        foreach (var (a, i) in open)
            sb.AppendLine($"- [event:{a.EventId}] #{a.Seq} {a.NodeKey} ({i.Severity}) {i.Description}");

        sb.AppendLine();
        sb.AppendLine($"### {Math.Min(RecentWindow, prior.Count)} event liền trước (cũ → mới)");
        foreach (var a in prior.TakeLast(RecentWindow))
            sb.AppendLine("- " + EventAnalysisFormatter.OneLine(a));

        var sameNode = prior.Where(a => LogStore.KeyEquals(a.NodeKey, ev.NodeKey)).TakeLast(SameNodeWindow).ToList();
        sb.AppendLine();
        sb.AppendLine($"### Các event trước của CÙNG node {ev.NodeKey} ({sameNode.Count} gần nhất)");
        if (sameNode.Count == 0) sb.AppendLine("(chưa có)");
        foreach (var a in sameNode)
        {
            sb.AppendLine("- " + EventAnalysisFormatter.OneLine(a));
            foreach (var f in a.Facts) sb.AppendLine("    dữ kiện: " + f);
        }

        // ---- node liên quan
        var related = RelatedKeys(ev.NodeKey, nodes, nodeIdx, prior);
        sb.AppendLine();
        sb.AppendLine("### Node liên quan (theo thứ tự workflow hoặc do các bước trước nhận định)");
        if (related.Count == 0) sb.AppendLine("(không có)");
        foreach (var (key, why) in related)
        {
            ctx.NodeStates.TryGetValue(key, out var st);
            var stateText = IsExcluded(key) ? "(node BỎ CHỌN — không được phân tích, không có trạng thái)"
                          : string.IsNullOrWhiteSpace(st) ? "(chưa thấy event nào)" : st;
            sb.AppendLine($"- {key} ({why}): {stateText}");
            foreach (var a in prior.Where(x => LogStore.KeyEquals(x.NodeKey, key)).TakeLast(3))
                foreach (var f in a.Facts.Take(3)) sb.AppendLine($"    dữ kiện [event:{a.EventId}]: {f}");
        }
        return sb.ToString();
    }

    static List<(string key, string why)> RelatedKeys(string current, List<NodeSpec> nodes, int nodeIdx, List<EventAnalysis> prior)
    {
        var res = new List<(string, string)>();
        void Add(string? key, string why)
        {
            if (string.IsNullOrWhiteSpace(key) || LogStore.KeyEquals(key, current)) return;
            if (res.Any(r => LogStore.KeyEquals(r.Item1, key))) return;
            res.Add((key, why));
        }
        if (nodeIdx > 0) Add(nodes[nodeIdx - 1].Key, "node liền trước trong workflow");
        // do các bước trước khai báo: event của node này liên quan tới ..., hoặc event node khác liên quan tới node này
        foreach (var a in prior.Where(x => LogStore.KeyEquals(x.NodeKey, current)).Reverse<EventAnalysis>())
            foreach (var r in a.RelatedNodes) Add(r.NodeKey, string.IsNullOrWhiteSpace(r.Relation) ? "được nhắc ở event trước" : r.Relation);
        foreach (var a in prior.Reverse<EventAnalysis>())
            if (a.RelatedNodes.Any(r => LogStore.KeyEquals(r.NodeKey, current))) Add(a.NodeKey, "đã nhắc tới node này");
        if (nodeIdx >= 0 && nodeIdx < nodes.Count - 1) Add(nodes[nodeIdx + 1].Key, "node liền sau trong workflow");
        return res.Take(5).ToList();
    }

    static int SeverityRank(string s) => s switch { "critical" => 0, "major" => 1, "minor" => 2, _ => 3 };

    static string Delta(LogEvent from, LogEvent to)
    {
        if (from.CreatedAt is not { } a || to.CreatedAt is not { } b) return "";
        var d = b - a;
        return d.TotalSeconds < 1 ? $" (cách {d.TotalMilliseconds:N0} ms)" : $" (cách {d.TotalSeconds:N1} s)";
    }

    static string Or(string v) => string.IsNullOrWhiteSpace(v) ? "(không mô tả)" : v;

    string Mark(string nodeKey) => IsExcluded(nodeKey) ? " [BỎ CHỌN — không phân tích]" : "";

    // ================================================================== gộp theo node

    /// <summary>Tổng hợp kết quả từng event thành kết luận cho từng node (không gọi LLM).</summary>
    public void BuildNodeResults(string runId, Action<string>? trace = null)
    {
        var events = _logs.GetRunEvents(runId);
        var analyses = _events.ForRun(runId);
        var ctx = _events.GetContext(runId);
        var keys = _wf.Nodes.Select(n => n.Key).ToList();
        var info = _logs.Runs.FirstOrDefault(r => r.RunId == runId);
        if (info != null)
            foreach (var k in info.NodeKeys)
                if (!keys.Any(x => LogStore.KeyEquals(x, k))) keys.Add(k);

        foreach (var key in keys)
        {
            var spec = _wf.Find(key);
            var nodeEvents = events.Where(e => LogStore.KeyEquals(e.NodeKey, key)).ToList();
            var mine = analyses.Where(a => LogStore.KeyEquals(a.NodeKey, key)).OrderBy(a => a.Seq).ToList();
            NodeResult r;
            if (IsExcluded(key))
            {
                r = new NodeResult
                {
                    RunId = runId, NodeKey = key, NodeName = spec?.Name ?? "", Verdict = Verdict.Skipped, EventCount = nodeEvents.Count,
                    Summary = $"Node không được chọn để phân tích — {nodeEvents.Count} event của node này đã bị bỏ qua (không có kết luận).",
                    Model = "(không gọi LLM)"
                };
                _results.Upsert(r);
                trace?.Invoke($"   ▸ node {key}: bỏ chọn ({nodeEvents.Count} event bị bỏ qua)");
                continue;
            }
            if (nodeEvents.Count == 0)
            {
                r = new NodeResult
                {
                    RunId = runId, NodeKey = key, NodeName = spec?.Name ?? "", Verdict = Verdict.NoData, EventCount = 0,
                    Summary = $"Không có event nào với node_key='{key}' trong run này. Nếu node này bắt buộc phải chạy thì đây là lỗi (node không được thực thi hoặc log bị thiếu); nếu node có điều kiện/nhánh thì có thể bình thường.",
                    Model = "(không gọi LLM)"
                };
            }
            else if (mine.Count == 0)
            {
                r = new NodeResult
                {
                    RunId = runId, NodeKey = key, NodeName = spec?.Name ?? "", Verdict = Verdict.Inconclusive, EventCount = nodeEvents.Count,
                    Summary = "Chưa có event nào của node này được phân tích.", Model = _settings.Model
                };
            }
            else r = Aggregate(runId, key, spec, nodeEvents.Count, mine, ctx);
            _results.Upsert(r);
            trace?.Invoke($"   ▸ node {key}: {r.Verdict}" + (mine.Count > 0 ? $" ({mine.Count}/{nodeEvents.Count} event đã phân tích)" : ""));
        }
    }

    NodeResult Aggregate(string runId, string key, NodeSpec? spec, int eventCount, List<EventAnalysis> mine, RunContext? ctx)
    {
        var fail = mine.Count(a => a.Verdict == Verdict.Fail);
        var warn = mine.Count(a => a.Verdict == Verdict.Warning);
        var inc = mine.Count(a => a.Verdict == Verdict.Inconclusive);
        var pass = mine.Count(a => a.Verdict == Verdict.Pass);
        var verdict = fail > 0 ? Verdict.Fail
                    : warn > 0 ? Verdict.Warning
                    : inc == mine.Count ? Verdict.Inconclusive
                    : inc > 0 ? Verdict.Warning
                    : Verdict.Pass;

        var sb = new StringBuilder();
        string? state = null;
        ctx?.NodeStates.TryGetValue(key, out state);
        sb.Append(string.IsNullOrWhiteSpace(state)
            ? string.Join(" ", mine.TakeLast(5).Select(a => a.Digest))
            : state);
        sb.AppendLine();
        sb.Append($"[Tổng hợp từ {mine.Count}/{eventCount} event đã phân tích: {pass} đạt, {warn} cảnh báo, {fail} lỗi, {inc} chưa kết luận" +
                  (mine.Count < eventCount ? "; còn event chưa phân tích" : "") + "]");

        var r = new NodeResult
        {
            RunId = runId,
            NodeKey = key,
            NodeName = spec?.Name ?? "",
            Verdict = verdict,
            Summary = sb.ToString().Trim(),
            EventCount = eventCount,
            Model = _settings.Model,
            TotalTokens = mine.Sum(a => a.TotalTokens),
            AnalyzedAtUtc = DateTime.UtcNow
        };

        // checks: gộp theo tên, lấy trạng thái xấu nhất
        foreach (var g in mine.SelectMany(a => a.Checks).GroupBy(c => c.Name.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var worst = g.OrderBy(c => CheckRank(c.Status)).First();
            r.Checks.Add(new CheckItem
            {
                Name = worst.Name,
                Status = worst.Status,
                Detail = worst.Detail + (g.Count() > 1 ? $" (gặp {g.Count()} lần)" : ""),
                EvidenceIds = g.SelectMany(c => c.EvidenceIds).Distinct().Take(6).ToList()
            });
        }
        r.Checks = r.Checks.OrderBy(c => CheckRank(c.Status)).Take(30).ToList();

        // issues: bỏ trùng theo mô tả
        foreach (var g in mine.SelectMany(a => a.Issues).GroupBy(i => i.Description.Trim(), StringComparer.OrdinalIgnoreCase))
        {
            var first = g.OrderBy(i => SeverityRank(i.Severity)).First();
            r.Issues.Add(new IssueItem
            {
                Severity = first.Severity,
                Description = first.Description,
                EvidenceIds = g.SelectMany(i => i.EvidenceIds).Distinct().Take(8).ToList()
            });
        }
        r.Issues = r.Issues.OrderBy(i => SeverityRank(i.Severity)).ToList();

        // evidence: ưu tiên những id được issue/check lỗi nhắc tới, mỗi event giữ bản đã được kiểm chứng
        var important = r.Issues.SelectMany(i => i.EvidenceIds).Concat(r.Checks.Where(c => c.Status != CheckStatus.Pass).SelectMany(c => c.EvidenceIds)).ToHashSet();
        var ev = mine.SelectMany(a => a.Evidence)
                     .GroupBy(e => e.EventId)
                     .Select(g => g.OrderBy(e => e.Status == EvidenceStatus.Verified ? 0 : 1).ThenBy(e => string.IsNullOrWhiteSpace(e.Quote) ? 1 : 0).First())
                     .OrderBy(e => important.Contains(e.EventId) ? 0 : 1)
                     .Take(40)
                     .ToList();
        r.Evidence = ev;
        return r;
    }

    static int CheckRank(CheckStatus s) => s switch { CheckStatus.Fail => 0, CheckStatus.Warn => 1, CheckStatus.Unknown => 2, _ => 3 };

    // ================================================================== toàn workflow

    public async Task<NodeResult> AnalyzeWorkflowAsync(string runId, Action<string> trace, CancellationToken ct)
    {
        trace($"━━ Tổng kết workflow (run {runId})");
        var seq = SequenceChecker.Check(_logs, _wf, runId, _excluded);
        var info = _logs.Runs.First(r => r.RunId == runId);
        var ctx = _events.GetContext(runId);
        var analyses = _events.ForRun(runId);
        var skipped = _logs.GetRunEvents(runId).Count(e => IsExcluded(e.NodeKey));

        var system = Prompts.WorkflowSystem(_settings, _wf, runId, _excluded, skipped);
        var sb = new StringBuilder();
        sb.AppendLine($"Hãy đánh giá TOÀN BỘ lần chạy workflow_run_id='{runId}' ({info.EventCount} event, {info.StartText} → {info.EndText}).");
        sb.AppendLine($"Các event đã được phân tích tuần tự theo thời gian ({analyses.Count}/{info.EventCount - skipped} event của node được chọn có kết quả).");
        sb.AppendLine(_excluded.Count == 0
            ? "Phạm vi: TẤT CẢ node đều được chọn phân tích."
            : $"Phạm vi: người dùng KHÔNG chọn node [{string.Join(", ", _excluded)}] ({skipped} event bị bỏ qua, không có kết quả phân tích). " +
              "Chỉ kết luận trên các node được chọn; việc các node bỏ chọn thiếu kết quả KHÔNG phải lỗi; nói rõ giới hạn này trong kết luận.");
        sb.AppendLine();
        sb.AppendLine("## Kết quả kiểm tra tất định (do ứng dụng tính từ log)");
        sb.Append(seq.ToPromptText());
        sb.AppendLine();
        sb.AppendLine("## Ngữ cảnh tích luỹ cuối cùng (do agent cập nhật sau mỗi event)");
        sb.AppendLine(EventAnalysisFormatter.ContextText(ctx));
        sb.AppendLine("## Kết luận từng node (tổng hợp từ các event của node)");
        foreach (var n in _wf.Nodes)
        {
            if (IsExcluded(n.Key)) { sb.AppendLine($"- {n.Order}. {n.Key}: BỎ CHỌN — không phân tích"); continue; }
            var r = _results.Get(runId, n.Key);
            if (r == null) { sb.AppendLine($"- {n.Order}. {n.Key}: (chưa có)"); continue; }
            sb.AppendLine($"- {n.Order}. {n.Key}: {r.Verdict} — {r.Summary.Replace("\n", " ")}");
            foreach (var i in r.Issues) sb.AppendLine($"    • ({i.Severity}) {i.Description} [event: {string.Join(",", i.EvidenceIds)}]");
        }
        var bad = analyses.Where(a => a.Verdict is Verdict.Fail or Verdict.Warning).ToList();
        sb.AppendLine();
        sb.AppendLine($"## Các event có cảnh báo/lỗi ({bad.Count})");
        foreach (var a in bad.Take(60)) sb.AppendLine("- " + EventAnalysisFormatter.OneLine(a));
        sb.AppendLine();
        sb.AppendLine("Dùng get_event_analysis / list_event_analyses / get_run_overview / get_node_events / get_event / search_events để kiểm tra lại các điểm nghi vấn, đặc biệt dữ liệu bàn giao giữa các node và kết quả cuối cùng so với mục tiêu workflow. Sau đó gọi submit_verdict.");

        using var client = _clientFactory();
        var loop = new AgentLoop(client, _settings);
        var run = await loop.RunAsync(system, sb.ToString(), WorkflowTools(runId), LogTools.SubmitVerdict, trace, ct);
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
}

public static class Prompts
{
    /// <summary>System prompt của lượt phân tích MỘT event. Giữ cố định trong cả run (tận dụng prompt cache).</summary>
    public static string EventSystem(LlmSettings s, WorkflowDefinition wf, string runId, int totalEvents,
                                     IReadOnlyCollection<string>? excluded = null, int skipped = 0)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Bạn là agent QA kiểm định log thực thi của một workflow. Bạn đang DUYỆT TUẦN TỰ TỪNG DÒNG LOG của run \"{runId}\" ({totalEvents} event cần phân tích) theo thứ tự thời gian, mỗi lượt một event. Hãy viết bằng: {s.OutputLanguage}.");
        sb.AppendLine();
        sb.AppendLine("# Việc phải làm ở mỗi lượt");
        sb.AppendLine("Tin nhắn người dùng cho bạn: event hiện tại, node chứa event và đặc tả của node, và NGỮ CẢNH TÍCH LUỸ (kết quả các bước trước). Hãy phân tích DUY NHẤT event hiện tại, trả lời lần lượt:");
        sb.AppendLine("1. Event thuộc node nào? Node đó làm gì, input/output/event_type kỳ vọng là gì? Event này có đúng vai trò đó không?");
        sb.AppendLine("2. Mô tả tổng thể workflow muốn đạt điều gì? Event này góp phần hay đi lệch mục tiêu?");
        sb.AppendLine("3. Kết quả các bước trước (tóm tắt run, trạng thái node, vấn đề đã ghi nhận, event liền trước) cho thấy gì? Event này có nhất quán không — dữ liệu nó dùng có đúng là output của bước trước, có giải quyết/làm rõ/làm xấu thêm vấn đề đã ghi nhận không?");
        sb.AppendLine("4. Event liên quan tới node nào khác (trước/sau/song song, cùng mã đơn, retry...)? Điền related_nodes.");
        sb.AppendLine("5. Gọi submit_event_analysis đúng 1 lần. Ngoài kết luận cho event, BẮT BUỘC cập nhật ngữ cảnh: run_state (viết lại toàn bộ tóm tắt run đến hết event này), node_state (viết lại trạng thái node này), facts, digest. Những trường này được đưa nguyên văn vào lượt phân tích kế tiếp, nên phải ngắn gọn, chính xác, KHÔNG làm rơi các vấn đề đang mở từ ngữ cảnh cũ (trừ khi event này chứng minh đã được giải quyết — khi đó nói rõ).");
        sb.AppendLine();
        sb.AppendLine("# Quy tắc");
        sb.AppendLine("- Chỉ dựa trên log và đặc tả. Không suy đoán ngoài log. Từ khoá như 'error' có thể chỉ là tên trường (vd \"error\": null) — hãy đọc ngữ cảnh.");
        sb.AppendLine("- Event thủ tục bình thường (vd node_started, node_completed đúng thứ tự) → verdict pass, trả lời ngắn gọn, không cần gọi tool tra cứu.");
        sb.AppendLine("- Tại thời điểm này chưa đủ thông tin để biết đúng/sai (ví dụ output chỉ kiểm được khi thấy event sau) → đừng kết luận vội: chọn pass/inconclusive và ghi vào run_state mục 'Cần xác nhận về sau: ...' để lượt sau kiểm tra.");
        sb.AppendLine("- Mọi nhận định về lỗi/bất thường phải có bằng chứng: event id THẬT + quote nguyên văn (≤200 ký tự) copy chính xác từ event_payload_json hoặc event_type (event hiện tại hoặc event trước). Không bịa. Có thể dùng \"...\" để bỏ đoạn giữa. Ứng dụng sẽ đối chiếu từng quote với log.");
        sb.AppendLine("- Chỉ dùng tool khi thực sự cần (đọc payload đầy đủ của event bị cắt bớt, đọc lại event/kết quả cũ không còn trong ngữ cảnh). Tối đa vài lượt tool.");
        sb.AppendLine();
        sb.AppendLine("# Thang kết luận cho RIÊNG event này");
        sb.AppendLine("- pass: event đúng/hợp lệ so với đặc tả và ngữ cảnh.");
        sb.AppendLine("- warning: bất thường hoặc không chắc chắn, cần người xem lại.");
        sb.AppendLine("- fail: sai rõ ràng (sai dữ liệu, sai thứ tự, exception không xử lý, mâu thuẫn với bước trước...).");
        sb.AppendLine("- inconclusive: không đủ thông tin để kết luận.");
        sb.AppendLine();
        sb.Append(ScopeText(wf, excluded, skipped));
        sb.AppendLine();
        sb.AppendLine("# Mô tả tổng thể và các node của workflow (theo thứ tự chạy)");
        sb.AppendLine(LogTools.WorkflowText(wf));
        return sb.ToString();
    }

    /// <summary>Đoạn mô tả phạm vi: node nào được chọn phân tích, node nào bị bỏ qua (đưa cho LLM biết).</summary>
    public static string ScopeText(WorkflowDefinition wf, IReadOnlyCollection<string>? excluded, int skipped)
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Phạm vi phân tích (do người dùng chọn)");
        var ex = excluded ?? Array.Empty<string>();
        bool IsEx(string k) => ex.Any(x => LogStore.KeyEquals(x, k));
        var sel = wf.Nodes.Where(n => !IsEx(n.Key)).Select(n => n.Key).ToList();
        if (ex.Count == 0)
        {
            sb.AppendLine($"- TẤT CẢ {wf.Nodes.Count} node đều được chọn phân tích: {string.Join(", ", sel)}.");
            return sb.ToString();
        }
        sb.AppendLine($"- Node ĐƯỢC chọn phân tích: {(sel.Count == 0 ? "(không có)" : string.Join(", ", sel))}.");
        sb.AppendLine($"- Node BỎ CHỌN: {string.Join(", ", ex)} — {skipped} event của các node này bị BỎ QUA: bạn sẽ không được yêu cầu phân tích chúng và không có kết quả/trạng thái nào cho chúng.");
        sb.AppendLine("- Bạn vẫn có thể thấy chúng trong 'event liền trước' hoặc đọc log gốc bằng tool để làm ngữ cảnh, nhưng: KHÔNG phân tích chúng, KHÔNG ghi vấn đề vì chúng thiếu kết quả, KHÔNG coi việc chúng bị bỏ qua là lỗi của workflow.");
        sb.AppendLine("- Nếu input/output của một node được chọn phụ thuộc vào node bỏ chọn: chỉ đối chiếu với dữ liệu thực tế trong log; nếu không thể xác nhận thì chọn inconclusive/ghi 'Cần xác nhận về sau' thay vì suy đoán.");
        return sb.ToString();
    }

    public static string WorkflowSystem(LlmSettings s, WorkflowDefinition wf, string runId,
                                        IReadOnlyCollection<string>? excluded = null, int skipped = 0)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Bạn là agent QA chuyên kiểm định log thực thi của một workflow. Hãy viết kết luận bằng: {s.OutputLanguage}.");
        sb.AppendLine();
        sb.AppendLine("# Mục tiêu");
        sb.AppendLine($"Đưa ra KẾT LUẬN TỔNG THỂ cho lần chạy workflow_run_id=\"{runId}\": workflow có chạy đúng thứ tự, dữ liệu có được bàn giao đúng giữa các node, và kết quả cuối có đạt mục tiêu hay không. Từng dòng log đã được phân tích tuần tự (có ngữ cảnh tích luỹ) và gộp theo node; bạn tổng hợp và kiểm tra chéo.");
        sb.AppendLine("Kết luận tổng thể không được tốt hơn node tệ nhất trừ khi có lý do rõ ràng (vd. lỗi được retry thành công).");
        sb.AppendLine();
        sb.Append(ScopeText(wf, excluded, skipped));
        sb.AppendLine();
        sb.AppendLine("# Định nghĩa workflow");
        sb.AppendLine(LogTools.WorkflowText(wf));
        sb.AppendLine(Rules);
        return sb.ToString();
    }

    const string Rules = @"# Cách làm việc
1. Đọc ngữ cảnh tích luỹ và kết luận từng node do người dùng cung cấp. Khi cần kiểm tra lại, dùng get_event_analysis / list_event_analyses (kết quả từng dòng log đã lưu), get_node_events, get_event, search_events (log gốc).
2. Đối chiếu: (a) thứ tự và đầy đủ các node; (b) dữ liệu bàn giao giữa node có khớp; (c) lỗi/exception/timeout/retry có được xử lý; (d) kết quả cuối so với mục tiêu workflow.
3. Không suy đoán ngoài log. Thiếu thông tin → dùng 'inconclusive' hoặc 'warning' và nói rõ thiếu gì.
4. MỌI nhận định (kể cả 'đạt') phải có bằng chứng: event id THẬT + quote nguyên văn (≤200 ký tự) copy chính xác từ event_payload_json hoặc event_type. Tuyệt đối không bịa id hoặc quote. Có thể dùng ""..."" để bỏ đoạn giữa quote. Ứng dụng sẽ đối chiếu từng quote với log.
5. Khi xong, gọi submit_verdict đúng 1 lần.

# Thang kết luận
- pass: mọi yêu cầu được thoả mãn, có bằng chứng.
- warning: chạy xong nhưng có điểm bất thường/không chắc chắn cần người xem lại.
- fail: có lỗi rõ ràng (sai output, thiếu bước, exception không xử lý, sai dữ liệu bàn giao…).
- inconclusive: log không đủ để kết luận.";
}
