using System.Text.Json.Serialization;

namespace WorkflowLogVerifier.Core.Models;

public enum Verdict { Pass, Warning, Fail, Inconclusive, NoData, Skipped }
public enum CheckStatus { Pass, Fail, Warn, Unknown }
public enum EvidenceStatus
{
    /// <summary>Event tồn tại trong run và quote khớp nguyên văn với log.</summary>
    Verified,
    /// <summary>Event tồn tại nhưng quote KHÔNG tìm thấy trong log.</summary>
    QuoteMismatch,
    /// <summary>Event tồn tại, agent không đưa quote.</summary>
    NoQuote,
    /// <summary>Không có event nào mang id này.</summary>
    NotFound,
    /// <summary>Event có id này nhưng thuộc run khác.</summary>
    OtherRun
}

public sealed class CheckItem
{
    public string Name { get; set; } = "";
    public CheckStatus Status { get; set; }
    public string Detail { get; set; } = "";
    public List<string> EvidenceIds { get; set; } = new();
    [JsonIgnore] public string EvidenceText => string.Join(", ", EvidenceIds.Select(i => "#" + i));
}

public sealed class IssueItem
{
    /// <summary>critical | major | minor | info</summary>
    public string Severity { get; set; } = "minor";
    public string Description { get; set; } = "";
    public List<string> EvidenceIds { get; set; } = new();
    [JsonIgnore] public string EvidenceText => string.Join(", ", EvidenceIds.Select(i => "#" + i));
}

public sealed class EvidenceItem
{
    public string EventId { get; set; } = "";
    public string RunId { get; set; } = "";
    /// <summary>Do ứng dụng điền từ log thật (không lấy từ agent).</summary>
    public string NodeKey { get; set; } = "";
    /// <summary>Do ứng dụng điền từ log thật (không lấy từ agent).</summary>
    public string EventType { get; set; } = "";
    public string Time { get; set; } = "";
    public string Quote { get; set; } = "";
    public string Note { get; set; } = "";
    public EvidenceStatus Status { get; set; }

    [JsonIgnore]
    public string StatusText => Status switch
    {
        EvidenceStatus.Verified => "✔ khớp log",
        EvidenceStatus.QuoteMismatch => "✘ quote không có trong log",
        EvidenceStatus.NoQuote => "• không có quote",
        EvidenceStatus.NotFound => "✘ id không tồn tại",
        EvidenceStatus.OtherRun => "⚠ thuộc run khác",
        _ => ""
    };
}

public sealed class NodeResult
{
    public const string WorkflowKey = "__workflow__";

    public string RunId { get; set; } = "";
    public string NodeKey { get; set; } = "";
    public string NodeName { get; set; } = "";
    public Verdict Verdict { get; set; } = Verdict.Inconclusive;
    public string Summary { get; set; } = "";
    public string InputObserved { get; set; } = "";
    public string OutputObserved { get; set; } = "";
    public List<CheckItem> Checks { get; set; } = new();
    public List<IssueItem> Issues { get; set; } = new();
    public List<EvidenceItem> Evidence { get; set; } = new();
    public int EventCount { get; set; }
    public DateTime AnalyzedAtUtc { get; set; } = DateTime.UtcNow;
    public string Model { get; set; } = "";
    public int TotalTokens { get; set; }

    [JsonIgnore] public bool IsWorkflowLevel => NodeKey == WorkflowKey;
    [JsonIgnore] public int UnverifiedEvidenceCount
        => Evidence.Count(e => e.Status is EvidenceStatus.QuoteMismatch or EvidenceStatus.NotFound or EvidenceStatus.OtherRun);
}

/// <summary>Một tin nhắn trong khung chat được lưu cùng project.</summary>
public sealed class ChatRecord
{
    public string Role { get; set; } = "user"; // user | assistant
    public string Content { get; set; } = "";
    public DateTime TimeUtc { get; set; } = DateTime.UtcNow;
    public List<string> ToolTrace { get; set; } = new();
}

public sealed class ProjectData
{
    public int Version { get; set; } = 1;
    public string? CsvPath { get; set; }
    public string? SelectedRunId { get; set; }
    public WorkflowDefinition Workflow { get; set; } = new();
    /// <summary>Các node người dùng BỎ CHỌN khi phân tích (mặc định rỗng = phân tích tất cả node). Log của các node này bị bỏ qua.</summary>
    public List<string> ExcludedNodes { get; set; } = new();
    /// <summary>Số event liên tiếp cùng node tối đa gộp vào một lượt LLM khi phân tích (1 = từng dòng một).</summary>
    public int MaxBatchEvents { get; set; } = 10;
    public List<NodeResult> Results { get; set; } = new();
    /// <summary>Kết quả phân tích từng dòng log (duyệt theo thời gian).</summary>
    public List<EventAnalysis> EventAnalyses { get; set; } = new();
    /// <summary>Ngữ cảnh tích luỹ của từng run (để dừng/chạy tiếp và đưa vào lượt phân tích sau).</summary>
    public List<RunContext> RunContexts { get; set; } = new();
    public List<ChatRecord> Chat { get; set; } = new();
}
