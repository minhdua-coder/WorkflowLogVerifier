using System.Diagnostics;
using System.IO;
using System.Text.Json.Nodes;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using WorkflowLogVerifier.App;
using WorkflowLogVerifier.Core;
using WorkflowLogVerifier.Core.Analysis;
using WorkflowLogVerifier.Core.Models;

// Smoke test giao diện: dựng project mẫu, mở MainWindow thật, kiểm tra binding và chụp từng tab ra PNG.
// Dùng: UiSmoke.exe <samplesDir> <outDir>
static class Program
{
    [STAThread]
    static int Main(string[] args)
    {
        var samples = args[0];
        var outDir = args[1];
        Directory.CreateDirectory(outDir);
        Console.SetOut(new StreamWriter(Path.Combine(outDir, "smoke.log")) { AutoFlush = true });
        var dataDir = Path.Combine(outDir, "data");
        if (Directory.Exists(dataDir)) Directory.Delete(dataDir, true);
        Directory.CreateDirectory(dataDir);
        Environment.SetEnvironmentVariable("WFV_DATA_DIR", dataDir);

        // ---- dựng project mẫu có sẵn kết quả ----
        // bản sao CSV mẫu + 1 event có JSON lồng nhau (", tiếng Việt ễ) để thử hiển thị/giải mã
        var csv = Path.Combine(outDir, "log_nested.csv");
        var nestedPayload = """{"callId":"call_ZYrW6dW","tool":"update_document_extraction_result","kind":"tool","succeeded":true,"result":"{\"$type\":\"text\",\"text\":\"{\\u0022success\\u0022:false,\\u0022message\\u0022:\\u0022Không tìm thấy hồ sơ Nguy\\u1ec5n V\\u0103n A\\u0022,\\u0022data\\u0022:false,\\u0022count\\u0022:3}\",\"annotations\":null}","truncated":false,"error":null}""";
        File.Copy(Path.Combine(samples, "sample_log.csv"), csv, true);
        File.AppendAllText(csv, "\r\n9001,run-002,calculate_price,agent.tool.result,\"" + nestedPayload.Replace("\"", "\"\"") + "\",2026-12-01 11:00:04.900\r\n");
        var logs = new LogStore(CsvLogReader.Load(csv).Events);
        var wf = Storage.LoadWorkflow(Path.Combine(samples, "sample_workflow.json"));
        var project = new ProjectData { CsvPath = csv, SelectedRunId = "run-002", Workflow = wf };
        var repo = new ResultRepository(project.Results);

        repo.Upsert(EvidenceVerifier.BuildResult(JsonNode.Parse("""
        {"verdict":"fail","summary":"calculate_price tính sai: subtotal=300 và tax=30 nhưng total=300 (thiếu thuế). Đúng ra total phải là 330.",
         "input_observed":"items: SKU-A x3 @100, SKU-C x1 @0","output_observed":"subtotal 300, tax 30, total 300",
         "checks":[{"name":"subtotal = Σ qty×unit_price","status":"pass","detail":"3×100 + 1×0 = 300, khớp.","evidence_ids":["37"]},
                   {"name":"total = subtotal + tax","status":"fail","detail":"300 + 30 = 330 nhưng total=300.","evidence_ids":["37"]}],
         "issues":[{"severity":"critical","description":"total không cộng thuế → khách bị tính thiếu 30.","evidence_ids":["37"]}],
         "evidence":[{"event_id":"37","quote":"\"subtotal\":300,\"tax_rate\":0.1,\"tax\":30,\"total\":300","note":"output của node"},
                     {"event_id":"36","quote":"không có trong log này"}]}
        """)!.AsObject(), logs, "run-002", "calculate_price", "Tính giá", 4, "gpt-demo"));

        repo.Upsert(EvidenceVerifier.BuildResult(JsonNode.Parse("""
        {"verdict":"pass","summary":"receive_order chuẩn hoá đúng 2 line thành 2 item.","checks":[{"name":"Không mất line","status":"pass","detail":"2 line vào, 2 item ra","evidence_ids":["22","23"]}],
         "issues":[],"evidence":[{"event_id":"23","quote":"\"sku\":\"SKU-A\",\"qty\":3,\"unit_price\":100","note":"item 1"},{"event_id":"22","quote":"\"quantity\":3"}]}
        """)!.AsObject(), logs, "run-002", "receive_order", "Nhận đơn hàng", 4, "gpt-demo"));

        // phân tích từng dòng log: run-002 đã duyệt tới event 37, phần sau chưa phân tích (để thấy cả hai trạng thái)
        var erepo = new EventAnalysisRepository(project.EventAnalyses, project.RunContexts);
        var run2 = logs.GetRunEvents("run-002");
        var idx37 = run2.ToList().FindIndex(e => e.Id == "37");
        var idxEnd = run2.ToList().FindIndex(e => e.Id == "38");   // hết lô calculate_price
        // lô = các event LIỀN NHAU cùng node (gộp một lượt LLM)
        var batchNoOf = new int[run2.Count]; var batchSizeOf = new int[run2.Count];
        for (int i = 0, b = 0; i < run2.Count;)
        {
            var j = i; while (j + 1 < run2.Count && run2[j + 1].NodeKey == run2[i].NodeKey) j++;
            b++; for (var k = i; k <= j; k++) { batchNoOf[k] = b; batchSizeOf[k] = j - i + 1; }
            i = j + 1;
        }
        for (var i = 0; i <= idxEnd; i++)
        {
            var e = run2[i];
            var bad = e.Id == "37";
            var a = new EventAnalysis
            {
                BatchNo = batchNoOf[i], BatchSize = batchSizeOf[i], Note = batchSizeOf[i] > 1 ? (bad ? "total=300 sai: thiếu thuế 30" : $"{e.EventType}: hợp lệ") : "",
                RunId = "run-002", EventId = e.Id, Seq = i + 1, NodeKey = e.NodeKey, EventType = e.EventType, Time = e.CreatedAtRaw,
                Verdict = bad ? Verdict.Fail : Verdict.Pass, Model = "gpt-demo", TotalTokens = 1800 + i * 30,
                Summary = bad ? "total=300 nhưng subtotal 300 + tax 30 phải là 330: node tính thiếu thuế." : $"{e.EventType} của {e.NodeKey} hợp lệ so với đặc tả, nhất quán với các bước trước.",
                Digest = bad ? "calculate_price: total=300 sai (phải 330), thiếu thuế 30" : $"{e.NodeKey}/{e.EventType} ổn",
                Facts = { bad ? "subtotal=300, tax=30, total=300" : $"ghi nhận {e.EventType}" },
                Checks = { new CheckItem { Name = bad ? "total = subtotal + tax" : "Đúng vai trò node", Status = bad ? CheckStatus.Fail : CheckStatus.Pass, Detail = bad ? "300 + 30 = 330 ≠ 300" : "khớp đặc tả", EvidenceIds = { e.Id } } }
            };
            if (bad)
            {
                a.Issues.Add(new IssueItem { Severity = "critical", Description = "total không cộng thuế → khách bị tính thiếu 30.", EvidenceIds = { e.Id } });
                a.RelatedNodes.Add(new RelatedNodeRef { NodeKey = "validate_order", Relation = "nhận output của", Note = "tổng tiền phải khớp đơn đã xác thực" });
                a.Evidence.Add(new EvidenceItem { EventId = e.Id, RunId = "run-002", NodeKey = e.NodeKey, EventType = e.EventType, Quote = "\"tax\":30,\"total\":300", Note = "output sai", Status = EvidenceStatus.Verified });
                a.Evidence.Add(new EvidenceItem { EventId = "999999", RunId = "run-002", Quote = "không có", Status = EvidenceStatus.NotFound });
            }
            erepo.Upsert(a);
        }
        erepo.SetContext(new RunContext
        {
            RunId = "run-002", ProcessedCount = idxEnd + 1, TotalEvents = run2.Count, LastEventId = "38",
            RunState = "Đơn hàng đã nhận và xác thực, tồn kho đủ. calculate_price trả total=300 trong khi subtotal+tax=330 → lỗi nghiêm trọng đang mở.",
            NodeStates = { ["receive_order"] = "đã chuẩn hoá 2 line → 2 item", ["validate_order"] = "đơn hợp lệ", ["check_inventory"] = "đủ hàng (sau 1 retry)", ["calculate_price"] = "total sai: 300 thay vì 330" }
        });

        project.Chat.Add(new ChatRecord { Role = "user", Content = "Node nào có vấn đề?" });
        project.Chat.Add(new ChatRecord
        {
            Role = "assistant",
            Content = "- **calculate_price** lỗi: total=300 thiếu thuế 30 [event:37] [result:run-002/calculate_price].\n- Tham chiếu bịa: [event:99999].",
            ToolTrace = new List<string> { "🔧 list_saved_results({\"run_id\":\"run-002\"})", "   ↳ 420 ký tự", "🔧 get_event({\"id\":\"37\"})" }
        });
        Storage.SaveProject(project, Storage.DefaultProjectPath);

        var bindingLog = Path.Combine(outDir, "binding-errors.txt");
        if (File.Exists(bindingLog)) File.Delete(bindingLog);
        var listener = new TextWriterTraceListener(bindingLog);
        PresentationTraceSources.Refresh();
        PresentationTraceSources.DataBindingSource.Listeners.Add(listener);
        PresentationTraceSources.DataBindingSource.Switch.Level = SourceLevels.Warning;

        var app = new WorkflowLogVerifier.App.App();
        app.InitializeComponent();
        var win = new MainWindow();
        var failed = false;

        win.Loaded += async (_, _) =>
        {
            try
            {
                await Task.Delay(2500);
                var vm = (MainViewModel)win.DataContext;
                Console.WriteLine($"Runs={vm.Runs.Count} Nodes={vm.Workflow.Nodes.Count} Events={vm.FilteredEvents.Count} Run={vm.SelectedRun?.RunId}");
                vm.SelectedEvent = vm.FilteredEvents.FirstOrDefault(e => e.Id == "37");
                Snap(win, Path.Combine(outDir, "1-log.png"));

                // --- bộ lọc chọn nhiều ---
                var total = vm.FilteredEvents.Count;
                Console.WriteLine($"Node options={vm.NodeFilter.Options.Count} Type options={vm.TypeFilter.Options.Count} (tổng {total} event)");
                vm.NodeFilter.Options.First(o => o.Name == "calculate_price").IsChecked = true;
                vm.NodeFilter.Options.First(o => o.Name == "receive_order").IsChecked = true;
                var two = vm.FilteredEvents.Count;
                var expect = vm.FilteredEvents.Count(e => e.NodeKey is "calculate_price" or "receive_order");
                Console.WriteLine($"Chọn 2 node → {two} event (đếm lại {expect}); Summary='{vm.NodeFilter.Summary}'");
                if (two != expect || two >= total || two == 0) throw new Exception("Lọc nhiều node sai");
                vm.TypeFilter.Options.First(o => o.Name == "node_output").IsChecked = true;
                vm.TypeFilter.Options.First(o => o.Name == "agent.tool.result").IsChecked = true;
                Console.WriteLine($"+ 2 event_type → {vm.FilteredEvents.Count} event; Summary='{vm.TypeFilter.Summary}'");
                if (vm.FilteredEvents.Any(e => e.EventType is not ("node_output" or "agent.tool.result"))) throw new Exception("Lọc nhiều event_type sai");
                vm.SelectedEvent = vm.FilteredEvents.FirstOrDefault(e => e.Id == "9001");
                await Task.Delay(400);
                Snap(win, Path.Combine(outDir, "1b-log-multifilter.png"));
                var boxes = FindAll<MultiSelectBox>(win).ToList();
                var pop = (System.Windows.Controls.Primitives.Popup)boxes[0].FindName("Pop");
                pop.IsOpen = true;
                await Task.Delay(500);
                SnapElement((FrameworkElement)pop.Child, Path.Combine(outDir, "1c-multiselect-popup.png"));
                pop.IsOpen = false;
                vm.NodeFilter.ClearCommand.Execute(null);
                vm.TypeFilter.ClearCommand.Execute(null);
                if (vm.FilteredEvents.Count != total) throw new Exception("Bỏ chọn phải trả về toàn bộ event");
                vm.SelectedEvent = vm.FilteredEvents.FirstOrDefault(e => e.Id == "9001");
                await Task.Delay(300);
                Snap(win, Path.Combine(outDir, "1d-json-colored.png"));

                vm.SelectedTabIndex = 1;
                await Task.Delay(300);
                vm.SelectedNode = vm.Workflow.Nodes[3];
                await Task.Delay(300);
                Snap(win, Path.Combine(outDir, "2-workflow.png"));

                vm.SelectedTabIndex = 2;
                await Task.Delay(500);
                // --- timeline từng dòng log ---
                Console.WriteLine($"Timeline={vm.Timeline.Count} info='{vm.TimelineInfo}' scope='{vm.ScopeInfo}'");
                if (vm.Timeline.Count != run2.Count) throw new Exception("Timeline phải có đủ event của run");
                vm.SelectedTimelineRow = vm.Timeline.First(r => r.Id == "37");
                await Task.Delay(500);
                if (vm.CurrentAnalysis?.Verdict != Verdict.Fail) throw new Exception("Event 37 phải hiện kết quả fail");
                Snap(win, Path.Combine(outDir, "3a-timeline.png"));
                var r37 = vm.Timeline.First(r => r.Id == "37");
                if (r37.BatchText != $"#{batchNoOf[idx37]} · {batchSizeOf[idx37]} dòng" || batchSizeOf[idx37] != 4 || r37.Digest != "total=300 sai: thiếu thuế 30" || vm.CurrentAnalysis.BatchInfo.Length == 0) throw new Exception($"Cột Lô/nhận xét riêng sai: '{r37.BatchText}' / '{r37.Digest}'");
                if (vm.BatchSize != 10) throw new Exception("Mặc định gộp 10 dòng/lượt");
                vm.BatchSize = 999;
                if (vm.BatchSize != 50) throw new Exception("Kích thước lô phải bị chặn ở 50");
                vm.BatchSize = 0;
                if (vm.BatchSize != 1 || !vm.BatchHint.Contains("Mỗi dòng log một lượt")) throw new Exception("Kích thước lô tối thiểu 1");
                vm.BatchSize = 10;
                vm.SelectedTimelineRow = vm.Timeline.First(r => r.Seq == idxEnd + 2);
                await Task.Delay(300);
                if (vm.CurrentAnalysis != null || !vm.TimelineNote.Contains("chưa được phân tích")) throw new Exception("Event chưa phân tích phải có ghi chú");

                // --- chọn node: bỏ chọn validate_order ---
                if (vm.Rows.Where(r => r.CanSelect).Any(r => !r.IsSelected)) throw new Exception("Mặc định phải chọn hết node");
                vm.Rows.First(r => r.Key == "validate_order").IsSelected = false;
                await Task.Delay(300);
                var skippedRows = vm.Timeline.Count(r => r.IsExcluded);
                Console.WriteLine($"Bỏ chọn validate_order → {skippedRows} event bị bỏ qua; scope='{vm.ScopeInfo}'");
                if (skippedRows != run2.Count(e => e.NodeKey == "validate_order") || skippedRows == 0 || !vm.ScopeInfo.Contains("BỎ QUA")) throw new Exception("Bỏ chọn node không có hiệu lực");
                vm.SelectedTimelineRow = vm.Timeline.First(r => r.IsExcluded);
                await Task.Delay(300);
                if (!vm.TimelineNote.Contains("BỎ CHỌN")) throw new Exception("Event của node bỏ chọn phải có ghi chú");
                Snap(win, Path.Combine(outDir, "3b-scope.png"));
                vm.SelectAllNodesCommand.Execute(null);
                await Task.Delay(200);
                if (vm.Timeline.Any(r => r.IsExcluded)) throw new Exception("Chọn tất cả phải bỏ trạng thái bỏ qua");

                // --- kết luận node + ngữ cảnh ---
                vm.AnalysisSubTab = 1;
                vm.SelectedRow = vm.Rows.First(r => r.Key == "calculate_price");
                await Task.Delay(400);
                Console.WriteLine($"Rows={vm.Rows.Count} Current={vm.CurrentResult?.Verdict}");
                Snap(win, Path.Combine(outDir, "3-analysis.png"));
                vm.AnalysisSubTab = 2;
                await Task.Delay(300);
                Console.WriteLine("Context: " + vm.ContextText.Replace("\n", " | "));
                if (!vm.ContextText.Contains("calculate_price")) throw new Exception("Ngữ cảnh tích luỹ phải hiện trạng thái node");
                Snap(win, Path.Combine(outDir, "3c-context.png"));
                vm.AnalysisSubTab = 0;

                vm.SelectedTabIndex = 3;
                await Task.Delay(500);
                Console.WriteLine($"ChatItems={vm.ChatItems.Count} citations={vm.ChatItems.LastOrDefault()?.Citations.Count}");
                Snap(win, Path.Combine(outDir, "4-chat.png"));

                vm.Settings.Endpoint = "https://demo.openai.azure.com";
                vm.Settings.Model = "gpt-demo";
                vm.SelectedTabIndex = 4;
                await Task.Delay(400);
                Snap(win, Path.Combine(outDir, "5-settings.png"));
            }
            catch (Exception ex)
            {
                failed = true;
                Console.WriteLine("SMOKE ERROR: " + ex);
            }
            finally { app.Shutdown(); }
        };

        app.Run(win);
        listener.Flush();
        string errs;
        using (var fs = new FileStream(bindingLog, FileMode.OpenOrCreate, FileAccess.Read, FileShare.ReadWrite))
        using (var sr = new StreamReader(fs)) errs = sr.ReadToEnd();
        Console.WriteLine(string.IsNullOrWhiteSpace(errs) ? "Không có lỗi binding." : "LỖI BINDING:\n" + errs);
        return failed ? 1 : 0;
    }

