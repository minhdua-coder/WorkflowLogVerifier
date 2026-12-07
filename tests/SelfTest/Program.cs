using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using WorkflowLogVerifier.Core;
using WorkflowLogVerifier.Core.Analysis;
using WorkflowLogVerifier.Core.Llm;
using WorkflowLogVerifier.Core.Models;

// Self-test không cần mạng: dùng "LLM giả" để kiểm tra toàn bộ đường đi
// CSV → LogStore → công cụ agent → submit_verdict → kiểm chứng trích dẫn → lưu → chat.

Console.OutputEncoding = Encoding.UTF8;
var failures = 0;
void Check(bool ok, string name)
{
    Console.WriteLine($"{(ok ? "PASS" : "FAIL")}  {name}");
    if (!ok) failures++;
}

var samples = FindSamples();
Console.WriteLine("samples: " + samples);

// ---------- 1. CSV ----------
var load = CsvLogReader.Load(Path.Combine(samples, "sample_log.csv"));
Check(load.Events.Count == 42, $"CSV mẫu có 42 dòng (thực tế {load.Events.Count})");
Check(load.Events.All(e => e.CreatedAt.HasValue), "Mọi create_at đều parse được");
Check(load.Events[1].PayloadJson.StartsWith("{\"raw\""), "Payload JSON giải mã đúng dấu nháy kép");

// ---------- 1b. Giải mã payload bị escape nhiều lần (JSON lồng JSON, \u0022, \u1ec5) ----------
{
    // "result" là chuỗi JSON; bên trong có "text" cũng là chuỗi JSON dùng \u0022 thay cho dấu nháy
    var nested = """{"callId":"c1","kind":"tool","result":"{\"$type\":\"text\",\"text\":\"{\\u0022success\\u0022:false,\\u0022message\\u0022:\\u0022Case with ID 42 not found.\\u0022,\\u0022data\\u0022:false}\",\"annotations\":null}","error":null}""";
    // "output" là chuỗi có \u0022 nằm NGOÀI chuỗi con (JSON không hợp lệ nếu chưa giải mã) + tiếng Việt
    var doubled = """{"output":"{\\u0022ok\\u0022:true,\\u0022name\\u0022:\\u0022Nguy\\u1ec5n V\\u0103n A\\u0022}"}""";

    var cn = JsonUtil.CompactJson(nested);
    Check(!cn.Contains("u0022") && !cn.Contains("\\u"), "JSON lồng nhau: không còn \\u0022 trong bản giải mã");
    Check(cn.Contains("\"success\":false") && cn.Contains("Case with ID 42 not found."), "JSON lồng nhau được mở thành đối tượng đọc được");
    Check(JsonUtil.PrettyJson(nested).Contains("\"success\": false"), "PrettyJson cũng giải mã sâu");

    var cd = JsonUtil.CompactJson(doubled);
    Check(cd.Contains("\"ok\":true") && cd.Contains("Nguyễn Văn A"), "\\u0022 nằm ngoài chuỗi + \\u1ec5 được giải mã đúng (tiếng Việt)");
    Check(JsonUtil.CompactJson("not json \\u00e1 \\u0022x\\u0022") == "not json á \"x\"", "Văn bản không phải JSON vẫn được giải \\uXXXX");
    Check(JsonUtil.CompactJson("{\"a\":\"[1] không phải json\"}").Contains("[1] không phải json"), "Chuỗi giống JSON nhưng không parse được thì giữ nguyên");
    Check(JsonUtil.CompactJson("{\"n\":12345678901234567890,\"s\":\"C:\\\\new\\\\dir\"}").Contains("12345678901234567890"), "Số lớn không bị đổi dạng");

    var ev = new LogEvent { Id = "e1", WorkflowRunId = "r", NodeKey = "n", EventType = "agent.tool.result", PayloadJson = nested + "", RowNumber = 1, CreatedAt = DateTime.UtcNow };
    var ev2 = new LogEvent { Id = "e2", WorkflowRunId = "r", NodeKey = "n", EventType = "x", PayloadJson = doubled, RowNumber = 2, CreatedAt = DateTime.UtcNow.AddSeconds(1) };
    Check(!ev.PayloadPreview.Contains("u0022"), "Cột payload trong lưới không còn \\u0022");
    Check(EvidenceVerifier.QuoteMatches(ev, "\"success\":false,\"message\":\"Case with ID 42 not found.\""), "Quote theo dạng đã giải mã → khớp log");
    Check(EvidenceVerifier.QuoteMatches(ev, "\"callId\":\"c1\",\"kind\":\"tool\"") && EvidenceVerifier.QuoteMatches(ev, "{\\\"$type\\\":\\\"text\\\""), "Quote theo nguyên văn CSV (còn dấu \\\") vẫn khớp");
    Check(EvidenceVerifier.QuoteMatches(ev2, "Nguyễn Văn A"), "Quote tiếng Việt (nguyên văn là \\u1ec5) → khớp log");
    Check(!EvidenceVerifier.QuoteMatches(ev, "\"success\":true"), "Quote sai vẫn bị từ chối");
    var ls = new LogStore(new[] { ev, ev2 });
    Check(ls.Search("r", null, null, "Nguyễn").Count() == 1 && ls.Search("r", null, null, "\"success\":false").Count() == 1, "Tìm kiếm trên nội dung đã giải mã");
    Check(LogStore.FormatEvent(ev, 5000).Contains("Case with ID 42"), "Agent nhận payload đã giải mã");
}

