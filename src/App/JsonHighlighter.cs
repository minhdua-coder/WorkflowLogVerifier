using System.Text;
using System.Windows.Documents;
using System.Windows.Media;

namespace WorkflowLogVerifier.App;

/// <summary>Tô màu cú pháp JSON (đã format) thành các Run trong một Paragraph.</summary>
public static class JsonHighlighter
{
    /// <summary>Quá ngưỡng này thì hiện chữ thường cho nhẹ (RichTextBox chậm khi có quá nhiều Run).</summary>
    public const int MaxColorizeChars = 200_000;

    enum Kind { Punct, Key, Str, Num, Lit, Plain }

    static SolidColorBrush B(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    static readonly SolidColorBrush KeyBrush = B("#0B5CAD");   // xanh dương
    static readonly SolidColorBrush StrBrush = B("#B3261E");   // đỏ gạch
    static readonly SolidColorBrush NumBrush = B("#0B7A4B");   // xanh lá
    static readonly SolidColorBrush LitBrush = B("#8A3FB5");   // tím (true/false/null)
    static readonly SolidColorBrush PunctBrush = B("#6B7280"); // xám
    static readonly SolidColorBrush PlainBrush = B("#1F2937");

    static SolidColorBrush BrushOf(Kind k) => k switch
    {
        Kind.Key => KeyBrush,
        Kind.Str => StrBrush,
        Kind.Num => NumBrush,
        Kind.Lit => LitBrush,
        Kind.Punct => PunctBrush,
        _ => PlainBrush
    };

    public static bool LooksLikeJson(string s)
    {
        foreach (var c in s)
        {
            if (char.IsWhiteSpace(c)) continue;
            return c == '{' || c == '[';
        }
        return false;
    }

    public static void Append(Paragraph p, string s)
    {
        if (s.Length == 0) return;
        if (s.Length > MaxColorizeChars || !LooksLikeJson(s))
        {
            p.Inlines.Add(new Run(s) { Foreground = PlainBrush });
            return;
        }

        var sb = new StringBuilder();
        var cur = Kind.Punct;
        void Flush()
        {
            if (sb.Length == 0) return;
            p.Inlines.Add(new Run(sb.ToString()) { Foreground = BrushOf(cur) });
            sb.Clear();
        }
        void Emit(Kind k, string text)
        {
            if (k != cur) { Flush(); cur = k; }
            sb.Append(text);
        }

        int i = 0, n = s.Length;
        while (i < n)
        {
            var c = s[i];
            if (c == '"')
            {
                var j = i + 1;
                while (j < n)
                {
                    if (s[j] == '\\') { j += 2; continue; }
                    if (s[j] == '"') { j++; break; }
                    j++;
                }
                if (j > n) j = n;
                var k = j;
                while (k < n && (s[k] == ' ' || s[k] == '\t')) k++;
                Emit(k < n && s[k] == ':' ? Kind.Key : Kind.Str, s.Substring(i, j - i));
                i = j;
            }
            else if (c == '-' || char.IsDigit(c))
            {
                var j = i + 1;
                while (j < n && (char.IsDigit(s[j]) || s[j] == '.' || s[j] == 'e' || s[j] == 'E' || s[j] == '+' || s[j] == '-')) j++;
                Emit(Kind.Num, s.Substring(i, j - i));
                i = j;
            }
            else if (char.IsLetter(c))
            {
                var j = i + 1;
                while (j < n && char.IsLetter(s[j])) j++;
                var w = s.Substring(i, j - i);
                Emit(w is "true" or "false" or "null" ? Kind.Lit : Kind.Plain, w);
                i = j;
            }
            else
            {
                // dấu câu và khoảng trắng: gom chung một Run xám
                var j = i;
                while (j < n && s[j] != '"' && s[j] != '-' && !char.IsLetterOrDigit(s[j])) j++;
                if (j == i) j = i + 1;
                Emit(Kind.Punct, s.Substring(i, j - i));
                i = j;
            }
        }
        Flush();
    }
}
