using System.Text.Json.Nodes;

namespace WorkflowLogVerifier.Core.Llm;

public sealed class ToolException : Exception
{
    public ToolException(string message) : base(message) { }
}

public sealed class AgentException : Exception
{
    public AgentException(string message) : base(message) { }
}

public sealed class AgentTool
{
    public required string Name { get; init; }
    public required string Description { get; init; }
    /// <summary>JSON schema của tham số (object).</summary>
    public required JsonObject Parameters { get; init; }
    public required Func<JsonObject, CancellationToken, Task<string>> Handler { get; init; }

    // ---- helper dựng JSON schema ----
    public static JsonObject Obj(string[]? required, params (string name, JsonObject schema)[] props)
    {
        var p = new JsonObject();
        foreach (var (n, s) in props) p[n] = s.DeepClone();
        var o = new JsonObject { ["type"] = "object", ["properties"] = p };
        if (required is { Length: > 0 }) o["required"] = new JsonArray(required.Select(r => (JsonNode)JsonValue.Create(r)!).ToArray());
        return o;
    }

    public static JsonObject Str(string desc, params string[] enumValues)
    {
        var o = new JsonObject { ["type"] = "string", ["description"] = desc };
        if (enumValues.Length > 0) o["enum"] = new JsonArray(enumValues.Select(v => (JsonNode)JsonValue.Create(v)!).ToArray());
        return o;
    }

    public static JsonObject Int(string desc) => new() { ["type"] = "integer", ["description"] = desc };

    public static JsonObject Arr(JsonObject items, string desc) => new() { ["type"] = "array", ["items"] = items.DeepClone(), ["description"] = desc };
}

public sealed class AgentRunResult
{
    /// <summary>Tham số của lần gọi tool kết thúc (vd. submit_verdict). Null nếu agent trả lời bằng văn bản.</summary>
    public JsonObject? TerminalArgs { get; init; }
    public string? FinalText { get; init; }
    public int Steps { get; init; }
    public int TotalTokens { get; init; }
}

/// <summary>Vòng lặp agent: gọi LLM → chạy tool → trả kết quả cho LLM… cho tới khi có kết quả cuối.</summary>
public sealed class AgentLoop
{
    const int MaxToolResultChars = 30_000;
    const int MaxContextChars = 450_000;

    readonly LlmClient _llm;
    readonly LlmSettings _s;

    public AgentLoop(LlmClient llm, LlmSettings settings)
    {
        _llm = llm;
        _s = settings;
    }

    static JsonObject Msg(string role, string content) => new() { ["role"] = role, ["content"] = content };

