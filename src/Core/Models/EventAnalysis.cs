using System.Text.Json.Serialization;

namespace WorkflowLogVerifier.Core.Models;

/// <summary>Node mà một event có liên quan tới (do agent nhận định khi phân tích event).</summary>
public sealed class RelatedNodeRef
{
    public string NodeKey { get; set; } = "";
    /// <summary>Quan hệ, vd: "nhận output của", "bàn giao cho", "cùng xử lý một mã đơn với", "retry của"...</summary>
    public string Relation { get; set; } = "";
    public string Note { get; set; } = "";
    [JsonIgnore] public string Text => string.IsNullOrWhiteSpace(Note) ? $"{NodeKey} — {Relation}" : $"{NodeKey} — {Relation}: {Note}";
}

/// <summary>
/// Kết quả phân tích MỘT dòng log. Agent duyệt log theo thứ tự thời gian; mỗi event được phân tích trong ngữ cảnh
/// (node của nó, mô tả node, mô tả tổng thể workflow, kết quả các bước trước, node liên quan) và kết quả được lưu lại
/// để đưa vào ngữ cảnh của các lượt phân tích sau.
/// </summary>
public sealed class EventAnalysis
{
    public string RunId { get; set; } = "";
    public string EventId { get; set; } = "";
    /// <summary>Thứ tự (bắt đầu từ 1) của event trong run, theo thời gian tăng dần.</summary>
    public int Seq { get; set; }
    public string NodeKey { get; set; } = "";
    public string EventType { get; set; } = "";
    public string Time { get; set; } = "";

    public Verdict Verdict { get; set; } = Verdict.Inconclusive;
    /// <summary>Event này có ý nghĩa gì / đã xảy ra điều gì, đúng hay sai so với đặc tả.</summary>
    public string Summary { get; set; } = "";
    /// <summary>1 dòng ngắn, đưa vào ngữ cảnh các lượt sau.</summary>
    public string Digest { get; set; } = "";
    public List<CheckItem> Checks { get; set; } = new();
    public List<IssueItem> Issues { get; set; } = new();
    public List<EvidenceItem> Evidence { get; set; } = new();
    public List<RelatedNodeRef> RelatedNodes { get; set; } = new();
    /// <summary>Dữ kiện quan trọng rút ra từ event cần mang theo cho các bước sau (mã đơn, tổng tiền, trạng thái...).</summary>
    public List<string> Facts { get; set; } = new();

    /// <summary>Số thứ tự của lô (nhóm event liên tiếp cùng node được phân tích trong MỘT lượt LLM); 0 = không theo lô.</summary>
    public int BatchNo { get; set; }
    /// <summary>Số event trong lô. Với lô &gt;1: Summary/Checks/Issues/Evidence/RelatedNodes/Facts/Digest là kết luận CHUNG của lô, còn Verdict/Note là riêng từng event.</summary>
    public int BatchSize { get; set; } = 1;
    /// <summary>Nhận xét riêng của event này trong lô (rỗng nếu lô chỉ có 1 event).</summary>
    public string Note { get; set; } = "";

    public DateTime AnalyzedAtUtc { get; set; } = DateTime.UtcNow;
    public string Model { get; set; } = "";
    /// <summary>Token của lượt gọi LLM; với lô nhiều event chỉ ghi ở event đầu lô để cộng không bị trùng.</summary>
    public int TotalTokens { get; set; }

    [JsonIgnore] public bool InBatch => BatchSize > 1;
    [JsonIgnore] public string BatchInfo => InBatch ? $"Phân tích theo lô #{BatchNo}: {BatchSize} event liên tiếp cùng node trong một lượt — các mục bên dưới là kết luận CHUNG của lô; nhận xét riêng event ở mục trên." : "";

    [JsonIgnore] public string RelatedText => string.Join("; ", RelatedNodes.Select(r => r.Text));
    [JsonIgnore] public int UnverifiedEvidenceCount
        => Evidence.Count(e => e.Status is EvidenceStatus.QuoteMismatch or EvidenceStatus.NotFound or EvidenceStatus.OtherRun);
}

/// <summary>
/// Ngữ cảnh tích luỹ của một run sau khi duyệt tới event thứ <see cref="ProcessedCount"/>.
/// Được đính vào prompt của lượt phân tích tiếp theo.
/// </summary>
public sealed class RunContext
{
    public string RunId { get; set; } = "";
    /// <summary>Tóm tắt toàn run đến thời điểm hiện tại (do agent viết lại sau mỗi event).</summary>
    public string RunState { get; set; } = "";
    /// <summary>Trạng thái từng node đến thời điểm hiện tại (key = node_key).</summary>
    public Dictionary<string, string> NodeStates { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>Số event ĐÃ phân tích (chỉ tính event của node được chọn).</summary>
    public int ProcessedCount { get; set; }
    /// <summary>Số event cần phân tích (event của node được chọn).</summary>
    public int TotalEvents { get; set; }
    /// <summary>Các node không được chọn trong lần chạy này: event của chúng bị bỏ qua.</summary>
    public List<string> ExcludedNodes { get; set; } = new();
    /// <summary>Số event bị bỏ qua do thuộc node không được chọn.</summary>
    public int SkippedCount { get; set; }
    public string LastEventId { get; set; } = "";
    public bool Completed { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
}
