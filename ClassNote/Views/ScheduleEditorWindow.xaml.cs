using System.Windows;
using ClassNote.Models;
using ClassNote.Services;

namespace ClassNote.Views;

/// <summary>
/// 「课程安排」编辑窗口 —— 每周课表唯一的编辑入口。
/// 以列表形式维护**时间段**（星期 → 时间排序），添加/修改经 ScheduleEntryDialog 单条编辑，
/// 支持就地停用/启用与删除；点「保存课表」才整体写回 SQLite（取消则全部丢弃）。
///
/// v1.2 起条目里没有科目：用户只录时间段，科目由 LLM 在录音结束后判别。
/// </summary>
public partial class ScheduleEditorWindow : Window
{
    private readonly List<ScheduleEntry> _entries;

    /// <summary>行视图模型：把条目渲染成列表行。</summary>
    private sealed class Row
    {
        public required ScheduleEntry Entry { get; init; }
        public string WeekdayShort => ScheduleEntry.Weekdays[Entry.WeekdayIndex];
        public string TimeRangeText => Entry.TimeRange;
        public string DurationText => $"时长 {Entry.EndMin - Entry.StartMin} 分钟";
        public string ToggleLabel => Entry.Enabled ? "停用" : "启用";
        public bool DisabledBadgeVisible => !Entry.Enabled;
    }

    public ScheduleEditorWindow(IEnumerable<ScheduleEntry> entries)
    {
        InitializeComponent();
        _entries = entries.ToList();
        RefreshRows();
    }

    private void RefreshRows()
    {
        var rows = _entries
            .OrderBy(e => e.WeekdayIndex)
            .ThenBy(e => e.StartMin)
            .Select(e => new Row { Entry = e })
            .ToList();
        EntryList.ItemsSource = rows;
        EmptyHint.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        HelpBanner.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        CountText.Text = rows.Count == 0
            ? ""
            : $"共 {rows.Count} 个时间段 · 启用 {rows.Count(e => e.Entry.Enabled)} 个";
    }

    private Row? RowOf(object sender)
        => sender is FrameworkElement fe && fe.DataContext is Row row ? row : null;

    private void AddButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new ScheduleEntryDialog(null, 0, 8 * 60, _entries)
        {
            Owner = this,
        };
        if (dialog.ShowDialog() != true)
            return;
        if (dialog.Result is { } result)
        {
            _entries.Add(result);
            RefreshRows();
        }
    }

    private void EditButton_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row)
            return;
        var entry = row.Entry;
        var dialog = new ScheduleEntryDialog(entry, entry.WeekdayIndex, entry.StartMin, _entries)
        {
            Owner = this,
        };
        if (dialog.ShowDialog() != true)
            return;
        if (dialog.Deleted)
        {
            _entries.RemoveAll(x => x.Id == entry.Id);
        }
        else if (dialog.Result is { } result)
        {
            result.Id = entry.Id; // 保持 Id：调度器"当天已触发"记忆不错乱
            _entries.RemoveAll(x => x.Id == entry.Id);
            _entries.Add(result);
        }
        RefreshRows();
    }

    private void ToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is { } row)
        {
            row.Entry.Enabled = !row.Entry.Enabled;
            RefreshRows();
        }
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (RowOf(sender) is not { } row)
            return;
        var confirm = MessageBox.Show(
            $"删除「{row.Entry.Describe()}」这个时间段？",
            "删除时间段",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK)
            return;
        _entries.Remove(row.Entry);
        RefreshRows();
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        // 保存前二次校验：同一星期内不允许时间重叠（对话框已拦截，此处防御）
        foreach (var entry in _entries)
        {
            var clash = _entries.FirstOrDefault(x =>
                x.Id != entry.Id &&
                x.WeekdayIndex == entry.WeekdayIndex &&
                entry.StartMin < x.EndMin && x.StartMin < entry.EndMin);
            if (clash != null)
            {
                MessageBox.Show(
                    $"「{entry.Describe()}」与「{clash.Describe()}」时间重叠，" +
                    $"无法保存。请先调整时间。",
                    "课表无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        try
        {
            LocalRepository.Instance.ReplaceScheduleEntries(_entries);
        }
        catch (Exception ex)
        {
            MessageBox.Show($"保存课表失败：{ex.Message}", "保存失败",
                MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        DialogResult = true;
    }
}
