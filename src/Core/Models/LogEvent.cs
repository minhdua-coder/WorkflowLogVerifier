namespace WorkflowLogVerifier.Core.Models;

/// <summary>Một dòng log trong file CSV.</summary>
public sealed class LogEvent
{
    public string Id { get; init; } = "";
    public string WorkflowRunId { get; init; } = "";
    public string NodeKey { get; init; } = "";
    public string EventType { get; init; } = "";
    public string PayloadJson { get; init; } = "";
    /// <summary>Giá trị create_at nguyên văn trong CSV.</summary>
    public string CreatedAtRaw { get; init; } = "";
    /// <summary>create_at đã parse (UTC). Null nếu không parse được.</summary>
    public DateTime? CreatedAt { get; init; }
    /// <summary>Số thứ tự dòng dữ liệu trong CSV (bắt đầu từ 1, không tính header).</summary>
    public int RowNumber { get; init; }

    string? _payloadText;
    /// <summary>Payload đã giải mã sâu (JSON lồng nhau được mở ra, \uXXXX thành ký tự thật), dạng 1 dòng. Dùng cho hiển thị, tìm kiếm, gửi cho agent.</summary>
    public string PayloadText => _payloadText ??= JsonUtil.CompactJson(PayloadJson);

    public string PayloadPreview
    {
        get
        {
            var s = PayloadText.Replace("\r", " ").Replace("\n", " ");
            return s.Length <= 160 ? s : s.Substring(0, 160) + "…";
        }
    }
}

public sealed class RunInfo
{
    public string RunId { get; init; } = "";
    public int EventCount { get; init; }
    public List<string> NodeKeys { get; init; } = new();
    public string StartText { get; init; } = "";
    public string EndText { get; init; } = "";
    public string NodeKeysText => string.Join(" → ", NodeKeys);
    public override string ToString() => $"{RunId}  ({EventCount} events)";
}

public sealed class NodeStats
{
    public int Count { get; init; }
    public string FirstTime { get; init; } = "";
    public string LastTime { get; init; } = "";
    public string FirstId { get; init; } = "";
    public string LastId { get; init; } = "";
    public DateTime? FirstTimeUtc { get; init; }
    public DateTime? LastTimeUtc { get; init; }
    public List<KeyValuePair<string, int>> EventTypeCounts { get; init; } = new();
    public int SuspiciousCount { get; init; }
    public List<string> SuspiciousIds { get; init; } = new();
    public int TotalPayloadChars { get; init; }
}
