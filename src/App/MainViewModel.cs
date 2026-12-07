using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using Microsoft.Win32;
using WorkflowLogVerifier.Core;
using WorkflowLogVerifier.Core.Analysis;
using WorkflowLogVerifier.Core.Llm;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.App;

/// <summary>Một dòng trong danh sách node ở tab Phân tích.</summary>
public sealed class NodeRowVm : ObservableObject
{
    public string Key { get; init; } = "";
    public string Name { get; init; } = "";
    public string OrderText { get; init; } = "";
    public int EventCount { get; init; }
    public bool IsWorkflow => Key == NodeResult.WorkflowKey;
    public NodeResult? Result { get; init; }
    public Verdict? Verdict => Result?.Verdict;
    public string Title => IsWorkflow ? "Tổng kết workflow" : Key;
    public string Subtitle => IsWorkflow
        ? "kết luận toàn bộ run"
        : (string.IsNullOrWhiteSpace(Name) ? "" : Name.Trim() + " · ") + $"{EventCount} event";

    // ---- chọn node để phân tích (mặc định chọn hết)
    bool _selected = true;
    public bool InitialSelected { init => _selected = value; }
    public Action<NodeRowVm>? OnToggle { get; init; }
    public bool CanSelect => !IsWorkflow;
    public bool IsSelected
    {
        get => _selected;
        set { if (Set(ref _selected, value) && !IsWorkflow) OnToggle?.Invoke(this); }
    }
}

/// <summary>Một dòng log trong dòng thời gian của run + kết quả phân tích của nó (nếu có).</summary>
public sealed class EventRowVm : ObservableObject
{
    public int Seq { get; init; }
    public LogEvent Event { get; init; } = null!;
    public string Id => Event.Id;
    public string NodeKey => Event.NodeKey;
    public string EventType => Event.EventType;
    public string TimeText => Event.CreatedAtRaw;

    EventAnalysis? _analysis;
    public EventAnalysis? Analysis
    {
        get => _analysis;
        set
        {
            if (ReferenceEquals(_analysis, value)) return;
            _analysis = value;
            Raise(nameof(Analysis)); Raise(nameof(Verdict)); Raise(nameof(StatusText)); Raise(nameof(Digest)); Raise(nameof(IssueMark)); Raise(nameof(BatchText));
        }
    }

    bool _excluded;
    public bool IsExcluded
    {
        get => _excluded;
        set
        {
            if (!Set(ref _excluded, value)) return;
            Raise(nameof(Verdict)); Raise(nameof(StatusText)); Raise(nameof(Digest)); Raise(nameof(IssueMark)); Raise(nameof(BatchText));
        }
    }

    public Verdict? Verdict => IsExcluded ? null : Analysis?.Verdict;
    public string StatusText => IsExcluded ? "bỏ qua"
        : Analysis == null ? "chưa phân tích"
        : Analysis.Verdict switch
        {
            Core.Models.Verdict.Pass => "ĐẠT",
            Core.Models.Verdict.Warning => "CẢNH BÁO",
            Core.Models.Verdict.Fail => "LỖI",
            _ => "CHƯA KẾT LUẬN"
        };
    /// <summary>Nhận xét riêng của event (nếu nằm trong lô nhiều event), không thì tóm tắt (digest) chung.</summary>
    public string Digest => IsExcluded ? "(node bỏ chọn)" : Analysis == null ? ""
        : !string.IsNullOrWhiteSpace(Analysis.Note) ? Analysis.Note
        : string.IsNullOrWhiteSpace(Analysis.Digest) ? Analysis.Summary : Analysis.Digest;
    /// <summary>Số thứ tự lô và số event trong lô, ví dụ "#2 · 4 dòng"; trống nếu event được phân tích riêng.</summary>
    public string BatchText => !IsExcluded && Analysis is { InBatch: true } a ? $"#{a.BatchNo} · {a.BatchSize} dòng" : "";
    public string IssueMark => !IsExcluded && Analysis is { Issues.Count: > 0 } a ? $"⚠{a.Issues.Count}" : "";
}

public sealed class ChatItemVm
{
    public bool IsUser { get; init; }
    public string Who => IsUser ? "Bạn" : "Agent";
    public string Text { get; init; } = "";
    public DateTime Time { get; init; }
    public List<Citation> Citations { get; init; } = new();
    public string TraceText { get; init; } = "";
    public bool HasTrace => TraceText.Length > 0;
    public string TraceHeader => $"Các bước tra cứu của agent ({TraceText.Count(c => c == '\n') + 1})";
    public bool HasCitations => Citations.Count > 0;
    public int InvalidCitations => Citations.Count(c => !c.Valid);
    public string CitationHeader => InvalidCitations == 0
        ? $"Nguồn trích dẫn ({Citations.Count}) — mọi trích dẫn đều tồn tại trong log/kết quả đã lưu"
        : $"Nguồn trích dẫn ({Citations.Count}) — ⚠ {InvalidCitations} trích dẫn KHÔNG tồn tại, đừng tin câu đó";
}

public sealed class MainViewModel : ObservableObject
{
    public const string AllLabel = "(tất cả)";
    const int MaxGridRows = 3000;

    readonly Dispatcher _ui = Application.Current.Dispatcher;
    readonly DispatcherTimer _saveTimer = new() { Interval = TimeSpan.FromMilliseconds(900) };
    readonly DispatcherTimer _settingsTimer = new() { Interval = TimeSpan.FromMilliseconds(700) };
    readonly DispatcherTimer _refreshTimer = new() { Interval = TimeSpan.FromMilliseconds(250) };

    ProjectData _project = new();
    string _projectPath = Storage.DefaultProjectPath;
    LogStore _logs = LogStore.Empty;
    CancellationTokenSource? _cts;

