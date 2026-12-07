using System.Text;
using System.Text.RegularExpressions;
using WorkflowLogVerifier.Core.Llm;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.Core.Analysis;

public enum CitationKind { Event, Result }

public sealed class Citation
{
    public CitationKind Kind { get; init; }
    public string Raw { get; init; } = "";
    public bool Valid { get; init; }
    public string Label { get; init; } = "";
    public LogEvent? Event { get; init; }
    public NodeResult? Result { get; init; }
    public string Icon => Valid ? "✔" : "✘";
}

public sealed class ChatAnswer
{
    public string Text { get; init; } = "";
    public List<string> ToolTrace { get; init; } = new();
    public List<Citation> Citations { get; init; } = new();
}

/// <summary>Khung chat: agent tra cứu kết quả đã lưu (và log gốc khi cần), phải trích dẫn nguồn.</summary>
public sealed class ChatEngine
{
    static readonly Regex CiteRx = new(@"\[(event|result):([^\]\r\n]+)\]", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    readonly LogStore _logs;
    readonly WorkflowDefinition _wf;
    readonly ResultRepository _results;
    readonly EventAnalysisRepository _eventResults;
    readonly LlmSettings _settings;
    readonly Func<LlmClient> _clientFactory;

    public ChatEngine(LogStore logs, WorkflowDefinition wf, ResultRepository results, EventAnalysisRepository eventResults,
                      LlmSettings settings, Func<LlmClient>? clientFactory = null)
    {
        _logs = logs;
        _wf = wf;
        _results = results;
        _eventResults = eventResults;
        _settings = settings;
        _clientFactory = clientFactory ?? (() => new LlmClient(settings));
    }

    public async Task<ChatAnswer> AskAsync(
        string question,
        IEnumerable<ChatRecord> history,
        string? currentRunId,
        Action<string>? trace,
        CancellationToken ct)
    {
        var env = new ToolEnv
        {
            Logs = _logs,
            Workflow = _wf,
            Results = _results,
            EventResults = _eventResults,
            DefaultRunId = () => currentRunId
        };
        var tools = LogTools.BuildSavedResultTools(env);
        tools.AddRange(LogTools.BuildEventAnalysisTools(env));
        tools.AddRange(LogTools.BuildLogTools(env));

        var steps = new List<string>();
        void Trace(string s) { steps.Add(s); trace?.Invoke(s); }

        var hist = history.TakeLast(16).Select(h => (h.Role, h.Content)).ToList();
        using var client = _clientFactory();
        var loop = new AgentLoop(client, _settings);
        var run = await loop.RunAsync(SystemPrompt(currentRunId), question, tools, null, Trace, ct, hist);
        var text = run.FinalText ?? "";
        return new ChatAnswer { Text = text, ToolTrace = steps, Citations = ExtractCitations(text, currentRunId) };
    }

    string SystemPrompt(string? runId)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Bạn là trợ lý phân tích kết quả kiểm định workflow. Trả lời bằng: {_settings.OutputLanguage}.");
        sb.AppendLine($"Run đang chọn trong giao diện: {runId ?? "(chưa chọn)"}. Các run trong file log: {string.Join(", ", _logs.Runs.Select(r => r.RunId).Take(20))}.");
        sb.AppendLine();
        sb.AppendLine("# Nguồn dữ liệu");
        sb.AppendLine("1. KẾT QUẢ PHÂN TÍCH ĐÃ LƯU — tra cứu ĐẦU TIÊN:");
        sb.AppendLine("   - kết luận theo node và tổng kết workflow (list_saved_results, search_saved_results, get_saved_result);");
        sb.AppendLine("   - kết quả phân tích TỪNG DÒNG LOG theo thời gian, kèm node liên quan và dữ kiện ghi nhận (list_event_analyses, get_event_analysis, search_event_analyses);");
        sb.AppendLine("   - ngữ cảnh tích luỹ của run: tóm tắt run và trạng thái từng node (get_run_context).");
        sb.AppendLine("   - Người dùng có thể đã BỎ CHỌN một số node khi phân tích: event của các node đó không có kết quả (xem phần 'Phạm vi' của get_run_context). Đừng nói chúng 'chạy sai' chỉ vì thiếu kết quả; hãy nói rõ là chưa được phân tích.");
        sb.AppendLine("2. LOG GỐC (get_node_events, get_event, search_events, get_run_overview) — dùng để kiểm chứng lại, hoặc khi kết quả đã lưu không đủ/không có.");
        sb.AppendLine("3. Định nghĩa workflow (get_workflow_definition).");
        sb.AppendLine();
        sb.AppendLine("# Quy tắc bắt buộc");
        sb.AppendLine("- Luôn gọi tool để lấy dữ liệu trước khi trả lời; KHÔNG trả lời theo trí nhớ hay suy đoán.");
        sb.AppendLine("- Mọi khẳng định về log/kết quả phải kèm trích dẫn đặt ngay sau câu, đúng cú pháp:");
        sb.AppendLine("    [event:<id>]  — dẫn tới một dòng log (id lấy từ kết quả tool; nói rõ node_key và event_type trong câu văn),");
        sb.AppendLine("    [result:<run_id>/<node_key>] — dẫn tới kết quả phân tích đã lưu (node_key hoặc __workflow__).");
        sb.AppendLine("- Chỉ trích dẫn id/kết quả mà bạn đã thật sự thấy trong kết quả tool. Không bịa. Ứng dụng sẽ kiểm tra từng trích dẫn.");
        sb.AppendLine("- Nếu không tìm thấy thông tin: nói thẳng là không có trong kết quả đã lưu/log, đừng đoán. Nếu cần có thể gợi ý người dùng chạy phân tích node tương ứng.");
        sb.AppendLine("- Nếu kết quả đã lưu và log gốc mâu thuẫn, nêu rõ mâu thuẫn và tin vào log gốc.");
        sb.AppendLine("- Trả lời ngắn gọn, có cấu trúc (gạch đầu dòng khi liệt kê). Dùng văn bản thuần: KHÔNG dùng markdown (không **đậm**, không #, không bảng) vì khung chat không render markdown.");
        return sb.ToString();
    }