var tmp = Path.Combine(Path.GetTempPath(), "wfv_selftest.csv");
File.WriteAllText(tmp, "﻿Id;Workflow Run Id;Node Key;Event Type;Event Payload Json;Created At\n" +
    "1;r1;n1;t;\"{\"\"a\"\":\"\"line1\nline2; x\"\"}\";2026-01-01T10:00:00Z\n" +
    "2;r1;n1;t;{};1767261600\n");
var l2 = CsvLogReader.Load(tmp);
Check(l2.Delimiter == ';' && l2.Events.Count == 2, "CSV dùng dấu ';' + BOM + header khác kiểu viết");
Check(l2.Events[0].PayloadJson.Contains("line1\nline2; x"), "Ô có xuống dòng và dấu ; bên trong được giữ nguyên");
Check(l2.Events[1].CreatedAt.HasValue, "create_at dạng epoch giây parse được");
File.Delete(tmp);

var bad = Path.Combine(Path.GetTempPath(), "wfv_bad.csv");
File.WriteAllText(bad, "id,foo\n1,2\n");
try { CsvLogReader.Load(bad); Check(false, "Thiếu cột phải báo lỗi"); }
catch (InvalidDataException ex) { Check(ex.Message.Contains("node_key"), "Thiếu cột báo lỗi rõ ràng"); }
File.Delete(bad);

var logs = new LogStore(load.Events);
Check(logs.Runs.Count == 2, "Có 2 run");
Check(logs.GetNodeEvents("run-002", "CHECK_INVENTORY").Count == 6, "Lọc node_key không phân biệt hoa thường: check_inventory run-002 có 6 event (gồm error + retry)");
var ci = logs.GetNodeEvents("run-002", "check_inventory");
Check(ci.Zip(ci.Skip(1), (a, b) => a.CreatedAt <= b.CreatedAt).All(x => x), "Sắp xếp theo thời gian tăng dần");
var st = logs.GetNodeStats("run-002", "check_inventory");
Check(st.SuspiciousCount >= 1, "Phát hiện event nghi vấn (timeout/error)");

