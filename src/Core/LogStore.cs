using System.Text.RegularExpressions;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.Core;

/// <summary>Kho log trong bộ nhớ, đã nhóm theo run và sắp xếp theo thời gian.</summary>
public sealed class LogStore
{
    static readonly Regex Suspicious = new(
        @"error|exception|fail|timeout|timed out|traceback|fatal|denied|invalid|refused|rejected",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    readonly Dictionary<string, List<LogEvent>> _byRun = new(StringComparer.Ordinal);
    readonly Dictionary<string, List<LogEvent>> _byId = new(StringComparer.Ordinal);

    public static LogStore Empty { get; } = new(Array.Empty<LogEvent>());

    public IReadOnlyList<LogEvent> AllEvents { get; }
    public IReadOnlyList<RunInfo> Runs { get; }

    public LogStore(IEnumerable<LogEvent> events)
    {
        var all = events.ToList();
        AllEvents = all;
        foreach (var e in all)
        {
            if (!_byRun.TryGetValue(e.WorkflowRunId, out var l)) _byRun[e.WorkflowRunId] = l = new List<LogEvent>();
            l.Add(e);
            if (!_byId.TryGetValue(e.Id, out var il)) _byId[e.Id] = il = new List<LogEvent>();
            il.Add(e);
        }
        foreach (var l in _byRun.Values) l.Sort(Compare);

        var runs = new List<RunInfo>();
        foreach (var (runId, list) in _byRun)
        {
            var nodes = new List<string>();
            foreach (var e in list)
                if (!nodes.Any(n => KeyEquals(n, e.NodeKey))) nodes.Add(e.NodeKey);
            runs.Add(new RunInfo
            {
                RunId = runId,
                EventCount = list.Count,
                NodeKeys = nodes,
                StartText = list[0].CreatedAtRaw,
                EndText = list[^1].CreatedAtRaw
            });
        }
        Runs = runs.OrderBy(r => _byRun[r.RunId][0].CreatedAt ?? DateTime.MaxValue)
                   .ThenBy(r => r.RunId, StringComparer.Ordinal).ToList();
    }

    public static bool KeyEquals(string? a, string? b)
        => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Thời gian tăng dần; bằng nhau thì theo id (nếu là số) rồi theo thứ tự dòng trong CSV.</summary>
    public static int Compare(LogEvent a, LogEvent b)
    {
        if (a.CreatedAt.HasValue && b.CreatedAt.HasValue)
        {
            var c = a.CreatedAt.Value.CompareTo(b.CreatedAt.Value);
            if (c != 0) return c;
        }
        else if (a.CreatedAt.HasValue != b.CreatedAt.HasValue)
        {
            return a.CreatedAt.HasValue ? -1 : 1;
        }
        if (long.TryParse(a.Id, out var ia) && long.TryParse(b.Id, out var ib))
        {
            var c = ia.CompareTo(ib);
            if (c != 0) return c;
        }
        return a.RowNumber.CompareTo(b.RowNumber);
    }

    public bool HasRun(string? runId) => runId != null && _byRun.ContainsKey(runId);

    public IReadOnlyList<LogEvent> GetRunEvents(string runId)
        => _byRun.TryGetValue(runId, out var l) ? l : Array.Empty<LogEvent>();

    public List<LogEvent> GetNodeEvents(string runId, string nodeKey, string? eventType = null)
        => GetRunEvents(runId)
            .Where(e => KeyEquals(e.NodeKey, nodeKey))
            .Where(e => string.IsNullOrEmpty(eventType) ||
                        string.Equals(e.EventType, eventType, StringComparison.OrdinalIgnoreCase))
            .ToList();

    public LogEvent? FindById(string id, string? preferredRunId = null)
    {
        if (string.IsNullOrWhiteSpace(id)) return null;
        id = id.Trim().TrimStart('#');
        if (!_byId.TryGetValue(id, out var list)) return null;
        if (preferredRunId != null)
        {
            var p = list.FirstOrDefault(e => e.WorkflowRunId == preferredRunId);
            if (p != null) return p;
        }
        return list[0];
    }

    /// <summary>Tìm theo nội dung (payload / event_type). runId/nodeKey/eventType null = không lọc.</summary>
    public IEnumerable<LogEvent> Search(string? runId, string? nodeKey, string? eventType, string? text)
    {
        IEnumerable<LogEvent> src = runId != null ? GetRunEvents(runId) : AllEvents.OrderBy(e => e, Comparer<LogEvent>.Create(Compare));
        if (!string.IsNullOrWhiteSpace(nodeKey)) src = src.Where(e => KeyEquals(e.NodeKey, nodeKey));
        if (!string.IsNullOrWhiteSpace(eventType))
            src = src.Where(e => string.Equals(e.EventType, eventType, StringComparison.OrdinalIgnoreCase));
        if (!string.IsNullOrWhiteSpace(text))
            src = src.Where(e => Contains(e.PayloadText, text) || Contains(e.PayloadJson, text) || Contains(e.EventType, text) || Contains(e.Id, text));
        return src;
    }

    static bool Contains(string hay, string needle)
        => hay.Contains(needle, StringComparison.OrdinalIgnoreCase);

    public NodeStats GetNodeStats(string runId, string nodeKey)
    {
        var list = GetNodeEvents(runId, nodeKey);
        var types = list.GroupBy(e => e.EventType, StringComparer.OrdinalIgnoreCase)
                        .Select(g => new KeyValuePair<string, int>(g.Key, g.Count()))
                        .OrderByDescending(k => k.Value).ToList();
        var sus = list.Where(e => Suspicious.IsMatch(e.EventType) || Suspicious.IsMatch(e.PayloadText)).ToList();
        return new NodeStats
        {
            Count = list.Count,
            FirstTime = list.Count > 0 ? list[0].CreatedAtRaw : "",
            LastTime = list.Count > 0 ? list[^1].CreatedAtRaw : "",
            FirstId = list.Count > 0 ? list[0].Id : "",
            LastId = list.Count > 0 ? list[^1].Id : "",
            FirstTimeUtc = list.Count > 0 ? list[0].CreatedAt : null,
            LastTimeUtc = list.Count > 0 ? list[^1].CreatedAt : null,
            EventTypeCounts = types,
            SuspiciousCount = sus.Count,
            SuspiciousIds = sus.Take(8).Select(e => e.Id).ToList(),
            TotalPayloadChars = list.Sum(e => e.PayloadText.Length)
        };
    }

    public static string FormatEvent(LogEvent e, int maxPayloadChars)
    {
        var p = e.PayloadText;
        var body = JsonUtil.Truncate(p, maxPayloadChars, $"dùng get_event id=\"{e.Id}\" để đọc đầy đủ");
        return $"[id={e.Id}] time={e.CreatedAtRaw} node={e.NodeKey} type={e.EventType}\n  payload: {body}";
    }
}
