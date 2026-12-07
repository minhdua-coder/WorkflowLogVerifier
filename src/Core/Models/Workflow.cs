using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Text.Json.Serialization;

namespace WorkflowLogVerifier.Core.Models;

/// <summary>Mô tả một node của workflow do người dùng nhập.</summary>
public sealed class NodeSpec : ObservableObject
{
    string _key = "", _name = "", _description = "", _inputs = "", _outputs = "", _eventTypes = "", _criteria = "";
    int _order;

    /// <summary>Phải trùng với giá trị cột node_key trong log.</summary>
    public string Key { get => _key; set { if (Set(ref _key, value)) Raise(nameof(Display)); } }
    public string Name { get => _name; set { if (Set(ref _name, value)) Raise(nameof(Display)); } }
    /// <summary>Ý nghĩa / nhiệm vụ của node.</summary>
    public string Description { get => _description; set => Set(ref _description, value); }
    /// <summary>Input kỳ vọng của node.</summary>
    public string Inputs { get => _inputs; set => Set(ref _inputs, value); }
    /// <summary>Output kỳ vọng của node.</summary>
    public string Outputs { get => _outputs; set => Set(ref _outputs, value); }
    /// <summary>Các event_type kỳ vọng (tuỳ chọn, ví dụ: node_started, llm_call, node_completed).</summary>
    public string EventTypes { get => _eventTypes; set => Set(ref _eventTypes, value); }
    /// <summary>Tiêu chí đạt / lưu ý thêm (tuỳ chọn).</summary>
    public string Criteria { get => _criteria; set => Set(ref _criteria, value); }

    [JsonIgnore] public int Order { get => _order; set => Set(ref _order, value); }
    [JsonIgnore] public string Display => string.IsNullOrWhiteSpace(Name) ? Key : $"{Key} — {Name}";
}

public sealed class WorkflowDefinition : ObservableObject
{
    string _name = "Workflow";
    string _description = "";
    ObservableCollection<NodeSpec> _nodes = new();

    public WorkflowDefinition() => Hook(_nodes);

    public string Name { get => _name; set => Set(ref _name, value); }
    /// <summary>Mô tả tổng thể: mục tiêu workflow, input đầu vào, output cuối cùng, quy tắc chung…</summary>
    public string Description { get => _description; set => Set(ref _description, value); }

    public ObservableCollection<NodeSpec> Nodes
    {
        get => _nodes;
        set
        {
            _nodes.CollectionChanged -= OnNodesChanged;
            _nodes = value ?? new ObservableCollection<NodeSpec>();
            Hook(_nodes);
            Raise();
        }
    }

    void Hook(ObservableCollection<NodeSpec> c)
    {
        c.CollectionChanged += OnNodesChanged;
        Renumber();
    }

    void OnNodesChanged(object? s, NotifyCollectionChangedEventArgs e) => Renumber();

    public void Renumber()
    {
        for (var i = 0; i < _nodes.Count; i++) _nodes[i].Order = i + 1;
    }

    public NodeSpec? Find(string? key)
        => string.IsNullOrWhiteSpace(key) ? null
           : _nodes.FirstOrDefault(n => string.Equals(n.Key.Trim(), key.Trim(), StringComparison.OrdinalIgnoreCase));
}
