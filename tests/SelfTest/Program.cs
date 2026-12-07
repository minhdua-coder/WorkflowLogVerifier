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

// ---------- 4. Duyệt từng dòng log theo thời gian (LLM giả) ----------
var settings = new LlmSettings { Endpoint = "https://fake.openai.azure.com", Model = "fake", ApiKey = "k", MaxToolSteps = 8 };
var fake = new FakeLlm();
LlmClient NewClient() => new(settings, fake);

var project = new ProjectData { Workflow = wf };
var repo = new ResultRepository(project.Results);
var erepo = new EventAnalysisRepository(project.EventAnalyses, project.RunContexts);
var engine = new AnalysisEngine(logs, wf, repo, erepo, settings, NewClient);
var run2 = logs.GetRunEvents("run-002").ToList();
Check(run2.Count == 22, $"Run-002 có 22 event (thực tế {run2.Count})");
var trace = new List<string>();

// 4a. chạy dở rồi dừng giữa chừng (sau 10 event)
var cts = new CancellationTokenSource();
try
{
    await engine.AnalyzeRunAsync("run-002", true, trace.Add, (done, _) => { if (done == 10) cts.Cancel(); }, cts.Token);
    Check(false, "Phải dừng khi bị huỷ");
}
catch (OperationCanceledException) { Check(true, "Dừng giữa chừng bằng CancellationToken"); }
Check(erepo.Count("run-002") == 10, $"Đã lưu kết quả của 10 event trước khi dừng (thực tế {erepo.Count("run-002")})");
var ctx = erepo.GetContext("run-002");
Check(ctx != null && ctx.ProcessedCount == 10 && !ctx.Completed && ctx.LastEventId == run2[9].Id, "Ngữ cảnh tích luỹ lưu lại: đã xử lý 10, chưa hoàn tất");
Check(ctx!.RunState.Contains("run_state after " + run2[9].Id) && ctx.NodeStates.ContainsKey("RECEIVE_ORDER"), "Ngữ cảnh gồm tóm tắt run và trạng thái từng node (tra không phân biệt hoa thường)");
Check(erepo.ForRun("run-002").Select(a => a.Seq).SequenceEqual(Enumerable.Range(1, 10)), "Kết quả lưu theo thứ tự thời gian 1..10");
var firstPrompts = fake.EventPrompts.ToList();

// 4b. chạy tiếp từ chỗ dừng
fake.EventPrompts.Clear();
await engine.AnalyzeRunAsync("run-002", false, trace.Add, (_, _) => { }, CancellationToken.None);
var allPrompts = firstPrompts.Concat(fake.EventPrompts).ToList();
Check(fake.EventPrompts[0].id == run2[10].Id && fake.EventPrompts[0].prompt.Contains("Event #11/22"), "Chạy tiếp bắt đầu từ event 11, không phân tích lại 10 event đầu");
Check(fake.EventPrompts[0].prompt.Contains("run_state after " + run2[9].Id), "Lượt đầu sau khi chạy tiếp nhận đúng ngữ cảnh đã lưu");
Check(allPrompts.Select(p => p.id).SequenceEqual(run2.Select(e => e.Id)), "Mỗi event được phân tích đúng 1 lần theo thứ tự thời gian");
Check(erepo.Count("run-002") == 22 && erepo.GetContext("run-002")!.Completed, "Hoàn tất: 22 kết quả, ngữ cảnh đánh dấu hoàn tất");

