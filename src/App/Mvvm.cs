using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using WorkflowLogVerifier.Core.Models;

namespace WorkflowLogVerifier.App;

public sealed class RelayCommand : ICommand
{
    readonly Action<object?> _exec;
    readonly Func<object?, bool>? _can;

    public RelayCommand(Action<object?> exec, Func<object?, bool>? can = null)
    {
        _exec = exec;
        _can = can;
    }

    public RelayCommand(Action exec, Func<bool>? can = null)
        : this(_ => exec(), can == null ? null : _ => can()) { }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? p) => _can?.Invoke(p) ?? true;
    public void Execute(object? p) => _exec(p);
}

/// <summary>Lệnh bất đồng bộ: không cho chạy lồng nhau, lỗi không bắt được sẽ hiện hộp thoại.</summary>
public sealed class AsyncCommand : ICommand
{
    readonly Func<object?, Task> _exec;
    readonly Func<object?, bool>? _can;
    bool _running;

    public AsyncCommand(Func<Task> exec, Func<bool>? can = null)
    {
        _exec = _ => exec();
        _can = can == null ? null : _ => can();
    }

    public AsyncCommand(Func<object?, Task> exec, Func<object?, bool>? can = null)
    {
        _exec = exec;
        _can = can;
    }

    public event EventHandler? CanExecuteChanged
    {
        add => CommandManager.RequerySuggested += value;
        remove => CommandManager.RequerySuggested -= value;
    }

    public bool CanExecute(object? p) => !_running && (_can?.Invoke(p) ?? true);

    public async void Execute(object? p)
    {
        if (_running) return;
        _running = true;
        CommandManager.InvalidateRequerySuggested();
        try { await _exec(p); }
        catch (Exception ex)
        {
            MessageBox.Show(ex.Message, "Lỗi", MessageBoxButton.OK, MessageBoxImage.Error);
        }
        finally
        {
            _running = false;
            CommandManager.InvalidateRequerySuggested();
        }
    }
}

public sealed class StatusBrushConverter : IValueConverter
{
    static SolidColorBrush B(string hex)
    {
        var b = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        b.Freeze();
        return b;
    }

    static readonly Brush Green = B("#2E8B57"), Amber = B("#D98E04"), Red = B("#C62828"),
                          Orange = B("#E65100"), Gray = B("#8A8F98");

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => (value?.ToString() ?? "") switch
        {
            "Pass" or "Verified" => Green,
            "Warning" or "Warn" or "minor" or "OtherRun" => Amber,
            "Fail" or "critical" or "QuoteMismatch" or "NotFound" => Red,
            "major" => Orange,
            _ => Gray
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class VerdictLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is Verdict v
            ? v switch
            {
                Verdict.Pass => "ĐẠT",
                Verdict.Warning => "CẢNH BÁO",
                Verdict.Fail => "LỖI",
                Verdict.Inconclusive => "CHƯA KẾT LUẬN",
                Verdict.NoData => "KHÔNG CÓ LOG",
                Verdict.Skipped => "BỎ QUA",
                _ => v.ToString()
            }
            : "Chưa phân tích";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

public sealed class CheckStatusLabelConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is CheckStatus s
            ? s switch { CheckStatus.Pass => "✔ đạt", CheckStatus.Fail => "✘ lỗi", CheckStatus.Warn => "⚠ cảnh báo", _ => "? chưa rõ" }
            : "";

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}

/// <summary>Hiện khi giá trị khác null/rỗng; ConverterParameter="invert" để đảo ngược.</summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var has = value switch
        {
            null => false,
            string s => s.Length > 0,
            int i => i != 0,
            System.Collections.ICollection c => c.Count > 0,
            _ => true
        };
        if (parameter as string == "invert") has = !has;
        return has ? Visibility.Visible : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