    public async Task<AgentRunResult> RunAsync(
        string system,
        string user,
        IReadOnlyList<AgentTool> tools,
        string? terminalTool,
        Action<string>? trace,
        CancellationToken ct,
        IEnumerable<(string role, string content)>? history = null)
    {
        var messages = new List<JsonObject> { Msg("system", system) };
        if (history != null)
            foreach (var (role, content) in history) messages.Add(Msg(role, content));
        messages.Add(Msg("user", user));

        long ctxChars = messages.Sum(m => (long)m.ToJsonString().Length);
        var maxSteps = Math.Max(3, _s.MaxToolSteps);
        var totalTokens = 0;
        var nudges = 0;

        for (var step = 1; step <= maxSteps; step++)
        {
            ct.ThrowIfCancellationRequested();

            var mustFinish = step == maxSteps || ctxChars > MaxContextChars;
            string? force = null;
            IReadOnlyList<AgentTool>? toolsForCall = tools;
            if (mustFinish)
            {
                if (terminalTool != null) force = terminalTool;
                else
                {
                    toolsForCall = null;
                    var m = Msg("user", "Hết ngân sách tra cứu. Hãy trả lời ngay bằng thông tin đã có và nói rõ phần nào chưa kiểm chứng được.");
                    messages.Add(m);
                    ctxChars += m.ToJsonString().Length;
                }
            }

            var resp = await _llm.CompleteAsync(messages, toolsForCall, force, ct);
            totalTokens += resp.TotalTokens;
            var assistant = resp.ToAssistantMessage();
            messages.Add(assistant);
            ctxChars += assistant.ToJsonString().Length;

            if (!string.IsNullOrWhiteSpace(resp.Content) && resp.ToolCalls.Count > 0)
                trace?.Invoke("💬 " + JsonUtil.Truncate(resp.Content!.Replace("\n", " "), 240));

            if (resp.ToolCalls.Count == 0)
            {
                if (terminalTool == null)
                    return new AgentRunResult { FinalText = resp.Content ?? "", Steps = step, TotalTokens = totalTokens };

                if (nudges++ >= 2)
                    throw new AgentException($"Agent không gọi {terminalTool} (finish_reason={resp.FinishReason}).");
                var nudge = Msg("user", $"Hãy gọi hàm {terminalTool} để nộp kết quả cuối cùng.");
                messages.Add(nudge);
                ctxChars += nudge.ToJsonString().Length;
                continue;
            }

            // Gọi tool kết thúc?
            var term = terminalTool == null ? null : resp.ToolCalls.FirstOrDefault(c => c.Name == terminalTool);
            if (term != null)
            {
                var args = ParseArgs(term.Arguments);
                if (args != null)
                {
                    trace?.Invoke($"✅ {terminalTool}() — kết thúc sau {step} vòng");
                    return new AgentRunResult { TerminalArgs = args, FinalText = resp.Content, Steps = step, TotalTokens = totalTokens };
                }
                foreach (var c in resp.ToolCalls)
                {
                    var err = c == term ? "ERROR: arguments không phải JSON hợp lệ. Gọi lại với JSON đúng schema." : "Bỏ qua.";
                    var tm = ToolMsg(c.Id, err);
                    messages.Add(tm);
                    ctxChars += tm.ToJsonString().Length;
                }
                continue;
            }

            foreach (var call in resp.ToolCalls)
            {
                ct.ThrowIfCancellationRequested();
                var tool = tools.FirstOrDefault(t => t.Name == call.Name);
                string result;
                var args = ParseArgs(call.Arguments);
                trace?.Invoke($"🔧 {call.Name}({ShortArgs(args, call.Arguments)})");
                if (tool == null) result = $"ERROR: không có tool '{call.Name}'. Tool hợp lệ: {string.Join(", ", tools.Select(t => t.Name))}";
                else if (args == null) result = "ERROR: arguments không phải JSON hợp lệ.";
                else
                {
                    try { result = await tool.Handler(args, ct); }
                    catch (ToolException ex) { result = "ERROR: " + ex.Message; }
                    catch (OperationCanceledException) { throw; }
                    catch (Exception ex) { result = "ERROR: " + ex.Message; }
                }
                result = JsonUtil.Truncate(result, MaxToolResultChars, "kết quả quá dài, hãy thu hẹp bộ lọc hoặc phân trang");
                trace?.Invoke($"   ↳ {result.Length:N0} ký tự{(result.StartsWith("ERROR") ? " (lỗi: " + JsonUtil.Truncate(result, 120) + ")" : "")}");
                var toolMsg = ToolMsg(call.Id, result);
                messages.Add(toolMsg);
                ctxChars += toolMsg.ToJsonString().Length;
            }
        }

        throw new AgentException("Vượt quá số vòng tối đa mà agent chưa có kết quả.");
    }

    static JsonObject ToolMsg(string id, string content) => new()
    {
        ["role"] = "tool",
        ["tool_call_id"] = id,
        ["content"] = content
    };

    static JsonObject? ParseArgs(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonObject();
        try { return JsonUtil.ParseLenient(json) as JsonObject; }   // khoá trùng (vd "facts" hai lần): lấy giá trị cuối thay vì coi là JSON lỗi
        catch { return null; }
    }

    static string ShortArgs(JsonObject? a, string raw)
        => JsonUtil.Truncate((a?.ToJsonString(JsonUtil.CompactOptions) ?? raw), 160);
}