// 4c. ngữ cảnh đưa vào prompt của từng lượt
Check(fake.EventSystem.Contains(LogTools.WorkflowText(wf).Trim()), "System prompt có mô tả tổng thể + đặc tả mọi node");
var p0 = allPrompts[0].prompt;
Check(p0.Contains("Event #1/22") && p0.Contains("event ĐẦU TIÊN") && p0.Contains("Node chứa event này: receive_order") && p0.Contains("Ý nghĩa/nhiệm vụ:"), "Event đầu: có vị trí, node chứa event và mô tả node");
var p1 = allPrompts[1].prompt;
Check(p1.Contains("run_state after " + run2[0].Id) && p1.Contains("digest-" + run2[0].Id) && p1.Contains("fact-" + run2[0].Id), "Event 2: nhận tóm tắt run, digest và dữ kiện của kết quả trước");
Check(p1.Contains($"Event liền trước trong run: [id={run2[0].Id}]") && p1.Contains("Event trước của CÙNG node"), "Event 2: biết event liền trước và event trước của cùng node");
var iCalc = run2.FindIndex(e => e.NodeKey == "calculate_price");
var pCalc = allPrompts[iCalc].prompt;
Check(pCalc.Contains("Node liền trước theo workflow: check_inventory") && pCalc.Contains("node_state check_inventory after"), "Event đầu của calculate_price: thấy node liền trước và TRẠNG THÁI của node đó");
var iFail = run2.FindIndex(e => e.Id == "37");
var pAfter = allPrompts[iFail + 1].prompt;
Check(pAfter.Contains("[event:37]") && pAfter.Contains("(critical)") && pAfter.Contains("total không cộng thuế"), "Vấn đề đã ghi nhận ở event trước được đưa vào ngữ cảnh các event sau");
Check(pAfter.Contains("validate_order (dùng quy tắc xác thực của)"), "Node liên quan do agent khai báo được đưa vào ngữ cảnh");
var iLast = run2.Count - 1;
Check(allPrompts[iLast].prompt.Contains("Event #22/22") && allPrompts[iLast].prompt.Contains("[event:37]"), "Event cuối vẫn thấy vấn đề từ đầu run (ngữ cảnh không bị mất)");
Check(allPrompts.All(p => p.prompt.Contains("payload (đã giải mã")), "Mọi lượt đều có payload của event hiện tại");

// 4d. kết quả từng event
var a37 = erepo.Get("run-002", "37")!;
Check(a37.Verdict == Verdict.Fail && a37.Seq == iFail + 1 && a37.NodeKey == "calculate_price" && a37.EventType == "node_output", "Kết quả event 37: fail, đúng seq/node/type do app điền từ log");
Check(a37.Evidence.Any(e => e.Status == EvidenceStatus.Verified && e.EventId == "37"), "Trích dẫn đúng → Verified");
Check(a37.Evidence.Any(e => e.EventId == "999999" && e.Status == EvidenceStatus.NotFound), "id bịa → NotFound");
Check(a37.Evidence.Any(e => e.Status == EvidenceStatus.QuoteMismatch), "quote bịa → QuoteMismatch");
Check(a37.Evidence.Any(e => e.Status == EvidenceStatus.OtherRun), "id thuộc run khác → OtherRun");
Check(a37.RelatedNodes.Count == 1 && a37.RelatedNodes[0].NodeKey == "validate_order" && a37.Facts.Count == 1, "Lưu node liên quan và dữ kiện");
var a34 = erepo.Get("run-002", "34")!;
Check(a34.Verdict == Verdict.Inconclusive && a34.Summary.Contains("không hoàn tất"), "Agent không nộp kết quả → lưu 'chưa kết luận' và đi tiếp");
Check(erepo.Get("run-002", "40") != null && trace.Any(t => t.Contains("get_event(")), "Agent được phép gọi tool (get_event) trong lượt phân tích event");
Check(fake.EventCalls == 22 + 1 + 2, $"Số lượt gọi LLM cho event = 22 + 1 (tool) + 2 (nhắc nộp) (thực tế {fake.EventCalls})");

