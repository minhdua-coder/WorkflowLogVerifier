using System.Globalization;
using System.Text;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.Core;

public sealed class CsvLoadResult
{
    public List<LogEvent> Events { get; } = new();
    public List<string> Warnings { get; } = new();
    public char Delimiter { get; set; } = ',';
}

/// <summary>Đọc CSV theo RFC 4180 (hỗ trợ xuống dòng và dấu nháy kép trong ô — cần cho cột event_payload_json).</summary>
public static class CsvLogReader
{
    static readonly string[] IdNames = { "id", "event_id" };
    static readonly string[] RunNames = { "workflow_run_id", "run_id", "workflowrunid" };
    static readonly string[] NodeNames = { "node_key", "node", "nodekey" };
    static readonly string[] TypeNames = { "event_type", "type", "eventtype" };
    static readonly string[] PayloadNames = { "event_payload_json", "event_payload", "payload", "payload_json" };
    static readonly string[] TimeNames = { "create_at", "created_at", "createat", "createdat", "timestamp", "time" };

    public static CsvLoadResult Load(string path)
    {
        var result = new CsvLoadResult { Delimiter = DetectDelimiter(path) };
        using var sr = new StreamReader(path, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        using var rows = ReadRows(sr, result.Delimiter).GetEnumerator();

        if (!rows.MoveNext()) throw new InvalidDataException("File CSV rỗng.");
        var header = rows.Current.Select(Normalize).ToList();

        int Find(string[] names)
        {
            foreach (var n in names)
            {
                var i = header.IndexOf(n);
                if (i >= 0) return i;
            }
            return -1;
        }

        int cId = Find(IdNames), cRun = Find(RunNames), cNode = Find(NodeNames),
            cType = Find(TypeNames), cPayload = Find(PayloadNames), cTime = Find(TimeNames);

        var missing = new List<string>();
        if (cId < 0) missing.Add("id");
        if (cRun < 0) missing.Add("workflow_run_id");
        if (cNode < 0) missing.Add("node_key");
        if (cType < 0) missing.Add("event_type");
        if (cPayload < 0) missing.Add("event_payload_json");
        if (cTime < 0) missing.Add("create_at");
        if (missing.Count > 0)
            throw new InvalidDataException(
                $"Thiếu cột: {string.Join(", ", missing)}. Header tìm thấy: {string.Join(", ", header)}");

        string Get(string[] r, int i) => i < r.Length ? r[i] : "";

        var rowNo = 0;
        var shortRows = 0;
        var badTime = 0;
        while (rows.MoveNext())
        {
            var r = rows.Current;
            rowNo++;
            if (r.Length < header.Count) shortRows++;
            var raw = Get(r, cTime).Trim();
            var t = ParseTime(raw);
            if (t == null && raw.Length > 0) badTime++;
            result.Events.Add(new LogEvent
            {
                Id = Get(r, cId).Trim(),
                WorkflowRunId = Get(r, cRun).Trim(),
                NodeKey = Get(r, cNode).Trim(),
                EventType = Get(r, cType).Trim(),
                PayloadJson = Get(r, cPayload),
                CreatedAtRaw = raw,
                CreatedAt = t,
                RowNumber = rowNo
            });
        }

        if (shortRows > 0) result.Warnings.Add($"{shortRows} dòng có ít cột hơn header (đã bù ô trống).");
        if (badTime > 0) result.Warnings.Add($"{badTime} dòng có create_at không parse được thời gian (sẽ sắp xếp theo id/thứ tự dòng).");
        return result;
    }

    static string Normalize(string h)
        => h.Trim().TrimStart('﻿').ToLowerInvariant().Replace(' ', '_').Replace('-', '_');

    static char DetectDelimiter(string path)
    {
        using var sr = new StreamReader(path, Encoding.UTF8, true);
        var buf = new char[8192];
        var n = sr.Read(buf, 0, buf.Length);
        int comma = 0, semi = 0, tab = 0;
        var inQ = false;
        for (var i = 0; i < n; i++)
        {
            var c = buf[i];
            if (c == '"') inQ = !inQ;
            else if (!inQ)
            {
                if (c == '\n') break;
                if (c == ',') comma++;
                else if (c == ';') semi++;
                else if (c == '\t') tab++;
            }
        }
        if (semi > comma && semi >= tab) return ';';
        if (tab > comma && tab > semi) return '\t';
        return ',';
    }

    public static DateTime? ParseTime(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        raw = raw.Trim();
        if (long.TryParse(raw, NumberStyles.None, CultureInfo.InvariantCulture, out var num) && raw.Length >= 9)
        {
            try
            {
                return raw.Length >= 12
                    ? DateTimeOffset.FromUnixTimeMilliseconds(num).UtcDateTime
                    : DateTimeOffset.FromUnixTimeSeconds(num).UtcDateTime;
            }
            catch { return null; }
        }
        if (DateTimeOffset.TryParse(raw, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out var dto))
            return dto.UtcDateTime;
        if (DateTimeOffset.TryParse(raw, new CultureInfo("vi-VN"),
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AllowWhiteSpaces, out dto))
            return dto.UtcDateTime;
        return null;
    }

    public static IEnumerable<string[]> ReadRows(TextReader reader, char delimiter)
    {
        var sb = new StringBuilder();
        var row = new List<string>();
        var inQuotes = false;
        var fieldQuoted = false;
        int c;
        while ((c = reader.Read()) != -1)
        {
            var ch = (char)c;
            var endRow = false;
            if (inQuotes)
            {
                if (ch == '"')
                {
                    if (reader.Peek() == '"') { reader.Read(); sb.Append('"'); }
                    else inQuotes = false;
                }
                else sb.Append(ch);
            }
            else if (ch == '"' && sb.Length == 0 && !fieldQuoted)
            {
                inQuotes = true;
                fieldQuoted = true;
            }
            else if (ch == delimiter)
            {
                row.Add(sb.ToString());
                sb.Clear();
                fieldQuoted = false;
            }
            else if (ch == '\r')
            {
                if (reader.Peek() == '\n') reader.Read();
                endRow = true;
            }
            else if (ch == '\n') endRow = true;
            else sb.Append(ch);

            if (endRow)
            {
                row.Add(sb.ToString());
                sb.Clear();
                fieldQuoted = false;
                if (!(row.Count == 1 && row[0].Length == 0)) yield return row.ToArray();
                row.Clear();
            }
        }
        if (sb.Length > 0 || row.Count > 0 || fieldQuoted)
        {
            row.Add(sb.ToString());
            if (!(row.Count == 1 && row[0].Length == 0)) yield return row.ToArray();
        }
    }
}