    public MainViewModel()
    {
        NodeFilter.Changed += ApplyEventFilter;
        TypeFilter.Changed += ApplyEventFilter;
        var (settings, last) = Storage.LoadSettings();
        Settings = settings;
        Results = new ResultRepository(_project.Results);
        Results.Changed += OnResultsChanged;
        Analyses = new EventAnalysisRepository(_project.EventAnalyses, _project.RunContexts);
        Analyses.Changed += OnResultsChanged;
        _refreshTimer.Tick += (_, _) => { _refreshTimer.Stop(); RefreshAnalysisViews(); };

        _saveTimer.Tick += (_, _) => { _saveTimer.Stop(); SaveProjectNow(); };
        _settingsTimer.Tick += (_, _) => { _settingsTimer.Stop(); SaveSettingsNow(); };
        Settings.PropertyChanged += (_, _) => { _settingsTimer.Stop(); _settingsTimer.Start(); };

        // Commands
        PickCsvCommand = new AsyncCommand(PickCsvAsync, () => IsIdle);
        NewProjectCommand = new RelayCommand(NewProject, () => IsIdle);
        OpenProjectCommand = new AsyncCommand(OpenProjectAsync, () => IsIdle);
        SaveProjectAsCommand = new RelayCommand(SaveProjectAs);

        AddNodeCommand = new RelayCommand(AddNode, () => IsIdle);
        RemoveNodeCommand = new RelayCommand(RemoveNode, () => IsIdle && SelectedNode != null);
        MoveUpCommand = new RelayCommand(() => MoveNode(-1), () => IsIdle && SelectedNode != null);
        MoveDownCommand = new RelayCommand(() => MoveNode(1), () => IsIdle && SelectedNode != null);
        ImportNodesFromCsvCommand = new RelayCommand(ImportNodesFromCsv, () => IsIdle && SelectedRun != null);
        ImportWorkflowCommand = new RelayCommand(ImportWorkflow, () => IsIdle);
        ExportWorkflowCommand = new RelayCommand(ExportWorkflow);

        AnalyzeRunCommand = new AsyncCommand(() => AnalyzeRunAsync(false), () => IsIdle && SelectedRun != null);
        RestartRunCommand = new AsyncCommand(() => AnalyzeRunAsync(true), () => IsIdle && SelectedRun != null);
        FinalizeCommand = new AsyncCommand(FinalizeRunAsync, () => IsIdle && SelectedRun != null);
        SelectAllNodesCommand = new RelayCommand(() => SetAllNodes(true), () => IsIdle);
        SelectNoNodesCommand = new RelayCommand(() => SetAllNodes(false), () => IsIdle);
        CancelCommand = new RelayCommand(() => _cts?.Cancel(), () => !IsIdle);
        DeleteResultsCommand = new RelayCommand(DeleteResults, () => IsIdle && SelectedRun != null);
        ExportReportCommand = new RelayCommand(ExportReport, () => SelectedRun != null);
        OpenEvidenceCommand = new RelayCommand(p => { if (p is EvidenceItem e) OpenEvent(e.EventId, e.RunId); });

        SendChatCommand = new AsyncCommand(SendChatAsync, () => !IsChatBusy && !string.IsNullOrWhiteSpace(ChatInput));
        ClearChatCommand = new RelayCommand(ClearChat, () => !IsChatBusy);
        OpenCitationCommand = new RelayCommand(p => { if (p is Citation c) OpenCitation(c); });
        SuggestCommand = new RelayCommand(p => ChatInput = p?.ToString() ?? "");

        TestConnectionCommand = new AsyncCommand(TestConnectionAsync);

        Workflow.PropertyChanged += OnWorkflowChanged;
        HookWorkflow();
        _ = StartupAsync(last);
    }

    // ================================================================ khởi động / project

    async Task StartupAsync(string? last)
    {
        var path = last != null && File.Exists(last) ? last : Storage.DefaultProjectPath;
        if (File.Exists(path))
        {
            try { await LoadProjectAsync(path); return; }
            catch (Exception ex) { StatusText = "Không mở được project gần nhất: " + ex.Message; }
        }
        SelectedNode = Workflow.Nodes.FirstOrDefault();
    }

    public LlmSettings Settings { get; }
    public AuthMode[] AuthModes { get; } = Enum.GetValues<AuthMode>();
    public ResultRepository Results { get; private set; }
    public EventAnalysisRepository Analyses { get; private set; }
    public WorkflowDefinition Workflow => _project.Workflow;

    string _statusText = "Sẵn sàng. Bắt đầu bằng việc chọn file CSV ở tab ①.";
    public string StatusText { get => _statusText; set => Set(ref _statusText, value); }

    public string WindowTitle => $"Workflow Log Verifier — {Path.GetFileName(_projectPath)}";
    public string ProjectPath => _projectPath;

    int _tab;
    public int SelectedTabIndex
    {
        get => _tab;
        set { if (Set(ref _tab, value) && value == 2) RefreshAnalysisViews(); }
    }