// ---------- 2. URL ----------
string U(string ep, string model = "gpt-x") => LlmClient.BuildUrl(new LlmSettings { Endpoint = ep, Model = model, ApiVersion = "2024-10-21" });
Check(U("https://r1.openai.azure.com/") == "https://r1.openai.azure.com/openai/deployments/gpt-x/chat/completions?api-version=2024-10-21", "URL Azure OpenAI gốc");
Check(U("https://r1.openai.azure.com/openai/deployments/d1/chat/completions?api-version=2025-01-01") == "https://r1.openai.azure.com/openai/deployments/d1/chat/completions?api-version=2025-01-01", "URL đầy đủ giữ nguyên");
Check(U("https://r1.openai.azure.com/openai/deployments/d1/chat/completions") .EndsWith("?api-version=2024-10-21"), "URL đầy đủ thiếu api-version thì tự thêm");
Check(U("https://r1.services.ai.azure.com/openai/v1") == "https://r1.services.ai.azure.com/openai/v1/chat/completions", "Foundry /openai/v1");
Check(U("https://r1.services.ai.azure.com/models") == "https://r1.services.ai.azure.com/models/chat/completions?api-version=2024-10-21", "Foundry /models");
Check(U("https://api.example.com/v1/") == "https://api.example.com/v1/chat/completions", "OpenAI-compatible");

// ---------- 3. Workflow + kiểm tra thứ tự ----------
var wf = Storage.LoadWorkflow(Path.Combine(samples, "sample_workflow.json"));
Check(wf.Nodes.Count == 5 && wf.Nodes[4].Order == 5, "Nạp workflow mẫu 5 node, tự đánh số");
var seq = SequenceChecker.Check(logs, wf, "run-002");
Check(!seq.HasFailure, "Run-002 đủ node, đúng thứ tự");

var wf2 = Storage.LoadWorkflow(Path.Combine(samples, "sample_workflow.json"));
wf2.Nodes.Insert(2, new NodeSpec { Key = "ghost_node", Name = "Node ma" });
var seq2 = SequenceChecker.Check(logs, wf2, "run-001");
Check(seq2.Checks.Any(c => c.Name == "Đủ node" && c.Status == CheckStatus.Fail && c.Detail.Contains("ghost_node")), "Phát hiện node thiếu");

var wf3 = Storage.LoadWorkflow(Path.Combine(samples, "sample_workflow.json"));
(wf3.Nodes[1], wf3.Nodes[2]) = (wf3.Nodes[2], wf3.Nodes[1]);
wf3.Renumber();
var seq3 = SequenceChecker.Check(logs, wf3, "run-001");
Check(seq3.Checks.Any(c => c.Name == "Thứ tự chạy" && c.Status == CheckStatus.Fail && c.EvidenceIds.Count >= 2), "Phát hiện sai thứ tự, kèm id bằng chứng");

// ---------- 4. Agent với LLM giả ----------
var settings = new LlmSettings { Endpoint = "https://fake.openai.azure.com", Model = "fake", ApiKey = "k", MaxToolSteps = 8 };
var fake = new FakeLlm();
LlmClient NewClient() => new(settings, fake);

var project = new ProjectData { Workflow = wf };
var repo = new ResultRepository(project.Results);
var engine = new AnalysisEngine(logs, wf, repo, settings, NewClient);
var trace = new List<string>();
var res = await engine.AnalyzeNodeAsync("run-002", wf.Nodes[3], trace.Add, CancellationToken.None);
Check(res.Verdict == Verdict.Pass && res.Evidence.Count == 4, $"Kết quả node được dựng từ submit_verdict (evidence={res.Evidence.Count})");
Check(res.Evidence.Any(e => e.Status == EvidenceStatus.Verified && e.NodeKey == "calculate_price"), "Trích dẫn đúng → Verified, node_key/event_type do app điền từ log");
Check(res.Evidence.Any(e => e.EventId == "999999" && e.Status == EvidenceStatus.NotFound), "id bịa → NotFound");
Check(res.Evidence.Any(e => e.Status == EvidenceStatus.QuoteMismatch), "quote bịa → QuoteMismatch");
Check(res.Evidence.Any(e => e.Status == EvidenceStatus.OtherRun), "id thuộc run khác → OtherRun");
Check(trace.Any(t => t.Contains("get_node_events")), "Agent đã gọi tool get_node_events");

