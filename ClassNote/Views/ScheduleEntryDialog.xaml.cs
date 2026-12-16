using System.Windows;
using System.Windows.Controls;
using ClassNote.Models;

namespace ClassNote.Views;

/// <summary>
/// 单条课表条目的添加/编辑对话框：**星期 + 开始时间 + 结束时间**（外加是否启用）。
///
/// v1.2 起不再让用户填科目：课表的作用只是"到点自动录这一段时间"，
/// 具体是哪一科由 LLM 在录音结束后判别（见 <c>SubjectCatalog</c>）。
///
/// 时间一律**下拉选择**，且**小时与分钟分开选**：
/// · 触摸一体机上用软键盘敲 "08:00" 很痛苦，下拉点几下就好；
/// · 手输会产生 `8:5`、`8.00`、`0800` 这类脏数据，还要靠解析与报错兜着；
/// · 小时/分钟分开后，每个下拉只有 24 / 60 项——比"一整个时间列表（1440 项）"好翻得多。
/// v1.2.1 起分钟按**每分钟一档**（00–59），不再限制 5 分钟倍数。
/// 保存时只校验时间先后与同一星期内不重叠。
/// </summary>
public partial class ScheduleEntryDialog : Window
{
    /// <summary>分钟下拉的步进（分钟）：v1.2.1 起每 1 分钟一项（00–59）。</summary>
    private const int MinuteStep = 1;

    /// <summary>默认新条目时长（分钟），保持既有"一节 45 分钟"的习惯。</summary>
    private const int DefaultDurationMinutes = 45;

    private readonly ScheduleEntry? _editing;
    private readonly List<ScheduleEntry> _existing;
    private readonly string[] _weekdays;

    /// <summary>分钟候选（每 1 分钟一档即 00–59；历史值不在档位上时会被补进来，见 <see cref="EnsureOption"/>）。</summary>
    private readonly List<int> _minuteOptions;

    /// <summary>小时候选：开始 00–23；结束 00–24（24 = 24:00 下课）。</summary>
    private readonly List<int> _startHourOptions;
    private readonly List<int> _endHourOptions;

    /// <summary>同步下拉选中项/分钟可用性时抑制回调，避免互相触发。</summary>
    private bool _syncing;

    /// <summary>保存成功后的条目（新增或更新后的副本）；取消或删除时为 null。</summary>
    public ScheduleEntry? Result { get; private set; }

    public bool Deleted { get; private set; }

    public ScheduleEntryDialog(ScheduleEntry? editing, int initialWeekday, int initialStartMin,
        IReadOnlyList<ScheduleEntry> existing)
    {
        InitializeComponent();
        _editing = editing;
        _existing = existing.ToList();
        _weekdays = ScheduleEntry.Weekdays;

        _minuteOptions = BuildMinuteOptions();
        _startHourOptions = Enumerable.Range(0, 24).ToList();    // 00–23
        _endHourOptions = Enumerable.Range(0, 25).ToList();      // 00–24（24:00 下课）

        WeekdayBox.ItemsSource = _weekdays;

        int start, end;
        if (_editing != null)
        {
            HeaderTitle.Text = "编辑时间段";
            DeleteButton.Visibility = Visibility.Visible;
            WeekdayBox.SelectedIndex = Math.Clamp(_editing.WeekdayIndex, 0, 6);
            start = Math.Clamp(_editing.StartMin, 0, 1439);
            end = Math.Clamp(_editing.EndMin, 0, 1440);
            EnabledBox.IsChecked = _editing.Enabled;
        }
        else
        {
            WeekdayBox.SelectedIndex = Math.Clamp(initialWeekday, 0, 6);
            start = RoundUpToStep(Math.Clamp(initialStartMin, 0, 1439));
            end = Math.Min(1440, start + DefaultDurationMinutes);
        }

        // 老数据可能不在网格上（旧版本是手输的）：把原值补进分钟候选，绝不悄悄改动已存时间
        // （v1.2.1 起分钟每分钟一项，这段在常规数据上已是空操作，留下作防御）
        EnsureOption(_minuteOptions, start % 60);
        EnsureOption(_minuteOptions, end % 60);

        ApplyHourOptions();
        ApplyMinuteOptions();
        SetTimes(start, end);
        HookSelectionChanged();
        UpdateDurationHint();
    }

    // ── 候选 ─────────────────────────────────────────────

    private static List<int> BuildMinuteOptions()
    {
        var list = new List<int>();
        for (int m = 0; m < 60; m += MinuteStep)
            list.Add(m);
        return list;
    }

    /// <summary>把不在网格上的历史值补进候选（保持升序）。</summary>
    private static void EnsureOption(List<int> options, int value)
    {
        if (value < 0 || value > 59 || options.Contains(value))
            return;
        options.Add(value);
        options.Sort();
    }

    private void ApplyHourOptions()
    {
        StartHourBox.ItemsSource = _startHourOptions.Select(h => h.ToString("00")).ToList();
        EndHourBox.ItemsSource = _endHourOptions.Select(h => h.ToString("00")).ToList();
    }

    private void ApplyMinuteOptions()
    {
        StartMinuteBox.ItemsSource = _minuteOptions.Select(m => m.ToString("00")).ToList();
        EndMinuteBox.ItemsSource = _minuteOptions.Select(m => m.ToString("00")).ToList();
    }

