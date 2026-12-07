using System.Collections.ObjectModel;
using System.Windows.Input;
using WorkflowLogVerifier.Core;

namespace WorkflowLogVerifier.App;

/// <summary>Một lựa chọn trong bộ lọc chọn nhiều (vd một node_key hoặc một event_type).</summary>
public sealed class FilterOption : ObservableObject
{
    readonly MultiFilter _owner;
    bool _checked;

    public FilterOption(MultiFilter owner, string name, int count)
    {
        _owner = owner;
        Name = name;
        Count = count;
    }

    public string Name { get; }
    public int Count { get; }
    public string Display => Count > 0 ? $"{Name}  ({Count:N0})" : Name;

    public bool IsChecked
    {
        get => _checked;
        set { if (Set(ref _checked, value)) _owner.OptionToggled(); }
    }

    internal void SetSilently(bool v)
    {
        if (_checked == v) return;
        _checked = v;
        Raise(nameof(IsChecked));
    }
}

/// <summary>
/// Bộ lọc chọn nhiều. Không tick mục nào (hoặc tick hết) = không lọc, tức hiện tất cả.
/// </summary>
public sealed class MultiFilter : ObservableObject
{
    public const string AllText = "(tất cả)";

    readonly Func<string, string, bool> _equals;
    bool _silent;

    public MultiFilter(Func<string, string, bool>? equals = null)
    {
        _equals = equals ?? ((a, b) => string.Equals(a, b, StringComparison.OrdinalIgnoreCase));
        SelectAllCommand = new RelayCommand(() => SetAll(true));
        ClearCommand = new RelayCommand(() => SetAll(false));
    }

    public ObservableCollection<FilterOption> Options { get; } = new();
    public ICommand SelectAllCommand { get; }
    public ICommand ClearCommand { get; }

    /// <summary>Phát ra khi người dùng đổi lựa chọn.</summary>
    public event Action? Changed;

    public IReadOnlyList<string> Selected => Options.Where(o => o.IsChecked).Select(o => o.Name).ToList();

    /// <summary>True nếu đang thực sự lọc (có tick một phần các mục).</summary>
    public bool IsActive
    {
        get
        {
            var n = Options.Count(o => o.IsChecked);
            return n > 0 && n < Options.Count;
        }
    }

    public string Summary
    {
        get
        {
            if (!IsActive) return AllText;
            var sel = Selected;
            if (sel.Count == 1) return sel[0];
            var joined = string.Join(", ", sel);
            return joined.Length <= 34 ? joined : $"{sel.Count} mục đã chọn";
        }
    }

    public string ToolTip => IsActive ? string.Join("\n", Selected) : "Chưa lọc — hiện tất cả";

    public bool Matches(string value)
    {
        if (!IsActive) return true;
        foreach (var o in Options)
            if (o.IsChecked && _equals(o.Name, value)) return true;
        return false;
    }

    /// <summary>Nạp lại danh sách lựa chọn (bỏ hết tick). Không phát Changed.</summary>
    public void Reset(IEnumerable<(string name, int count)> items)
    {
        _silent = true;
        try
        {
            Options.Clear();
            foreach (var (name, count) in items) Options.Add(new FilterOption(this, name, count));
        }
        finally { _silent = false; }
        RaiseSummary();
    }

    void SetAll(bool value)
    {
        _silent = true;
        try { foreach (var o in Options) o.SetSilently(value); }
        finally { _silent = false; }
        RaiseSummary();
        Changed?.Invoke();
    }

    internal void OptionToggled()
    {
        if (_silent) return;
        RaiseSummary();
        Changed?.Invoke();
    }

    void RaiseSummary()
    {
        Raise(nameof(Summary));
        Raise(nameof(ToolTip));
        Raise(nameof(IsActive));
    }
}