await engine.AnalyzeAllAsync("run-002", trace.Add, (_, _) => { }, CancellationToken.None);
Check(repo.ForRun("run-002").Count == 6, "Phân tích tất cả → 5 node + 1 tổng kết");
var overall = repo.Get("run-002", NodeResult.WorkflowKey);
Check(overall != null && overall.Checks.Any(c => c.Name == "Thứ tự chạy"), "Tổng kết có gộp kiểm tra tất định");

var noData = await new AnalysisEngine(logs, wf2, repo, settings, NewClient).AnalyzeNodeAsync("run-001", wf2.Nodes[2], _ => { }, default);
Check(noData.Verdict == Verdict.NoData, "Node không có log → NoData (không tốn lượt LLM)");

// ---------- 5. Lưu / nạp project ----------
var pf = Path.Combine(Path.GetTempPath(), "wfv_selftest.wfv.json");
project.CsvPath = "x.csv";
project.Chat.Add(new ChatRecord { Role = "user", Content = "hi" });
Storage.SaveProject(project, pf);
var back = Storage.LoadProject(pf);
Check(back.Results.Count == project.Results.Count && back.Workflow.Nodes.Count == 5 && back.Workflow.Nodes[2].Order == 3 && back.Chat.Count == 1, "Project lưu/nạp lại đầy đủ");
Check(back.Results.Any(r => r.Evidence.Any(e => e.Status == EvidenceStatus.NotFound)), "Enum lưu dạng chữ và nạp lại đúng");
File.Delete(pf);

// ---------- 6. Chat có trích dẫn ----------
var chat = new ChatEngine(logs, wf, repo, settings, NewClient);
var ans = await chat.AskAsync("Node nào có vấn đề?", Array.Empty<ChatRecord>(), "run-002", null, default);
Check(ans.ToolTrace.Any(t => t.Contains("list_saved_results")), "Chat tra cứu kết quả đã lưu");
Check(ans.Citations.Count == 3, $"Chat có 3 trích dẫn (thực tế {ans.Citations.Count})");
Check(ans.Citations.Count(c => c.Valid) == 2 && ans.Citations.Any(c => !c.Valid && c.Raw.Contains("99999")), "Trích dẫn tồn tại → hợp lệ; id bịa → bị gắn cờ");

// ---------- 7. Retry 429 ----------
var flaky = new FlakyHandler();
using (var c = new LlmClient(new LlmSettings { Endpoint = "https://x.example.com/v1", Model = "m", ApiKey = "k" }, flaky))
{
    var r = await c.CompleteAsync(new List<JsonObject> { new() { ["role"] = "user", ["content"] = "hi" } }, null, null, default);
    Check(r.Content == "ok" && flaky.Calls == 2, "Tự retry khi HTTP 429");
    Check(flaky.LastAuthOk, "Gửi cả header api-key và Bearer");
}

Console.WriteLine();
Console.WriteLine(failures == 0 ? "TẤT CẢ ĐỀU ĐẠT" : $"{failures} KIỂM TRA THẤT BẠI");
return failures == 0 ? 0 : 1;

static string FindSamples()
{
    var d = new DirectoryInfo(AppContext.BaseDirectory);
    while (d != null && !Directory.Exists(Path.Combine(d.FullName, "samples"))) d = d.Parent;
    return d == null ? throw new DirectoryNotFoundException("samples") : Path.Combine(d.FullName, "samples");
}

// ======================================================================================
sealed class FlakyHandler : HttpMessageHandler
{
    public int Calls;
    public bool LastAuthOk;
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        Calls++;
        LastAuthOk = request.Headers.Contains("api-key") && request.Headers.Authorization?.Scheme == "Bearer";
        if (Calls == 1)
        {
            var r = new HttpResponseMessage((HttpStatusCode)429) { Content = new StringContent("{\"error\":{\"message\":\"slow down\"}}") };
            r.Headers.RetryAfter = new System.Net.Http.Headers.RetryConditionHeaderValue(TimeSpan.FromMilliseconds(50));
            return Task.FromResult(r);
        }
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("{\"choices\":[{\"message\":{\"content\":\"ok\"},\"finish_reason\":\"stop\"}],\"usage\":{\"total_tokens\":3}}")
        });
    }
}