    public List<Citation> ExtractCitations(string text, string? preferredRun)
    {
        var list = new List<Citation>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match m in CiteRx.Matches(text))
        {
            var raw = m.Value;
            if (!seen.Add(raw)) continue;
            var kind = m.Groups[1].Value.Equals("event", StringComparison.OrdinalIgnoreCase) ? CitationKind.Event : CitationKind.Result;
            var body = m.Groups[2].Value.Trim();
            if (kind == CitationKind.Event)
            {
                var e = _logs.FindById(body, preferredRun);
                list.Add(new Citation
                {
                    Kind = kind,
                    Raw = raw,
                    Valid = e != null,
                    Event = e,
                    Label = e == null
                        ? $"event id {body}: KHÔNG TỒN TẠI trong log"
                        : $"event id {e.Id} | run {e.WorkflowRunId} | node_key={e.NodeKey} | event_type={e.EventType} | {e.CreatedAtRaw}"
                });
            }
            else
            {
                var slash = body.LastIndexOf('/');
                NodeResult? r = null;
                if (slash > 0) r = _results.Get(body.Substring(0, slash).Trim(), body.Substring(slash + 1).Trim());
                list.Add(new Citation
                {
                    Kind = kind,
                    Raw = raw,
                    Valid = r != null,
                    Result = r,
                    Label = r == null
                        ? $"kết quả {body}: KHÔNG có trong kết quả đã lưu"
                        : $"kết quả đã lưu | run {r.RunId} | {(r.IsWorkflowLevel ? "tổng kết workflow" : "node " + r.NodeKey)} | {r.Verdict}"
                });
            }
        }
        return list;
    }
}