    bool _isBusy;
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                Raise(nameof(IsIdle));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }
    public bool IsIdle => !_isBusy;

    void MarkDirty()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    void SaveProjectNow()
    {
        try
        {
            Storage.SaveProject(_project, _projectPath);
            SaveSettingsNow();
        }
        catch (Exception ex) { StatusText = "Không lưu được project: " + ex.Message; }
    }

    void SaveSettingsNow()
    {
        try { Storage.SaveSettings(Settings, _projectPath); }
        catch { /* bỏ qua */ }
    }

    public void Shutdown()
    {
        _saveTimer.Stop();
        _settingsTimer.Stop();
        SaveProjectNow();
    }

    void NewProject()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Tạo project mới",
            Filter = "Workflow Log Verifier project (*.wfv.json)|*.wfv.json",
            FileName = "project.wfv.json"
        };
        if (dlg.ShowDialog() != true) return;
        SaveProjectNow();
        UseProject(new ProjectData(), dlg.FileName);
        SaveProjectNow();
        StatusText = "Đã tạo project mới.";
    }

    async Task OpenProjectAsync()
    {
        var dlg = new OpenFileDialog { Title = "Mở project", Filter = "Project (*.wfv.json;*.json)|*.wfv.json;*.json" };
        if (dlg.ShowDialog() != true) return;
        SaveProjectNow();
        await LoadProjectAsync(dlg.FileName);
    }

    void SaveProjectAs()
    {
        var dlg = new SaveFileDialog
        {
            Title = "Lưu project thành…",
            Filter = "Workflow Log Verifier project (*.wfv.json)|*.wfv.json",
            FileName = Path.GetFileName(_projectPath)
        };
        if (dlg.ShowDialog() != true) return;
        _projectPath = dlg.FileName;
        Raise(nameof(WindowTitle));
        Raise(nameof(ProjectPath));
        SaveProjectNow();
        StatusText = "Đã lưu: " + _projectPath;
    }

    async Task LoadProjectAsync(string path)
    {
        var p = Storage.LoadProject(path);
        UseProject(p, path);
        StatusText = "Đã mở project: " + path;
        if (!string.IsNullOrWhiteSpace(p.CsvPath))
        {
            if (File.Exists(p.CsvPath)) await LoadCsvAsync(p.CsvPath, silent: true);
            else CsvStatus = $"Không tìm thấy file CSV đã dùng trước đó: {p.CsvPath}. Hãy chọn lại.";
        }
    }

    void UseProject(ProjectData p, string path)
    {
        Results.Changed -= OnResultsChanged;
        Analyses.Changed -= OnResultsChanged;
        Workflow.PropertyChanged -= OnWorkflowChanged;
        Workflow.Nodes.CollectionChanged -= OnNodesCollectionChanged;
        foreach (var n in Workflow.Nodes) n.PropertyChanged -= OnNodeChanged;

        _project = p;
        _projectPath = path;
        _logs = LogStore.Empty;
        Results = new ResultRepository(_project.Results);
        Results.Changed += OnResultsChanged;
        Analyses = new EventAnalysisRepository(_project.EventAnalyses, _project.RunContexts);
        Analyses.Changed += OnResultsChanged;
        _timelineRun = null;
        Workflow.PropertyChanged += OnWorkflowChanged;
        HookWorkflow();

        Runs.Clear();
        FilteredEvents = new ObservableCollection<LogEvent>();
        CsvStatus = "";
        CsvPathText = p.CsvPath ?? "";
        SelectedNode = Workflow.Nodes.FirstOrDefault();
        RebuildRows();
        RebuildChat();
        TraceText = "";
        Raise(nameof(Workflow));
        Raise(nameof(Results));
        Raise(nameof(Analyses));
        Raise(nameof(BatchSize)); Raise(nameof(BatchHint));
        Raise(nameof(WindowTitle));
        Raise(nameof(ProjectPath));
        RefreshAnalysisViews();
    }

    void HookWorkflow()
    {
        Workflow.Nodes.CollectionChanged += OnNodesCollectionChanged;
        foreach (var n in Workflow.Nodes) n.PropertyChanged += OnNodeChanged;
    }

    void OnWorkflowChanged(object? s, PropertyChangedEventArgs e) => MarkDirty();

    void OnNodeChanged(object? s, PropertyChangedEventArgs e)
    {
        if (e.PropertyName != nameof(NodeSpec.Order) && e.PropertyName != nameof(NodeSpec.Display)) MarkDirty();
    }

    void OnNodesCollectionChanged(object? s, NotifyCollectionChangedEventArgs e)
    {
        if (e.OldItems != null) foreach (NodeSpec n in e.OldItems) n.PropertyChanged -= OnNodeChanged;
        if (e.NewItems != null) foreach (NodeSpec n in e.NewItems) n.PropertyChanged += OnNodeChanged;
        MarkDirty();
        if (SelectedTabIndex == 2 && IsIdle) RefreshAnalysisViews();
    }

    // ================================================================ Tab 1: log CSV

    public ICommand PickCsvCommand { get; }
    public ICommand NewProjectCommand { get; }
    public ICommand OpenProjectCommand { get; }
    public ICommand SaveProjectAsCommand { get; }

    string _csvPathText = "";
    public string CsvPathText { get => _csvPathText; set => Set(ref _csvPathText, value); }
    string _csvStatus = "";
    public string CsvStatus { get => _csvStatus; set => Set(ref _csvStatus, value); }

    public ObservableCollection<RunInfo> Runs { get; } = new();
    public ObservableCollection<string> CsvNodeKeys { get; } = new();
    /// <summary>Bộ lọc chọn nhiều theo node_key / event_type (tab ① Log CSV).</summary>
    public MultiFilter NodeFilter { get; } = new(LogStore.KeyEquals!);
    public MultiFilter TypeFilter { get; } = new((a, b) => string.Equals(a, b, StringComparison.Ordinal));

    RunInfo? _selectedRun;
    public RunInfo? SelectedRun
    {
        get => _selectedRun;
        set
        {
            if (!Set(ref _selectedRun, value)) return;
            _project.SelectedRunId = value?.RunId;
            MarkDirty();
            RefreshFilterOptions();
            ApplyEventFilter();
            RefreshAnalysisViews();
            RebuildChat();
            CommandManager.InvalidateRequerySuggested();
        }
    }

    string _textFilter = "";
    public string TextFilter { get => _textFilter; set { if (Set(ref _textFilter, value ?? "")) ApplyEventFilter(); } }

    ObservableCollection<LogEvent> _filtered = new();
    public ObservableCollection<LogEvent> FilteredEvents { get => _filtered; private set => Set(ref _filtered, value); }

    string _filterInfo = "";
    public string FilterInfo { get => _filterInfo; set => Set(ref _filterInfo, value); }

    LogEvent? _selectedEvent;
    public LogEvent? SelectedEvent
    {
        get => _selectedEvent;
        set => Set(ref _selectedEvent, value);
    }

    async Task PickCsvAsync()
    {
        var dlg = new OpenFileDialog
        {
            Title = "Chọn file CSV log",
            Filter = "CSV (*.csv;*.txt)|*.csv;*.txt|Tất cả|*.*"
        };
        if (dlg.ShowDialog() != true) return;
        await LoadCsvAsync(dlg.FileName, silent: false);
    }

    public async Task LoadCsvAsync(string path, bool silent)
    {
        IsBusy = true;
        CsvStatus = "Đang đọc " + path + " …";
        try
        {
            var (store, res) = await Task.Run(() =>
            {
                var r = CsvLogReader.Load(path);
                return (new LogStore(r.Events), r);
            });
            _logs = store;
            _project.CsvPath = path;
            CsvPathText = path;
            Runs.Clear();
            foreach (var r in store.Runs) Runs.Add(r);
            var warn = res.Warnings.Count > 0 ? "  ⚠ " + string.Join(" ", res.Warnings) : "";
            CsvStatus = $"Đã nạp {res.Events.Count:N0} dòng, {store.Runs.Count} run (dấu phân cách '{(res.Delimiter == '\t' ? "TAB" : res.Delimiter.ToString())}').{warn}";
            StatusText = CsvStatus;
            var wanted = _project.SelectedRunId;
            SelectedRun = Runs.FirstOrDefault(r => r.RunId == wanted) ?? Runs.FirstOrDefault();
            RefreshCsvNodeKeys();
            RebuildChat();
            MarkDirty();
        }
        catch (Exception ex)
        {
            CsvStatus = "Lỗi đọc CSV: " + ex.Message;
            if (!silent) MessageBox.Show(ex.Message, "Không đọc được CSV", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { IsBusy = false; }
    }

    void RefreshCsvNodeKeys()
    {
        CsvNodeKeys.Clear();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in _logs.Runs)
            foreach (var k in r.NodeKeys)
                if (seen.Add(k)) CsvNodeKeys.Add(k);
    }

    void RefreshFilterOptions()
    {
        if (SelectedRun == null)
        {
            NodeFilter.Reset(Array.Empty<(string, int)>());
            TypeFilter.Reset(Array.Empty<(string, int)>());
            return;
        }
        var events = _logs.GetRunEvents(SelectedRun.RunId);
        // node_key theo thứ tự xuất hiện trong log, kèm số event
        NodeFilter.Reset(SelectedRun.NodeKeys.Select(k => (k, events.Count(e => LogStore.KeyEquals(e.NodeKey, k)))));
        TypeFilter.Reset(events.GroupBy(e => e.EventType).OrderBy(g => g.Key, StringComparer.Ordinal).Select(g => (g.Key, g.Count())));
    }

    void ApplyEventFilter()
    {
        IEnumerable<LogEvent> src = SelectedRun != null ? _logs.GetRunEvents(SelectedRun.RunId) : _logs.AllEvents;
        if (NodeFilter.IsActive) src = src.Where(e => NodeFilter.Matches(e.NodeKey));
        if (TypeFilter.IsActive) src = src.Where(e => TypeFilter.Matches(e.EventType));
        if (!string.IsNullOrWhiteSpace(TextFilter))
        {
            var t = TextFilter.Trim();
            src = src.Where(e => e.PayloadText.Contains(t, StringComparison.OrdinalIgnoreCase)
                              || e.PayloadJson.Contains(t, StringComparison.OrdinalIgnoreCase)
                              || e.EventType.Contains(t, StringComparison.OrdinalIgnoreCase)
                              || e.Id == t);
        }
        var all = src.ToList();
        FilteredEvents = new ObservableCollection<LogEvent>(all.Take(MaxGridRows));
        FilterInfo = all.Count > MaxGridRows
            ? $"Hiển thị {MaxGridRows:N0}/{all.Count:N0} event (thu hẹp bộ lọc để xem phần còn lại) — sắp xếp theo thời gian"
            : $"{all.Count:N0} event — sắp xếp theo thời gian";
    }

    public void OpenEvent(string id, string? runId)
    {
        var e = _logs.FindById(id, runId ?? SelectedRun?.RunId);
        if (e == null)
        {
            MessageBox.Show($"Không có event id '{id}' trong log đang nạp.", "Không tìm thấy", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }
        new EventDetailWindow(e) { Owner = Application.Current.MainWindow }.Show();
    }

    // ================================================================ Tab 2: workflow

    public ICommand AddNodeCommand { get; }
    public ICommand RemoveNodeCommand { get; }
    public ICommand MoveUpCommand { get; }
    public ICommand MoveDownCommand { get; }
    public ICommand ImportNodesFromCsvCommand { get; }
    public ICommand ImportWorkflowCommand { get; }
    public ICommand ExportWorkflowCommand { get; }

    NodeSpec? _selectedNode;
    public NodeSpec? SelectedNode
    {
        get => _selectedNode;
        set { if (Set(ref _selectedNode, value)) Raise(nameof(HasSelectedNode)); }
    }
    public bool HasSelectedNode => SelectedNode != null;

    void AddNode()
    {
        var n = new NodeSpec { Key = "", Name = "Node mới" };
        var idx = SelectedNode != null ? Workflow.Nodes.IndexOf(SelectedNode) + 1 : Workflow.Nodes.Count;
        Workflow.Nodes.Insert(idx, n);
        SelectedNode = n;
    }

    void RemoveNode()
    {
        if (SelectedNode == null) return;
        var i = Workflow.Nodes.IndexOf(SelectedNode);
        Workflow.Nodes.Remove(SelectedNode);
        SelectedNode = Workflow.Nodes.Count == 0 ? null : Workflow.Nodes[Math.Min(i, Workflow.Nodes.Count - 1)];
    }

    void MoveNode(int delta)
    {
        if (SelectedNode == null) return;
        var i = Workflow.Nodes.IndexOf(SelectedNode);
        var j = i + delta;
        if (j < 0 || j >= Workflow.Nodes.Count) return;
        var n = SelectedNode;
        Workflow.Nodes.Move(i, j);
        SelectedNode = n;
    }

    void ImportNodesFromCsv()
    {
        if (SelectedRun == null) return;
        var added = 0;
        foreach (var k in SelectedRun.NodeKeys)
            if (Workflow.Find(k) == null)
            {
                Workflow.Nodes.Add(new NodeSpec { Key = k, Name = k });
                added++;
            }
        SelectedNode ??= Workflow.Nodes.FirstOrDefault();
        StatusText = $"Đã thêm {added} node từ log của run '{SelectedRun.RunId}' (theo thứ tự xuất hiện). Hãy điền ý nghĩa, input, output cho từng node.";
    }

    void ImportWorkflow()
    {
        var dlg = new OpenFileDialog { Title = "Nhập định nghĩa workflow", Filter = "JSON (*.json)|*.json" };
        if (dlg.ShowDialog() != true) return;
        try
        {
            var wf = Storage.LoadWorkflow(dlg.FileName);
            if (Workflow.Nodes.Count > 0 &&
                MessageBox.Show("Thay thế định nghĩa workflow hiện tại?", "Nhập workflow", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes)
                return;
            Workflow.Name = wf.Name;
            Workflow.Description = wf.Description;
            Workflow.Nodes.Clear();
            foreach (var n in wf.Nodes.ToList()) Workflow.Nodes.Add(n);
            SelectedNode = Workflow.Nodes.FirstOrDefault();
            StatusText = $"Đã nhập workflow '{wf.Name}' ({wf.Nodes.Count} node).";
        }
        catch (Exception ex) { MessageBox.Show(ex.Message, "Không đọc được workflow", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    void ExportWorkflow()
    {
        var dlg = new SaveFileDialog { Title = "Xuất định nghĩa workflow", Filter = "JSON (*.json)|*.json", FileName = "workflow.json" };
        if (dlg.ShowDialog() != true) return;
        Storage.SaveWorkflow(Workflow, dlg.FileName);
        StatusText = "Đã xuất workflow: " + dlg.FileName;
    }

    // ================================================================ Tab 3: phân tích

    public ICommand AnalyzeRunCommand { get; }
    public ICommand RestartRunCommand { get; }
    public ICommand FinalizeCommand { get; }
    public ICommand SelectAllNodesCommand { get; }
    public ICommand SelectNoNodesCommand { get; }
    public ICommand CancelCommand { get; }
    public ICommand DeleteResultsCommand { get; }
    public ICommand ExportReportCommand { get; }
    public ICommand OpenEvidenceCommand { get; }

    public ObservableCollection<NodeRowVm> Rows { get; } = new();

    NodeRowVm? _selectedRow;
    public NodeRowVm? SelectedRow
    {
        get => _selectedRow;
        set
        {
            if (!Set(ref _selectedRow, value)) return;
            Raise(nameof(CurrentResult));
            Raise(nameof(CurrentSpecText));
            Raise(nameof(HasNoResult));
            CommandManager.InvalidateRequerySuggested();
        }
    }

    public NodeResult? CurrentResult => SelectedRow?.Result;
    public bool HasNoResult => SelectedRow != null && SelectedRow.Result == null;

    public string CurrentSpecText
    {
        get
        {
            if (SelectedRow == null) return "";
            if (SelectedRow.IsWorkflow) return Workflow.Description;
            var n = Workflow.Find(SelectedRow.Key);
            if (n == null) return "";
            var sb = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(n.Description)) sb.AppendLine("Ý nghĩa: " + n.Description);
            if (!string.IsNullOrWhiteSpace(n.Inputs)) sb.AppendLine("Input kỳ vọng: " + n.Inputs);
            if (!string.IsNullOrWhiteSpace(n.Outputs)) sb.AppendLine("Output kỳ vọng: " + n.Outputs);
            if (!string.IsNullOrWhiteSpace(n.Criteria)) sb.AppendLine("Tiêu chí: " + n.Criteria);
            return sb.ToString().TrimEnd();
        }
    }

    string _traceText = "";
    public string TraceText { get => _traceText; set => Set(ref _traceText, value); }

    double _progress;
    public double ProgressValue { get => _progress; set => Set(ref _progress, value); }
    string _progressText = "";
    public string ProgressText { get => _progressText; set => Set(ref _progressText, value); }

    // ---- chọn node để phân tích -------------------------------------------------

    bool IsExcludedKey(string key) => _project.ExcludedNodes.Any(x => LogStore.KeyEquals(x, key));

    /// <summary>Node bỏ chọn còn tồn tại trong định nghĩa workflow (bỏ tên node đã xoá/đổi).</summary>
    List<string> ExcludedNow() => _project.ExcludedNodes.Where(k => Workflow.Find(k) != null).ToList();

    /// <summary>Số event liên tiếp cùng node tối đa gộp vào một lượt LLM (1 = từng dòng một). Lưu theo project.</summary>
    public int BatchSize
    {
        get => Math.Clamp(_project.MaxBatchEvents, 1, AnalysisEngine.MaxBatchEventsLimit);
        set
        {
            var v = Math.Clamp(value, 1, AnalysisEngine.MaxBatchEventsLimit);
            if (_project.MaxBatchEvents == v) { Raise(nameof(BatchSize)); return; }
            _project.MaxBatchEvents = v;
            MarkDirty();
            Raise(nameof(BatchSize));
            Raise(nameof(BatchHint));
        }
    }

    public string BatchHint => BatchSize <= 1
        ? "Mỗi dòng log một lượt LLM (chậm, tốn nhất)."
        : $"Gộp tối đa {BatchSize} dòng LIỀN NHAU cùng node vào một lượt LLM. Node lặp lại xen kẽ → lô riêng.";

    public string ScopeInfo
    {
        get
        {
            var total = Workflow.Nodes.Count;
            var ex = ExcludedNow();
            if (total == 0) return "Chưa có node nào (tab ②).";
            if (ex.Count == 0) return $"Đã chọn tất cả {total} node.";
            var skipped = SelectedRun == null ? 0 : _logs.GetRunEvents(SelectedRun.RunId).Count(e => IsExcludedKey(e.NodeKey));
            return $"Đã chọn {total - ex.Count}/{total} node — sẽ BỎ QUA {skipped} event của: {string.Join(", ", ex)}. LLM được cho biết phạm vi này.";
        }
    }

    void OnNodeToggled(NodeRowVm r)
    {
        _project.ExcludedNodes.RemoveAll(k => LogStore.KeyEquals(k, r.Key));
        if (!r.IsSelected) _project.ExcludedNodes.Add(r.Key);
        MarkDirty();
        Raise(nameof(ScopeInfo));
        RefreshTimeline();
    }

    void SetAllNodes(bool selected)
    {
        _project.ExcludedNodes.Clear();
        if (!selected) _project.ExcludedNodes.AddRange(Workflow.Nodes.Select(n => n.Key));
        MarkDirty();
        RefreshAnalysisViews();
    }

    // ---- làm mới các khung hiển thị -----------------------------------------------

    void OnResultsChanged()
    {
        // có thể gọi từ luồng nền, nhiều lần liên tiếp → gom lại mỗi 250 ms
        _ui.BeginInvoke(() =>
        {
            MarkDirty();
            if (!_refreshTimer.IsEnabled) _refreshTimer.Start();
        });
    }

    void RefreshAnalysisViews()
    {
        RebuildRows();
        RefreshTimeline();
        RefreshContext();
    }

    // ---- timeline từng dòng log -----------------------------------------------------

    string? _timelineRun;
    ObservableCollection<EventRowVm> _timeline = new();
    public ObservableCollection<EventRowVm> Timeline { get => _timeline; private set => Set(ref _timeline, value); }

    EventRowVm? _selectedTimelineRow;
    public EventRowVm? SelectedTimelineRow
    {
        get => _selectedTimelineRow;
        set { if (Set(ref _selectedTimelineRow, value)) RaiseTimelineDetail(); }
    }

    public EventAnalysis? CurrentAnalysis => SelectedTimelineRow is { IsExcluded: false } r ? r.Analysis : null;
    public LogEvent? SelectedTimelineEvent => SelectedTimelineRow?.Event;
    public string TimelineNote => SelectedTimelineRow switch
    {
        null => "Chọn một dòng log ở bảng trên để xem phân tích của nó.",
        { IsExcluded: true } r => $"Event này thuộc node “{r.NodeKey}” đã BỎ CHỌN nên không được phân tích.",
        { Analysis: null } => "Event này chưa được phân tích. Bấm “▶ Phân tích / tiếp tục”.",
        _ => ""
    };

    void RaiseTimelineDetail()
    {
        Raise(nameof(CurrentAnalysis));
        Raise(nameof(SelectedTimelineEvent));
        Raise(nameof(TimelineNote));
    }

    string _timelineInfo = "";
    public string TimelineInfo { get => _timelineInfo; private set => Set(ref _timelineInfo, value); }

    void RefreshTimeline()
    {
        var run = SelectedRun?.RunId;
        if (run == null)
        {
            _timelineRun = null;
            Timeline = new ObservableCollection<EventRowVm>();
            SelectedTimelineRow = null;
            TimelineInfo = "";
            return;
        }
        var events = _logs.GetRunEvents(run);
        if (_timelineRun != run || Timeline.Count != events.Count || (events.Count > 0 && !ReferenceEquals(Timeline[0].Event, events[0])))
        {
            var keep = SelectedTimelineRow?.Id;
            var rows = new ObservableCollection<EventRowVm>();
            for (var i = 0; i < events.Count; i++) rows.Add(new EventRowVm { Seq = i + 1, Event = events[i] });
            _timelineRun = run;
            Timeline = rows;
            SelectedTimelineRow = keep == null ? null : rows.FirstOrDefault(r => r.Id == keep);
        }
        var map = new Dictionary<string, EventAnalysis>();
        foreach (var a in Analyses.ForRun(run)) map[a.EventId] = a;
        foreach (var r in Timeline)
        {
            r.IsExcluded = IsExcludedKey(r.NodeKey);
            r.Analysis = r.IsExcluded ? null : map.GetValueOrDefault(r.Id);
        }
        var toDo = Timeline.Count(r => !r.IsExcluded);
        var done = Timeline.Count(r => r.Analysis != null);
        var bad = Timeline.Count(r => r.Analysis is { Verdict: Verdict.Fail or Verdict.Warning });
        TimelineInfo = $"{done}/{toDo} event đã phân tích" + (Timeline.Count != toDo ? $" · {Timeline.Count - toDo} event bỏ qua (node bỏ chọn)" : "")
                     + (bad > 0 ? $" · {bad} có cảnh báo/lỗi" : "");
        RaiseTimelineDetail();
    }

    string _contextText = "";
    public string ContextText { get => _contextText; private set => Set(ref _contextText, value); }

    void RefreshContext()
    {
        var run = SelectedRun?.RunId;
        ContextText = run == null ? "" : EventAnalysisFormatter.ContextText(Analyses.GetContext(run));
    }

    int _analysisSubTab;
    public int AnalysisSubTab { get => _analysisSubTab; set => Set(ref _analysisSubTab, value); }

    void RebuildRows()
    {
        var keep = SelectedRow?.Key;
        Rows.Clear();
        var run = SelectedRun?.RunId;
        Raise(nameof(ScopeInfo));
        if (run == null)
        {
            SelectedRow = null;
            return;
        }
        Rows.Add(new NodeRowVm
        {
            Key = NodeResult.WorkflowKey,
            OrderText = "★",
            Result = Results.Get(run, NodeResult.WorkflowKey),
            EventCount = SelectedRun!.EventCount
        });
        foreach (var n in Workflow.Nodes)
            Rows.Add(new NodeRowVm
            {
                Key = n.Key,
                Name = n.Name,
                OrderText = n.Order.ToString(),
                Result = Results.Get(run, n.Key),
                EventCount = _logs.GetNodeEvents(run, n.Key).Count,
                InitialSelected = !IsExcludedKey(n.Key),
                OnToggle = OnNodeToggled
            });
        SelectedRow = Rows.FirstOrDefault(r => keep != null && r.Key == keep) ?? Rows.FirstOrDefault();
        // buộc cập nhật panel chi tiết khi kết quả thay đổi mà selection giữ nguyên key
        Raise(nameof(CurrentResult));
        Raise(nameof(HasNoResult));
        Raise(nameof(CurrentSpecText));
    }

    bool Preflight(out string runId)
    {
        runId = SelectedRun?.RunId ?? "";
        if (_logs.AllEvents.Count == 0 || SelectedRun == null)
        {
            MessageBox.Show("Hãy nạp file CSV và chọn một run trước (tab ①).", "Thiếu log", MessageBoxButton.OK, MessageBoxImage.Information);
            return false;
        }
        if (Workflow.Nodes.Count == 0 || Workflow.Nodes.Any(n => string.IsNullOrWhiteSpace(n.Key)))
        {
            MessageBox.Show("Hãy mô tả workflow (tab ②): cần ít nhất một node và mọi node đều có node_key.", "Thiếu workflow", MessageBoxButton.OK, MessageBoxImage.Information);
            SelectedTabIndex = 1;
            return false;
        }
        if (!LlmReady()) return false;
        return true;
    }

    bool LlmReady()
    {
        if (string.IsNullOrWhiteSpace(Settings.Endpoint) || string.IsNullOrWhiteSpace(Settings.Model) || string.IsNullOrWhiteSpace(Settings.ApiKey))
        {
            MessageBox.Show("Hãy nhập Endpoint URL, Model và API key ở tab ⑤.", "Chưa cấu hình LLM", MessageBoxButton.OK, MessageBoxImage.Information);
            SelectedTabIndex = 4;
            return false;
        }
        return true;
    }

    void AppendTrace(string s)
    {
        TraceText += (TraceText.Length > 0 ? "\n" : "") + $"{DateTime.Now:HH:mm:ss}  {s}";
        if (TraceText.Length > 200_000) TraceText = TraceText[^150_000..];
    }

    void OnProgress(int done, int total)
        => _ui.BeginInvoke(() =>
        {
            ProgressValue = total == 0 ? 0 : (double)done / total;
            ProgressText = done >= total - 1 ? "tổng hợp…" : $"{done}/{total - 1} event";
        });

    Task AnalyzeRunAsync(bool restart)
    {
        if (!Preflight(out var run)) return Task.CompletedTask;
        if (Workflow.Nodes.All(n => IsExcludedKey(n.Key)))
        {
            MessageBox.Show("Chưa chọn node nào để phân tích. Hãy tick ít nhất một node ở danh sách bên trái.", "Chưa chọn node",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return Task.CompletedTask;
        }
        var has = Analyses.Count(run) > 0;
        if (restart && has &&
            MessageBox.Show($"Làm lại từ đầu sẽ XOÁ toàn bộ kết quả từng dòng log, ngữ cảnh tích luỹ và kết luận node của run '{run}'. Tiếp tục?",
                "Làm lại từ đầu", MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes)
            return Task.CompletedTask;
        var title = restart || !has ? "Phân tích từng dòng log theo thời gian" : "Tiếp tục phân tích";
        return RunAnalysisAsync(title, (engine, trace, ct) => engine.AnalyzeRunAsync(run, restart, trace, OnProgress, ct));
    }

    Task FinalizeRunAsync()
    {
        if (!Preflight(out var run)) return Task.CompletedTask;
        if (Analyses.Count(run) == 0)
        {
            MessageBox.Show("Run này chưa có kết quả phân tích từng dòng log. Hãy bấm “▶ Phân tích / tiếp tục” trước.", "Chưa có kết quả",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return Task.CompletedTask;
        }
        return RunAnalysisAsync("Tổng hợp theo node + tổng kết workflow", (engine, trace, ct) => engine.FinalizeAsync(run, trace, OnProgress, ct));
    }

    async Task RunAnalysisAsync(string title, Func<AnalysisEngine, Action<string>, CancellationToken, Task> work)
    {
        IsBusy = true;
        _cts = new CancellationTokenSource();
        ProgressValue = 0;
        ProgressText = "";
        StatusText = title + " …";
        AppendTrace("▶ " + title);
        var excluded = ExcludedNow();
        AppendTrace(excluded.Count == 0 ? "ℹ Phạm vi: tất cả node." : $"ℹ Phạm vi: bỏ chọn {string.Join(", ", excluded)} — event của các node này bị bỏ qua.");
        var engine = new AnalysisEngine(_logs, Workflow, Results, Analyses, Settings.Clone()) { ExcludedNodes = excluded, MaxBatchEvents = BatchSize };
        Action<string> trace = s => _ui.BeginInvoke(() => AppendTrace(s));
        try
        {
            var ct = _cts.Token;
            await Task.Run(() => work(engine, trace, ct), ct);
            StatusText = title + ": hoàn tất.";
            AppendTrace("■ Hoàn tất");
            ProgressValue = 1;
        }
        catch (OperationCanceledException)
        {
            StatusText = "Đã dừng.";
            AppendTrace("■ Đã dừng theo yêu cầu");
        }
        catch (Exception ex)
        {
            StatusText = "Lỗi: " + ex.Message;
            AppendTrace("❌ " + ex.Message);
            MessageBox.Show(ex.Message, "Phân tích thất bại", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            IsBusy = false;
            _cts?.Dispose();
            _cts = null;
            RefreshAnalysisViews();
            SaveProjectNow();
        }
    }

    void DeleteResults()
    {
        if (SelectedRun == null) return;
        if (MessageBox.Show($"Xoá toàn bộ kết quả phân tích đã lưu của run '{SelectedRun.RunId}' (từng dòng log, ngữ cảnh, kết luận node)?", "Xoá kết quả",
                MessageBoxButton.YesNo, MessageBoxImage.Warning) != MessageBoxResult.Yes) return;
        Results.RemoveRun(SelectedRun.RunId);
        Analyses.RemoveRun(SelectedRun.RunId);
    }

    void ExportReport()
    {
        if (SelectedRun == null) return;
        var dlg = new SaveFileDialog
        {
            Title = "Xuất báo cáo",
            Filter = "Markdown (*.md)|*.md",
            FileName = $"bao-cao-{SelectedRun.RunId}.md"
        };
        if (dlg.ShowDialog() != true) return;
        var sb = new StringBuilder();
        sb.AppendLine($"# Báo cáo kiểm định workflow — run `{SelectedRun.RunId}`");
        sb.AppendLine($"_Workflow: {Workflow.Name}. File log: {_project.CsvPath}. Xuất lúc {DateTime.Now:yyyy-MM-dd HH:mm}_");
        sb.AppendLine();
        var list = Results.ForRun(SelectedRun.RunId)
            .OrderBy(r => r.IsWorkflowLevel ? 0 : 1)
            .ThenBy(r => Workflow.Nodes.ToList().FindIndex(n => LogStore.KeyEquals(n.Key, r.NodeKey)))
            .ToList();
        var ex = ExcludedNow();
        sb.AppendLine(ex.Count == 0
            ? "**Phạm vi:** tất cả node được phân tích."
            : $"**Phạm vi:** KHÔNG phân tích node {string.Join(", ", ex)} (event của chúng bị bỏ qua).");
        sb.AppendLine();
        if (list.Count == 0) sb.AppendLine("(Chưa có kết quả phân tích.)");
        foreach (var r in list)
        {
            sb.AppendLine("---");
            sb.AppendLine("```");
            sb.AppendLine(ResultFormatter.ToText(r).TrimEnd());
            sb.AppendLine("```");
        }
        sb.AppendLine();
        sb.AppendLine("## Ngữ cảnh tích luỹ cuối cùng");
        sb.AppendLine("```");
        sb.AppendLine(EventAnalysisFormatter.ContextText(Analyses.GetContext(SelectedRun.RunId)).TrimEnd());
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("## Phân tích từng dòng log (theo thời gian)");
        foreach (var a in Analyses.ForRun(SelectedRun.RunId))
        {
            sb.AppendLine("---");
            sb.AppendLine("```");
            sb.AppendLine(EventAnalysisFormatter.ToText(a).TrimEnd());
            sb.AppendLine("```");
        }
        File.WriteAllText(dlg.FileName, sb.ToString(), new UTF8Encoding(true));
        StatusText = "Đã xuất báo cáo: " + dlg.FileName;
    }

    // ================================================================ Tab 4: chat

    public ICommand SendChatCommand { get; }
    public ICommand ClearChatCommand { get; }
    public ICommand OpenCitationCommand { get; }
    public ICommand SuggestCommand { get; }

    public ObservableCollection<ChatItemVm> ChatItems { get; } = new();

    string _chatInput = "";
    public string ChatInput { get => _chatInput; set => Set(ref _chatInput, value); }

    bool _chatBusy;
    public bool IsChatBusy
    {
        get => _chatBusy;
        private set { if (Set(ref _chatBusy, value)) CommandManager.InvalidateRequerySuggested(); }
    }

    string _chatStatus = "";
    public string ChatStatus { get => _chatStatus; set => Set(ref _chatStatus, value); }

    ChatEngine NewChatEngine() => new(_logs, Workflow, Results, Analyses, Settings.Clone());

    void RebuildChat()
    {
        ChatItems.Clear();
        var eng = NewChatEngine();
        foreach (var r in _project.Chat)
            ChatItems.Add(ToVm(r, eng.ExtractCitations(r.Content, SelectedRun?.RunId)));
    }

    static ChatItemVm ToVm(ChatRecord r, List<Citation> cites) => new()
    {
        IsUser = r.Role == "user",
        Text = r.Content,
        Time = r.TimeUtc.ToLocalTime(),
        Citations = r.Role == "user" ? new List<Citation>() : cites,
        TraceText = string.Join("\n", r.ToolTrace)
    };

    async Task SendChatAsync()
    {
        var q = ChatInput.Trim();
        if (q.Length == 0 || !LlmReady()) return;
        if (Results.Snapshot().Count == 0 && _logs.AllEvents.Count == 0)
        {
            MessageBox.Show("Chưa có log hay kết quả phân tích nào để hỏi. Hãy nạp CSV và chạy phân tích trước.", "Chưa có dữ liệu", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var history = _project.Chat.ToList();
        var userRec = new ChatRecord { Role = "user", Content = q };
        _project.Chat.Add(userRec);
        ChatItems.Add(ToVm(userRec, new List<Citation>()));
        ChatInput = "";
        IsChatBusy = true;
        ChatStatus = "Agent đang tra cứu…";
        var engine = NewChatEngine();
        var runId = SelectedRun?.RunId;
        _cts = new CancellationTokenSource();
        try
        {
            var ct = _cts.Token;
            var ans = await Task.Run(() => engine.AskAsync(q, history, runId,
                s => _ui.BeginInvoke(() => ChatStatus = s), ct), ct);
            var rec = new ChatRecord { Role = "assistant", Content = ans.Text, ToolTrace = ans.ToolTrace };
            _project.Chat.Add(rec);
            ChatItems.Add(ToVm(rec, ans.Citations));
        }
        catch (OperationCanceledException)
        {
            ChatItems.Add(new ChatItemVm { IsUser = false, Text = "(đã dừng)", Time = DateTime.Now });
        }
        catch (Exception ex)
        {
            // Không lưu lỗi vào lịch sử gửi cho LLM; chỉ hiển thị.
            ChatItems.Add(new ChatItemVm { IsUser = false, Text = "❌ " + ex.Message, Time = DateTime.Now });
        }
        finally
        {
            IsChatBusy = false;
            ChatStatus = "";
            _cts?.Dispose();
            _cts = null;
            MarkDirty();
        }
    }

    void ClearChat()
    {
        if (_project.Chat.Count == 0) return;
        if (MessageBox.Show("Xoá toàn bộ lịch sử chat?", "Xoá chat", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        _project.Chat.Clear();
        ChatItems.Clear();
        MarkDirty();
    }

    void OpenCitation(Citation c)
    {
        if (!c.Valid)
        {
            MessageBox.Show("Trích dẫn này KHÔNG tồn tại trong log/kết quả đã lưu — có thể agent đã bịa.\n\n" + c.Label,
                "Trích dẫn không hợp lệ", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (c.Kind == CitationKind.Event && c.Event != null)
        {
            new EventDetailWindow(c.Event) { Owner = Application.Current.MainWindow }.Show();
        }
        else if (c.Result != null)
        {
            var run = Runs.FirstOrDefault(r => r.RunId == c.Result.RunId);
            if (run != null) SelectedRun = run;
            SelectedTabIndex = 2;
            RefreshAnalysisViews();
            AnalysisSubTab = 1;
            SelectedRow = Rows.FirstOrDefault(r => LogStore.KeyEquals(r.Key, c.Result.NodeKey));
        }
    }

    // ================================================================ Tab 5: LLM

    public ICommand TestConnectionCommand { get; }

    string _testResult = "";
    public string TestResult { get => _testResult; set => Set(ref _testResult, value); }

    public string ResolvedUrl
    {
        get
        {
            try { return LlmClient.BuildUrl(Settings); }
            catch (Exception ex) { return ex.Message; }
        }
    }

    public void RefreshResolvedUrl() => Raise(nameof(ResolvedUrl));

    async Task TestConnectionAsync()
    {
        TestResult = "Đang gọi thử…";
        try
        {
            using var client = new LlmClient(Settings.Clone());
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(Math.Max(10, Settings.TimeoutSeconds)));
            TestResult = "✔ Kết nối được\n" + await client.PingAsync(cts.Token);
        }
        catch (Exception ex) { TestResult = "✘ " + ex.Message; }
    }
}
