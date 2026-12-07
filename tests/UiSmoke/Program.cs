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
        var csv = Path.Combine(samples, "sample_log.csv");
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

                vm.SelectedTabIndex = 1;
                await Task.Delay(300);
                vm.SelectedNode = vm.Workflow.Nodes[3];
                await Task.Delay(300);
                Snap(win, Path.Combine(outDir, "2-workflow.png"));

                vm.SelectedTabIndex = 2;
                await Task.Delay(300);
                vm.SelectedRow = vm.Rows.First(r => r.Key == "calculate_price");
                await Task.Delay(400);
                Console.WriteLine($"Rows={vm.Rows.Count} Current={vm.CurrentResult?.Verdict}");
                Snap(win, Path.Combine(outDir, "3-analysis.png"));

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