// 4e. gộp theo node + tổng kết workflow
Check(repo.ForRun("run-002").Count == 6, "Có 5 kết luận node + 1 tổng kết");
var rCalc = repo.Get("run-002", "calculate_price")!;
Check(rCalc.Verdict == Verdict.Fail && rCalc.Issues.Any(i => i.Description.Contains("không cộng thuế")) && rCalc.Summary.Contains("node_state calculate_price after"), "Node calculate_price: fail, gộp issue và dùng trạng thái node làm tóm tắt");
Check(repo.Get("run-002", "check_inventory")!.Verdict == Verdict.Warning, "Node check_inventory: warning (có event lỗi/retry)");
var rRecv = repo.Get("run-002", "receive_order")!;
Check(rRecv.Verdict == Verdict.Pass && rRecv.Checks.Count == 1 && rRecv.Checks[0].Detail.Contains("gặp"), "Node đạt: các phép kiểm tra trùng tên được gộp");
var overall = repo.Get("run-002", NodeResult.WorkflowKey);
Check(overall != null && overall.Checks.Any(c => c.Name == "Thứ tự chạy"), "Tổng kết có gộp kiểm tra tất định");
Check(fake.WorkflowPrompt.Contains("Ngữ cảnh tích luỹ cuối cùng") && fake.WorkflowPrompt.Contains("run_state after " + run2[^1].Id) && fake.WorkflowPrompt.Contains("calculate_price: Fail"), "Bước tổng kết nhận ngữ cảnh tích luỹ và kết luận từng node");

// 4f. node không có log
var noDataEngine = new AnalysisEngine(logs, wf2, repo, erepo, settings, NewClient);
noDataEngine.BuildNodeResults("run-001");
Check(repo.Get("run-001", "ghost_node")!.Verdict == Verdict.NoData, "Node không có log → NoData (không tốn lượt LLM)");
Check(repo.Get("run-001", "receive_order")!.Verdict == Verdict.Inconclusive, "Node có log nhưng chưa phân tích event nào → chưa kết luận");

// 4g. làm lại từ đầu xoá kết quả cũ
var before = fake.EventCalls;
await engine.AnalyzeRunAsync("run-001", true, _ => { }, (_, _) => { }, CancellationToken.None);
Check(erepo.Count("run-001") == 20 && fake.EventCalls == before + 20, "Run-001 phân tích độc lập: 20 event, ngữ cảnh riêng theo run");
Check(erepo.GetContext("run-001")!.RunState.Contains("run_state after") && !erepo.GetContext("run-001")!.RunState.Contains("37"), "Ngữ cảnh của run-001 không lẫn với run-002");

// ---------- 4g2. Clone cấu hình không mang theo handler của bản gốc (lỗi "calling thread cannot access this object") ----------
{
    var orig = new LlmSettings { Endpoint = "https://e", Model = "m", ApiKey = "k", MaxToolSteps = 30, MaxOutputTokens = 5, Temperature = 0.2, OutputLanguage = "EN", Auth = AuthMode.Bearer, TimeoutSeconds = 9, ApiVersion = "v" };
    var fired = 0;
    orig.PropertyChanged += (_, _) => fired++;
    var cl = orig.Clone();
    cl.MaxToolSteps = 6;
    Check(fired == 0 && orig.MaxToolSteps == 30, "Đổi giá trị trên bản sao không kích hoạt handler của bản gốc (handler giao diện chạy sai luồng)");
    Check(cl.Endpoint == "https://e" && cl.Model == "m" && cl.ApiKey == "k" && cl.MaxOutputTokens == 5 && cl.Temperature == 0.2 && cl.OutputLanguage == "EN" && cl.Auth == AuthMode.Bearer && cl.TimeoutSeconds == 9 && cl.ApiVersion == "v", "Bản sao giữ đủ mọi thiết lập");
}