/// <summary>LLM giả: hành xử như một agent đơn giản, có cố ý trích dẫn sai để kiểm tra bộ kiểm chứng.</summary>
sealed class FakeLlm : HttpMessageHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
        var msgs = body["messages"]!.AsArray();
        var system = msgs[0]!["content"]!.ToString();
        var toolMsgs = msgs.Where(m => m!["role"]!.ToString() == "tool").ToList();
        var forced = body["tool_choice"] is JsonObject;

        string json;
        if (system.Contains("trợ lý phân tích kết quả"))
        {
            json = toolMsgs.Count == 0
                ? Call("list_saved_results", new JsonObject { ["run_id"] = "run-002" })
                : Text("Node calculate_price lỗi: total thiếu thuế [event:" + FirstId(toolMsgs) + "]. Xem [result:run-002/calculate_price]. Bịa: [event:99999].");
        }
        else if (system.Contains("KẾT LUẬN TỔNG THỂ"))
        {
            json = Call("submit_verdict", new JsonObject
            {
                ["verdict"] = "pass",
                ["summary"] = "Tổng hợp giả lập.",
                ["checks"] = new JsonArray(),
                ["evidence"] = new JsonArray()
            });
        }
        else
        {
            var key = Regex.Match(system, @"- node_key: (\S+)").Groups[1].Value;
            if (toolMsgs.Count == 0 && !forced)
                json = Call("get_node_events", new JsonObject { ["node_key"] = key });
            else
            {
                var text = toolMsgs[^1]!["content"]!.ToString();
                var m = Regex.Match(text, @"\[id=(\d+)\][^\n]*\n\s+payload: (.{40})");
                var id = m.Groups[1].Value;
                var quote = m.Groups[2].Value;
                json = Call("submit_verdict", new JsonObject
                {
                    ["verdict"] = "pass",
                    ["summary"] = "Giả lập: node chạy đúng.",
                    ["input_observed"] = "in",
                    ["output_observed"] = "out",
                    ["checks"] = new JsonArray(new JsonObject
                    {
                        ["name"] = "Output đúng",
                        ["status"] = "pass",
                        ["detail"] = "khớp",
                        ["evidence_ids"] = new JsonArray(id, "999999")
                    }),
                    ["issues"] = new JsonArray(),
                    ["evidence"] = new JsonArray(
                        new JsonObject { ["event_id"] = id, ["quote"] = quote, ["note"] = "thật" },
                        new JsonObject { ["event_id"] = "999999", ["quote"] = "không tồn tại" },
                        new JsonObject { ["event_id"] = id + "", ["quote"] = "cụm này không hề có trong log xyz" },
                        new JsonObject { ["event_id"] = key == "calculate_price" ? "1" : "2", ["quote"] = "receive" })
                });
            }
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    static string FirstId(List<JsonNode?> tools)
    {
        var m = Regex.Match(tools[0]!["content"]!.ToString(), @"\[result:[^\]]+\]");
        return "3";
    }

    static string Text(string t) => new JsonObject
    {
        ["choices"] = new JsonArray(new JsonObject
        {
            ["message"] = new JsonObject { ["role"] = "assistant", ["content"] = t },
            ["finish_reason"] = "stop"
        }),
        ["usage"] = new JsonObject { ["total_tokens"] = 10 }
    }.ToJsonString();

    static string Call(string name, JsonObject args) => new JsonObject
    {
        ["choices"] = new JsonArray(new JsonObject
        {
            ["message"] = new JsonObject
            {
                ["role"] = "assistant",
                ["content"] = null,
                ["tool_calls"] = new JsonArray(new JsonObject
                {
                    ["id"] = "call_" + Guid.NewGuid().ToString("N")[..8],
                    ["type"] = "function",
                    ["function"] = new JsonObject { ["name"] = name, ["arguments"] = args.ToJsonString() }
                })
            },
            ["finish_reason"] = "tool_calls"
        }),
        ["usage"] = new JsonObject { ["total_tokens"] = 10 }
    }.ToJsonString();
}