    /// <summary>把任意分钟数向上取整到分钟网格（MinuteStep 现在为 1，等价于按原值）。</summary>
    private static int RoundUpToStep(int minutes)
    {
        minutes = Math.Clamp(minutes, 0, 1439);
        return Math.Min(1440 - MinuteStep, (minutes + MinuteStep - 1) / MinuteStep * MinuteStep);
    }

    // ── 选择与联动 ───────────────────────────────────────

    private void HookSelectionChanged()
    {
        StartHourBox.SelectionChanged += (_, _) => OnTimeSelectionChanged();
        StartMinuteBox.SelectionChanged += (_, _) => OnTimeSelectionChanged();
        EndHourBox.SelectionChanged += (_, _) => OnTimeSelectionChanged();
        EndMinuteBox.SelectionChanged += (_, _) => OnTimeSelectionChanged();
    }

    private void OnTimeSelectionChanged()
    {
        if (_syncing)
            return;

        // 结束时间选到 24 点：分钟只能是 00（"24:05" 不是合法时刻）
        bool endAtMidnight = SelectedOption(EndHourBox, _endHourOptions) == 24;
        if (endAtMidnight)
        {
            _syncing = true;
            try
            {
                EndMinuteBox.SelectedIndex = _minuteOptions.IndexOf(0);
            }
            finally
            {
                _syncing = false;
            }
        }
        EndMinuteBox.IsEnabled = !endAtMidnight;

        UpdateDurationHint();
    }

    /// <summary>一次性设置开始/结束（初始化与"24 点时锁分钟"共用）。</summary>
    private void SetTimes(int startMinutes, int endMinutes)
    {
        _syncing = true;
        try
        {
            SelectMinutes(StartHourBox, _startHourOptions, startMinutes / 60);
            SelectMinutes(StartMinuteBox, _minuteOptions, startMinutes % 60);
            SelectMinutes(EndHourBox, _endHourOptions, endMinutes / 60);
            SelectMinutes(EndMinuteBox, _minuteOptions, endMinutes % 60);
            bool endAtMidnight = endMinutes >= 1440;
            if (endAtMidnight)
                SelectMinutes(EndMinuteBox, _minuteOptions, 0);
            EndMinuteBox.IsEnabled = !endAtMidnight;
        }
        finally
        {
            _syncing = false;
        }
    }

    private static void SelectMinutes(ComboBox combo, List<int> options, int value)
    {
        int index = options.IndexOf(value);
        combo.SelectedIndex = index >= 0 ? index : 0;
    }

    /// <summary>
    /// 当前下拉选中项对应的数值（小时或分钟，两个候选表用的都是 <see cref="List{Int32}"/>；
    /// 未选中返回 -1）。小时与分钟的读法本来就一样，不必写两份。
    /// </summary>
    private static int SelectedOption(ComboBox combo, List<int> options)
    {
        int index = combo.SelectedIndex;
        return index >= 0 && index < options.Count ? options[index] : -1;
    }

    /// <summary>当前选择折算成"当日第几分钟"；任一未选返回 -1。</summary>
    private (int Start, int End) SelectedTimes()
    {
        int sh = SelectedOption(StartHourBox, _startHourOptions);
        int sm = SelectedOption(StartMinuteBox, _minuteOptions);
        int eh = SelectedOption(EndHourBox, _endHourOptions);
        int em = SelectedOption(EndMinuteBox, _minuteOptions);
        if (sh < 0 || sm < 0 || eh < 0 || em < 0)
            return (-1, -1);
        return (sh * 60 + sm, eh * 60 + em);
    }

    private void UpdateDurationHint()
    {
        var (s, e) = SelectedTimes();
        DurationHint.Text = s >= 0 && e > s
            ? $"本节时长 {e - s} 分钟（{ScheduleEntry.FormatClock(s)} – {ScheduleEntry.FormatClock(e)}）"
            : "结束时间必须晚于开始时间（请在下拉里重新选择）。";
    }

    private void ShowError(string message)
    {
        ErrorText.Text = message;
        ErrorText.Visibility = Visibility.Visible;
    }

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        if (WeekdayBox.SelectedIndex < 0)
        {
            ShowError("请选择星期。");
            return;
        }
        var weekday = WeekdayBox.SelectedIndex;
        var (start, end) = SelectedTimes();
        if (start < 0 || end < 0)
        {
            ShowError("请选择开始时间与结束时间。");
            return;
        }
        if (end <= start)
        {
            ShowError("时间无效：结束时间必须晚于开始时间。");
            return;
        }

        // 重叠校验：同一星期内不允许与其它条目时间重叠（跨零点条目也参与判断）
        foreach (var other in _existing)
        {
            if (_editing != null && other.Id == _editing.Id)
                continue;
            if (other.WeekdayIndex != weekday)
                continue;
            if (start < other.EndMin && other.StartMin < end)
            {
                ShowError($"与已有的「{other.TimeRange}」时间重叠（{other.WeekdayName}）。");
                return;
            }
        }

        Result = new ScheduleEntry
        {
            Id = _editing?.Id ?? Guid.NewGuid(),
            WeekdayIndex = weekday,
            StartMin = start,
            EndMin = end,
            Enabled = EnabledBox.IsChecked != false,
        };
        DialogResult = true;
    }

    private void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        Deleted = true;
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