// ---------- 4h. Chọn node để phân tích (node bỏ chọn bị bỏ qua + LLM biết phạm vi) ----------
{
    var fake2 = new FakeLlm();
    var proj2 = new ProjectData { Workflow = wf };
    var repo3 = new ResultRepository(proj2.Results);
    var erepo3 = new EventAnalysisRepository(proj2.EventAnalyses, proj2.RunContexts);
    var eng3 = new AnalysisEngine(logs, wf, repo3, erepo3, settings, () => new LlmClient(settings, fake2))
    {
        ExcludedNodes = new[] { "VALIDATE_ORDER" } // cố ý viết hoa: so khớp không phân biệt hoa thường
    };
    var vIdx = run2.FindIndex(e => e.NodeKey == "validate_order");
    var vCount = run2.Count(e => e.NodeKey == "validate_order");
    var selCount = run2.Count - vCount;
    Check(vIdx > 0 && vCount > 0, $"Run-002 có event của validate_order để loại ({vCount} event)");

    var tr3 = new List<string>();
    await eng3.AnalyzeRunAsync("run-002", true, tr3.Add, (_, _) => { }, CancellationToken.None);
    var ids3 = fake2.EventPrompts.Select(p => p.id).ToList();
    Check(ids3.Count == selCount && !run2.Where(e => e.NodeKey == "validate_order").Any(e => ids3.Contains(e.Id)), $"Event của node bỏ chọn bị bỏ qua: chỉ {selCount}/{run2.Count} lượt LLM, không có lượt nào cho validate_order");
    Check(erepo3.Count("run-002") == selCount && erepo3.ForRun("run-002").All(a => !a.NodeKey.Equals("validate_order", StringComparison.OrdinalIgnoreCase)), "Không lưu kết quả cho event của node bỏ chọn");
    var after = erepo3.ForRun("run-002").First(a => a.Seq > vIdx);
    Check(after.Seq == run2.FindIndex(e => e.Id == after.EventId) + 1 && erepo3.ForRun("run-002").Select(a => a.Seq).Zip(Enumerable.Range(1, selCount)).Any(z => z.First != z.Second),
          "Seq giữ đúng vị trí thật trong run (không đánh số lại) dù có event bị bỏ qua");
    var c3 = erepo3.GetContext("run-002")!;
    Check(c3.Completed && c3.ProcessedCount == selCount && c3.TotalEvents == selCount && c3.SkippedCount == vCount && c3.ExcludedNodes.SequenceEqual(new[] { "VALIDATE_ORDER" }), "Ngữ cảnh lưu phạm vi: số event cần phân tích, số bị bỏ qua, node bỏ chọn");
    Check(EventAnalysisFormatter.ContextText(c3).Contains("KHÔNG chọn các node [VALIDATE_ORDER]"), "get_run_context cho agent chat biết phạm vi");

    Check(fake2.EventSystem.Contains("Node BỎ CHỌN: VALIDATE_ORDER") && fake2.EventSystem.Contains($"{vCount} event của các node này bị BỎ QUA") && fake2.EventSystem.Contains("Node ĐƯỢC chọn phân tích:") && !fake2.EventSystem.Contains("Node ĐƯỢC chọn phân tích: receive_order, validate_order"),
          "System prompt liệt kê node được chọn / bỏ chọn cho LLM");
    Check(fake2.EventPrompts.All(p => p.prompt.Contains("người dùng KHÔNG chọn node [VALIDATE_ORDER]")), "Prompt của MỌI event nhắc phạm vi phân tích");
    Check(fake2.EventPrompts.Any(p => p.prompt.Contains("node này BỎ CHỌN — event không được phân tích")), "Event nằm ngay sau event của node bỏ chọn được báo 'event liền trước' bị bỏ chọn");
    var pAfterV = fake2.EventPrompts.First(p => p.id == after.EventId).prompt;
    Check(!pAfterV.Contains("[event:" + run2[vIdx].Id + "]"), "Ngữ cảnh không chứa kết quả của event node bỏ chọn");
    var pCalc3 = fake2.EventPrompts.First(p => p.id == run2.First(e => e.NodeKey == "calculate_price").Id).prompt;
    Check(pCalc3.Contains("Node liền trước theo workflow: check_inventory"), "Node liền trước thật của calculate_price vẫn được mô tả");
    var pCheck = fake2.EventPrompts.First(p => p.id == run2.First(e => e.NodeKey == "check_inventory").Id).prompt;
    Check(pCheck.Contains("validate_order [BỎ CHỌN — không phân tích]") && pCheck.Contains("(node BỎ CHỌN — không được phân tích, không có trạng thái)"), "Node liền trước/liên quan bị bỏ chọn được đánh dấu rõ trong prompt");

    var vr = repo3.Get("run-002", "validate_order")!;
    Check(vr.Verdict == Verdict.Skipped && vr.EventCount == vCount && vr.Model.Contains("không gọi LLM"), "Node bỏ chọn → kết quả 'Bỏ qua' (không gọi LLM)");
    Check(repo3.Get("run-002", "receive_order")!.Verdict == Verdict.Pass, "Node được chọn vẫn được tổng hợp bình thường");
    Check(fake2.WorkflowPrompt.Contains("người dùng KHÔNG chọn node [VALIDATE_ORDER]") && fake2.WorkflowPrompt.Contains("validate_order: BỎ CHỌN — không phân tích"), "Bước tổng kết workflow cũng biết node nào bỏ chọn");

    // kiểm tra thứ tự/thiếu node không tính node bỏ chọn
    var seqEx = SequenceChecker.Check(logs, wf2, "run-001", new[] { "ghost_node" });
    Check(seqEx.Checks.First(c => c.Name == "Đủ node").Status == CheckStatus.Pass && seqEx.Checks.First(c => c.Name == "Đủ node").Detail.Contains("ghost_node"), "Node bỏ chọn không bị coi là 'thiếu node'");

    // đổi phạm vi rồi chạy tiếp: chọn lại validate_order → chỉ làm lại từ chỗ có event mới, không bỏ mất phần trước
    fake2.EventPrompts.Clear();
    eng3.ExcludedNodes = Array.Empty<string>();
    await eng3.AnalyzeRunAsync("run-002", false, tr3.Add, (_, _) => { }, CancellationToken.None);
    Check(fake2.EventPrompts.Count > 0 && fake2.EventPrompts[0].id == run2[vIdx].Id && !fake2.EventPrompts[0].prompt.Contains("người dùng KHÔNG chọn node"), "Chọn lại node: chạy tiếp từ event đầu tiên của node đó, prompt báo phạm vi 'tất cả node'");
    Check(erepo3.Count("run-002") == run2.Count && erepo3.GetContext("run-002")!.ExcludedNodes.Count == 0 && erepo3.GetContext("run-002")!.SkippedCount == 0, "Sau khi chọn lại: đủ 22 kết quả, ngữ cảnh không còn node bỏ chọn");
    Check(fake2.EventPrompts[0].prompt.Contains("khôi phục từ kết quả đã lưu") && fake2.EventPrompts[0].prompt.Contains("digest-" + run2[vIdx - 1].Id), "Phần phân tích trước đó được khôi phục vào ngữ cảnh khi đổi phạm vi");

    // bỏ chọn một node đã phân tích → xoá kết quả cũ của node đó, không gọi LLM thêm cho event
    var callsBefore = fake2.EventCalls;
    eng3.ExcludedNodes = new[] { "receive_order" };
    await eng3.AnalyzeRunAsync("run-002", false, tr3.Add, (_, _) => { }, CancellationToken.None);
    var recvCount = run2.Count(e => e.NodeKey == "receive_order");
    Check(fake2.EventCalls == callsBefore && erepo3.Count("run-002") == run2.Count - recvCount && erepo3.ForRun("run-002").All(a => a.NodeKey != "receive_order"), "Bỏ chọn node đã phân tích: xoá kết quả của node đó, không tốn thêm lượt LLM cho event");
    Check(repo3.Get("run-002", "receive_order")!.Verdict == Verdict.Skipped && tr3.Any(t => t.Contains("Đã xoá") && t.Contains("bỏ chọn")), "Kết luận node chuyển sang 'Bỏ qua' và có ghi nhật ký");
}