    static IEnumerable<T> FindAll<T>(DependencyObject root) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++)
        {
            var c = VisualTreeHelper.GetChild(root, i);
            if (c is T t) yield return t;
            foreach (var x in FindAll<T>(c)) yield return x;
        }
    }

    static void SnapElement(FrameworkElement el, string path)
    {
        el.UpdateLayout();
        var w = Math.Max(1, (int)Math.Ceiling(el.ActualWidth));
        var h = Math.Max(1, (int)Math.Ceiling(el.ActualHeight));
        var bmp = new RenderTargetBitmap(w, h, 96, 96, PixelFormats.Pbgra32);
        bmp.Render(el);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }

    static void Snap(Window w, string path)
    {
        w.UpdateLayout();
        var dpi = VisualTreeHelper.GetDpi(w);
        var width = (int)(w.ActualWidth * dpi.DpiScaleX);
        var height = (int)(w.ActualHeight * dpi.DpiScaleY);
        var bmp = new RenderTargetBitmap(width, height, 96 * dpi.DpiScaleX, 96 * dpi.DpiScaleY, PixelFormats.Pbgra32);
        bmp.Render(w);
        var enc = new PngBitmapEncoder();
        enc.Frames.Add(BitmapFrame.Create(bmp));
        using var fs = File.Create(path);
        enc.Save(fs);
    }
}
