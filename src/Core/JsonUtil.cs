using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace WorkflowLogVerifier.Core;

public static class JsonUtil
{
    public static readonly JsonSerializerOptions CompactOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    public static readonly JsonSerializerOptions PrettyOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true
    };

    public static readonly JsonSerializerOptions StoreOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Converters = { new JsonStringEnumConverter() }
    };

    /// <summary>
    /// Parse JSON nhưng CHỊU ĐƯỢC khoá trùng trong cùng một object (JsonNode.Parse ném ArgumentException "An item with the same key
    /// has already been added"). Khoá trùng: lấy giá trị xuất hiện SAU CÙNG. Lỗi cú pháp vẫn ném JsonException.
    /// </summary>
    public static JsonNode? ParseLenient(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return FromElement(doc.RootElement);
    }

    static JsonNode? FromElement(JsonElement e)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                var o = new JsonObject();
                foreach (var p in e.EnumerateObject()) o[p.Name] = FromElement(p.Value);   // indexer: ghi đè, không ném khi trùng
                return o;
            case JsonValueKind.Array:
                var a = new JsonArray();
                foreach (var x in e.EnumerateArray()) a.Add(FromElement(x));
                return a;
            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return null;
            default:
                return JsonValue.Create(e.Clone());
        }
    }

    /// <summary>
    /// Rút gọn JSON (bỏ khoảng trắng) và "giải mã sâu": chuỗi chứa JSON lồng nhau được mở ra thành đối tượng,
    /// chuỗi chứa \uXXXX (vd " = ") được đổi thành ký tự thật. Không phải JSON hợp lệ thì giải \uXXXX rồi trả về (đã trim).
    /// </summary>
    public static string CompactJson(string raw) => Render(raw, CompactOptions, pretty: false, deep: true);

    /// <summary>Như <see cref="CompactJson"/> nhưng có thụt lề, dùng để hiển thị cho người đọc.</summary>
    public static string PrettyJson(string raw) => Render(raw, PrettyOptions, pretty: true, deep: true);

    /// <summary>Rút gọn JSON nhưng KHÔNG giải mã sâu (giữ đúng cấu trúc chuỗi lồng nhau như trong CSV).</summary>
    public static string CompactJsonRaw(string raw) => Render(raw, CompactOptions, pretty: false, deep: false);

    static string Render(string raw, JsonSerializerOptions opt, bool pretty, bool deep)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        try
        {
            if (!deep)
            {
                using var doc = JsonDocument.Parse(raw);
                return JsonSerializer.Serialize(doc.RootElement, opt);
            }
            var node = Unwrap(ParseLenient(raw), 0);
            return node is null ? "null" : node.ToJsonString(opt);
        }
        catch
        {
            var s = deep ? DecodeEscapes(raw) : raw;
            return pretty ? s : s.Trim();
        }
    }

    const int MaxNestDepth = 8;
    static readonly System.Text.RegularExpressions.Regex UEsc =
        new(@"\\u([0-9a-fA-F]{4})", System.Text.RegularExpressions.RegexOptions.Compiled);

    /// <summary>Đổi các chuỗi \uXXXX còn nguyên dạng chữ (do log bị escape 2 lần) thành ký tự thật.</summary>
    public static string DecodeEscapes(string s)
        => s.Contains("\\u", StringComparison.Ordinal)
            ? UEsc.Replace(s, m => ((char)Convert.ToInt32(m.Groups[1].Value, 16)).ToString())
            : s;

    static JsonNode? Unwrap(JsonNode? n, int depth)
    {
        switch (n)
        {
            case null: return null;
            case JsonObject o:
                var no = new JsonObject();
                foreach (var kv in o) no[kv.Key] = Unwrap(kv.Value, depth);
                return no;
            case JsonArray a:
                var na = new JsonArray();
                foreach (var x in a) na.Add(Unwrap(x, depth));
                return na;
            case JsonValue v when v.TryGetValue<string>(out var s):
                return UnwrapString(s, depth);
            default:
                return n.DeepClone();
        }
    }

    static JsonNode? UnwrapString(string s, int depth)
    {
        var t = s.Trim();
        if (depth < MaxNestDepth && LooksLikeJson(t))
        {
            // 1) thử nguyên dạng (trường hợp JSON lồng hợp lệ: " nằm trong chuỗi con)
            var parsed = TryParse(t);
            // 2) " nằm ngoài chuỗi (log bị escape 2 lần) → giải mã rồi parse lại
            if (parsed is null && t.Contains("\\u", StringComparison.Ordinal))
            {
                var dec = DecodeEscapes(t);
                if (LooksLikeJson(dec.Trim())) parsed = TryParse(dec.Trim());
            }
            if (parsed is not null) return Unwrap(parsed, depth + 1);
        }
        return JsonValue.Create(DecodeEscapes(s));
    }

    static bool LooksLikeJson(string t)
        => t.Length >= 2 && ((t[0] == '{' && t[^1] == '}') || (t[0] == '[' && t[^1] == ']'));

    static JsonNode? TryParse(string t)
    {
        try { return ParseLenient(t); } catch { return null; }
    }

    public static string Truncate(string s, int max, string? hint = null)
    {
        if (s.Length <= max) return s;
        var more = s.Length - max;
        return s.Substring(0, max) + $"…[cắt bớt {more} ký tự{(hint == null ? "" : "; " + hint)}]";
    }

    // ---- tiện ích đọc tham số tool ----
    public static string? Str(this JsonObject o, string name)
    {
        if (!o.TryGetPropertyValue(name, out var n) || n is null) return null;
        var s = n.ToString().Trim();
        return s.Length == 0 ? null : s;
    }

    public static int Int(this JsonObject o, string name, int def)
    {
        if (!o.TryGetPropertyValue(name, out var n) || n is null) return def;
        if (n is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<long>(out var l)) return (int)l;
            if (v.TryGetValue<double>(out var d)) return (int)d;
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) return p;
        }
        return def;
    }

    public static List<string> StrList(this JsonObject o, string name)
    {
        var list = new List<string>();
        if (o.TryGetPropertyValue(name, out var n) && n is JsonArray arr)
            foreach (var x in arr)
            {
                var s = x?.ToString().Trim();
                if (!string.IsNullOrEmpty(s)) list.Add(s);
            }
        else if (n is JsonValue sv)
        {
            var s = sv.ToString().Trim();
            if (s.Length > 0) list.Add(s);
        }
        return list;
    }
}