// ---------- 5. Lưu / nạp project ----------
var pf = Path.Combine(Path.GetTempPath(), "wfv_selftest.wfv.json");
project.CsvPath = "x.csv";
project.Chat.Add(new ChatRecord { Role = "user", Content = "hi" });
Storage.SaveProject(project, pf);
var back = Storage.LoadProject(pf);
Check(back.Results.Count == project.Results.Count && back.Workflow.Nodes.Count == 5 && back.Workflow.Nodes[2].Order == 3 && back.Chat.Count == 1, "Project lưu/nạp lại đầy đủ");
Check(back.EventAnalyses.Count == 42 && back.RunContexts.Count == 2, "Kết quả từng event và ngữ cảnh tích luỹ được lưu cùng project");
Check(back.EventAnalyses.Any(a => a.Evidence.Any(e => e.Status == EvidenceStatus.NotFound)) && back.EventAnalyses.Any(a => a.Verdict == Verdict.Fail), "Enum lưu dạng chữ và nạp lại đúng");
var erepo2 = new EventAnalysisRepository(back.EventAnalyses, back.RunContexts);
Check(erepo2.GetContext("run-002")!.NodeStates.ContainsKey("CALCULATE_PRICE"), "Sau khi nạp, trạng thái node vẫn tra không phân biệt hoa thường");
File.Delete(pf);

