using System;
using System.Windows;
using System.Windows.Controls;
using ClassNote.Models;
using ClassNote.Views;
using Xunit;

namespace ClassNote.Tests.Views;

/// <summary>
/// v1.2.1 的三个界面契约（都在真实 WPF 控件上验证，不打桩）：
///   1. 「设置」里能设定时记录：总开关 + 「编辑时间段（课程安排）…」入口（之前只有一段说明文字）；
///   2. API Key 输入框**不回显**已保存的 Key（打开设置时是空的），留空不改、重新填写覆盖；
///      明文 http 只给非阻塞提示（<see cref="SettingsWindow"/> 的 BaseUrlHttpWarning）；
///   3. 时间段对话框的分钟下拉是**每 1 分钟一档**（60 项），不是 5 分钟一档。
/// </summary>
[Collection(nameof(WpfUiCollection))]
public class SettingsAndScheduleDialogTests
{
    [Fact]
    public void SettingsWindow_HasScheduleControls_InRecordingTab()
    {
        WpfUi.Run(() =>
        {
            var w = new SettingsWindow();
            var toggle = w.FindName("ScheduleEnabledCheck") as CheckBox;
            var edit = w.FindName("OpenScheduleEditorButton") as Button;
            var state = w.FindName("ScheduleStateHint") as TextBlock;

            Assert.NotNull(toggle);
            Assert.NotNull(edit);
            Assert.NotNull(state);
            Assert.False(string.IsNullOrWhiteSpace(state!.Text));
            // 勾选态必须来自已保存的设置（打开设置时与主界面「定时记录」页一致）
            Assert.Equal(ClassNote.Services.AppSettings.Instance.Snapshot().ScheduleEnabled,
                toggle!.IsChecked == true);
        });
    }

    [Fact]
    public void SettingsWindow_ApiKeyBox_NeverPrefillsSavedKey()
    {
        WpfUi.Run(() =>
        {
            var w = new SettingsWindow();
            var box = w.FindName("ApiKeyBox") as PasswordBox;
            var state = w.FindName("ApiKeyStateText") as TextBlock;

            Assert.NotNull(box);
            Assert.Equal("", box!.Password);                 // 不回显已保存的 Key
            Assert.NotNull(state);
            Assert.False(string.IsNullOrWhiteSpace(state!.Text));   // 有状态说明文字

            // 旧的「显示」明文控件已移除（现在没有可显示的 Key）
            Assert.Null(w.FindName("ShowKeyCheck"));
            Assert.Null(w.FindName("ApiKeyPlain"));

            // 输入新 Key → 状态提示变为"将覆盖"
            box.Password = "sk-new-key";
            Assert.Contains("覆盖", state.Text);
            box.Password = "";
            Assert.DoesNotContain("覆盖原来保存", state.Text);
        });
    }

    [Fact]
    public void SettingsWindow_PlainHttp_ShowsNonBlockingWarning()
    {
        WpfUi.Run(() =>
        {
            var w = new SettingsWindow();
            var url = w.FindName("BaseUrlBox") as TextBox;
            var warning = w.FindName("BaseUrlHttpWarning") as TextBlock;
            Assert.NotNull(url);
            Assert.NotNull(warning);

            url!.Text = "http://192.168.1.10:8000/v1";   // 内网明文 http → 放行但提示
            Assert.Equal(Visibility.Visible, warning!.Visibility);

            url.Text = "https://api.deepseek.com";        // https → 不提示
            Assert.Equal(Visibility.Collapsed, warning.Visibility);

            url.Text = "http://127.0.0.1:11434";          // 本机回环 → 不提示
            Assert.Equal(Visibility.Collapsed, warning.Visibility);
        });
    }

    [Fact]
    public void ScheduleEntryDialog_MinuteOptions_AreEveryMinute()
    {
        WpfUi.Run(() =>
        {
            var dlg = new ScheduleEntryDialog(null, 0, 8 * 60, Array.Empty<ScheduleEntry>());
            var startHour = dlg.FindName("StartHourBox") as ComboBox;
            var startMinute = dlg.FindName("StartMinuteBox") as ComboBox;
            var endHour = dlg.FindName("EndHourBox") as ComboBox;
            var endMinute = dlg.FindName("EndMinuteBox") as ComboBox;
            var hint = dlg.FindName("DurationHint") as TextBlock;

            Assert.Equal(24, startHour!.Items.Count);       // 00–23
            Assert.Equal(25, endHour!.Items.Count);         // 00–24（24 = 24:00 下课）
            Assert.Equal(60, startMinute!.Items.Count);     // 每 1 分钟一档
            Assert.Equal(60, endMinute!.Items.Count);
            Assert.Equal("00", startMinute.SelectedItem);   // 默认 08:00–08:45
            Assert.Equal("45", endMinute.SelectedItem);

            // 选一个非 5 分钟倍数的时刻：08:37
            startMinute.SelectedIndex = 37;
            Assert.Contains("08:37", hint!.Text);
            Assert.Contains("8 分钟", hint.Text);           // 08:37–08:45 = 8 分钟
        });
    }
}
