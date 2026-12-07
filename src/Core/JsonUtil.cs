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

    /// <summary>Rút gọn JSON (bỏ khoảng trắng). Không phải JSON hợp lệ thì trả về nguyên văn (đã trim).</summary>
    public static string CompactJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return JsonSerializer.Serialize(doc.RootElement, CompactOptions);
        }
        catch { return raw.Trim(); }
    }

    public static string PrettyJson(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        try
        {
            using var doc = JsonDocument.Parse(raw);
            return JsonSerializer.Serialize(doc.RootElement, PrettyOptions);
        }
        catch { return raw; }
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