// ---------- 5b. Tìm trong kết quả từng event ----------
var hits = erepo.Search("không cộng thuế", "run-002", null, 5);
Check(hits.Count >= 1 && hits[0].a.EventId == "37", "Tìm trong kết quả từng event theo từ khoá");
Check(erepo.Search("không cộng thuế", "run-002", "receive_order", 5).Count == 0, "Lọc theo node khi tìm");

// ---------- 6. Chat có trích dẫn ----------
var chat = new ChatEngine(logs, wf, repo, erepo, settings, NewClient);
var ans = await chat.AskAsync("Node nào có vấn đề?", Array.Empty<ChatRecord>(), "run-002", null, default);
Check(ans.ToolTrace.Any(t => t.Contains("list_event_analyses")) && ans.ToolTrace.Any(t => t.Contains("list_saved_results")), "Chat tra cứu kết quả từng event và kết quả node đã lưu");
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

/// <summary>LLM giả: hành xử như agent đơn giản; ghi lại prompt từng event để kiểm tra ngữ cảnh; cố ý trích dẫn sai để kiểm tra bộ kiểm chứng.</summary>
sealed class FakeLlm : HttpMessageHandler
{
    public List<(string id, string prompt)> EventPrompts = new();
    public string EventSystem = "";
    public string WorkflowPrompt = "";
    public int EventCalls;

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct))!;
        var msgs = body["messages"]!.AsArray();
        var system = msgs[0]!["content"]!.ToString();
        var firstUser = msgs.First(m => m!["role"]!.ToString() == "user")!["content"]!.ToString();
        var toolMsgs = msgs.Where(m => m!["role"]!.ToString() == "tool").ToList();

        string json;
        if (system.Contains("trợ lý phân tích kết quả"))
        {
            json = toolMsgs.Count == 0 ? Call("list_event_analyses", new JsonObject { ["run_id"] = "run-002", ["limit"] = 5 })
                 : toolMsgs.Count == 1 ? Call("list_saved_results", new JsonObject { ["run_id"] = "run-002" })
                 : Text("Node calculate_price lỗi: total thiếu thuế [event:3]. Xem [result:run-002/calculate_price]. Bịa: [event:99999].");
        }
        else if (system.Contains("KẾT LUẬN TỔNG THỂ"))
        {
            WorkflowPrompt = firstUser;
            json = Call("submit_verdict", new JsonObject
            {
                ["verdict"] = "pass",
                ["summary"] = "Tổng hợp giả lập.",
                ["checks"] = new JsonArray(),
                ["evidence"] = new JsonArray()
            });
        }
        else if (system.Contains("DUYỆT TUẦN TỰ TỪNG DÒNG LOG"))
        {
            json = EventStep(system, firstUser, toolMsgs.Count, msgs.Count);
        }
        else throw new InvalidOperationException("Prompt không nhận diện được: " + system[..Math.Min(80, system.Length)]);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    }

    string EventStep(string system, string user, int toolCount, int msgCount)
    {
        var m = Regex.Match(user, @"## Event hiện tại cần phân tích\r?\n\[id=(?<id>\S+)\] time=(?<time>.+?) node=(?<node>\S+) type=(?<type>\S+)");
        if (!m.Success) throw new InvalidOperationException("Không đọc được event hiện tại từ prompt:\n" + user);
        var id = m.Groups["id"].Value;
        var node = m.Groups["node"].Value;
        var type = m.Groups["type"].Value;
        EventCalls++;
        if (msgCount == 2) // lượt đầu của event (chưa có tool/nhắc nộp)
        {
            EventPrompts.Add((id, user));
            EventSystem = system;
        }

        if (id == "34") return Text("Tôi chưa chắc, không nộp kết quả.");          // agent "hỏng": không gọi submit
        if (id == "40" && toolCount == 0) return Call("get_event", new JsonObject { ["id"] = "40" });

        var lines = user.Split('\n');
        var pi = Array.FindIndex(lines, l => l.StartsWith("payload (đã giải mã"));
        var payload = pi >= 0 && pi + 1 < lines.Length ? lines[pi + 1].TrimEnd('\r') : "";
        var quote = payload.Length > 25 ? payload[..25] : payload;

        var args = new JsonObject
        {
            ["verdict"] = type == "node_error" ? "warning" : "pass",
            ["summary"] = $"Giả lập: event {id} của {node} hợp lệ.",
            ["digest"] = "digest-" + id,
            ["run_state"] = "run_state after " + id,
            ["node_state"] = $"node_state {node} after {id}",
            ["facts"] = new JsonArray("fact-" + id),
            ["checks"] = new JsonArray(new JsonObject
            {
                ["name"] = "Hợp lệ", ["status"] = type == "node_error" ? "warn" : "pass", ["detail"] = "khớp đặc tả",
                ["evidence_ids"] = new JsonArray(id)
            }),
            ["issues"] = new JsonArray(),
            ["evidence"] = new JsonArray(new JsonObject { ["event_id"] = id, ["quote"] = quote, ["note"] = "thật" }),
            ["related_nodes"] = new JsonArray()
        };

        if (node == "calculate_price" && type == "node_output" && payload.Contains("\"tax\":30,\"total\":300"))
        {
            args["verdict"] = "fail";
            args["summary"] = "Giả lập: total không cộng thuế (300 thay vì 330).";
            args["issues"] = new JsonArray(new JsonObject
            {
                ["severity"] = "critical",
                ["description"] = "total không cộng thuế: 300 + 30 phải là 330",
                ["evidence_ids"] = new JsonArray(id)
            });
            args["evidence"] = new JsonArray(
                new JsonObject { ["event_id"] = id, ["quote"] = "\"tax\":30,\"total\":300", ["note"] = "thật" },
                new JsonObject { ["event_id"] = "999999", ["quote"] = "không tồn tại" },
                new JsonObject { ["event_id"] = id, ["quote"] = "cụm này không hề có trong log xyz" },
                new JsonObject { ["event_id"] = "3", ["quote"] = "receive" });
            args["related_nodes"] = new JsonArray(new JsonObject
            {
                ["node_key"] = "validate_order", ["relation"] = "dùng quy tắc xác thực của", ["note"] = "tổng phải khớp"
            });
        }
        return Call(LogTools.SubmitEventAnalysis, args);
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
