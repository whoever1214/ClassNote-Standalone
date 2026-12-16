using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using ClassNote.Services;

namespace ClassNote.Views;

/// <summary>
/// 应用设置对话框，分为三个页签：
///   · API 配置 —— LLM 供应商地址 / API Key / 模型（自动拉取下拉选择）/ 超时 / 连通性测试；
///   · 录音设置 —— 声音来源（麦克风 / 系统声音 / 混合）与具体设备；
///   · 截图与 OCR —— 截图送进模型的方式（图片直送 / 仅 OCR / 两者）与选图参数。
/// 持久化到本地设置文件（AppSettings）。
/// </summary>
public partial class SettingsWindow : Window
{
    /// <summary>线程内共享的模型列表缓存：同一供应商不必每次打开设置都重新拉一遍。</summary>
    private static string _cachedBaseUrl = "";

    /// <summary>
    /// 缓存对应的 Key **指纹**（SHA-256），而不是明文 Key。
    /// 旧实现把明文 Key 存在静态字段里，于是它会在整个进程生命周期内一直驻留内存
    /// （静态字段比窗口活得久，也不随窗口关闭被回收）——换成指纹后，缓存校验仍然准确，
    /// 但进程里不再有第二份长期存活的明文 Key。
    /// </summary>
    private static string _cachedKeyFingerprint = "";

    private static IReadOnlyList<string> _cachedModels = Array.Empty<string>();

    /// <summary>
    /// 已保存的 API Key（只用于"测试连接 / 拉取模型 / 留空保存"）。
    /// **永不回显到输入框**（v1.2.1）：打开设置时 Key 输入框永远是空的，旁人看不到。
    /// </summary>
    private string _savedKey = "";

    /// <summary>用户这次在输入框里新填写的 Key（空 = 不改已保存的 Key；非空 = 覆盖）。</summary>
    private string _typedKey = "";

    private readonly string[] _micIds;
    private readonly string[] _micNames;
    private readonly string[] _outputIds;
    private readonly string[] _outputNames;

    private readonly DispatcherTimer _autoFetchTimer;
    private bool _modelsLoading;
    private bool _suppressSourceChanged;

    public SettingsWindow()
    {
        InitializeComponent();

        var s = AppSettings.Instance.Snapshot();
        BaseUrlBox.Text = s.LlmBaseUrl;
        // 已保存的 Key 不回显到输入框（v1.2.1）：框是空的，留空保存 = 保持不变，重新填写 = 覆盖
        _savedKey = s.LlmApiKey ?? "";
        _typedKey = "";
        ApiKeyBox.Password = "";
        ModelCombo.Text = s.LlmModel;
        TimeoutBox.Text = (s.LlmTimeoutSeconds > 0 ? s.LlmTimeoutSeconds : LlmService.DefaultTimeoutSeconds).ToString();
        ScheduleEnabledCheck.IsChecked = s.ScheduleEnabled;
        RefreshScheduleStateHint();
        UpdateKeyState();
        UpdateHttpWarning();

        // 设备枚举：麦克风（采集端点）与播放设备（回环来源）各自带"系统默认"占位项
        var audio = new AudioService();
        var micNames = audio.GetInputDevices().ToList();
        _micNames = new[] { AudioDeviceSelection.SystemDefaultLabel }.Concat(micNames).ToArray();
        _micIds = new[] { "" }.Concat(audio.GetInputDeviceIds()).ToArray();
        MicCombo.ItemsSource = _micNames;
        MicCombo.SelectedIndex = AudioDeviceSelection.ResolveIndex(
            _micIds, _micNames, s.RecordingMicId, s.RecordingMicName);

        var outputNames = audio.GetOutputDevices().ToList();
        _outputNames = new[] { AudioDeviceSelection.SystemDefaultLabel }.Concat(outputNames).ToArray();
        _outputIds = new[] { "" }.Concat(audio.GetOutputDeviceIds()).ToArray();
        OutputCombo.ItemsSource = _outputNames;
        OutputCombo.SelectedIndex = AudioDeviceSelection.ResolveIndex(
            _outputIds, _outputNames, s.RecordingOutputDeviceId, s.RecordingOutputDeviceName);

        if (micNames.Count == 0)
            MicHint.Text = "未检测到麦克风：使用麦克风来源时将无法开始录音。";

        // MME 回退路径没有回环能力：提前说明，别让用户选完才发现录不到系统声音
        if (audio.IsUsingMmeFallback)
        {
            OutputHint.Text = "当前音频子系统仅支持 MME 采集，无法录制系统声音；" +
                              "使用「系统声音」来源将启动失败，请改用麦克风来源。";
            SourceCombo.IsEnabled = false;
        }

        // 声音来源：只在需要时才让用户看到对应的设备选择（减少无效配置）
        SourceCombo.ItemsSource = AudioSourceKinds.DisplayNames;
        _suppressSourceChanged = true;
        SourceCombo.SelectedIndex = (int)AudioSourceKinds.FromStorage(s.RecordingSource);
        _suppressSourceChanged = false;
        ApplySourceVisibility();

        // 课堂占用档位（v0.7 边录边转写）：顺序与枚举一一对应，直接按 SelectedIndex 映射
        ClassroomTranscriptionCombo.ItemsSource = ClassroomTranscriptionModes.DisplayNames;
        ClassroomTranscriptionCombo.SelectedIndex =
            (int)ClassroomTranscriptionModes.FromStorage(s.ClassroomTranscription);

        // 触摸屏优化（一体机 / 触摸屏）：默认开。关掉后长按不再等同于右键，
        // 因此文案里必须说清楚代价（没有鼠标就再也调不出右键菜单）。
        TouchOptimizationsCheck.IsChecked = s.TouchOptimizations;

        // 截图素材形态（v1.2）：图片直送 / OCR 文本 / 两者
        ScreenshotInputCombo.ItemsSource = ScreenshotInputModes.DisplayNames;
        ScreenshotInputCombo.SelectedIndex =
            ScreenshotInputModes.IndexOf(ScreenshotInputModes.FromStorage(s.ScreenshotInput));
        VisionMaxImagesBox.Text = s.VisionMaxImagesPerNote.ToString();
        VisionMaxEdgeBox.Text = s.VisionMaxEdgePx.ToString();
        ApplyVisionVisibility();

        // 地址/Key 填好后自动拉取模型列表（防抖，避免边输入边打请求）
        _autoFetchTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _autoFetchTimer.Tick += async (_, _) =>
        {
            _autoFetchTimer.Stop();
            await TryAutoFetchModelsAsync();
        };

        SeedModelCombo();
        Loaded += (_, _) => ScheduleAutoFetch();
    }

    /// <summary>当前选中的声音来源。</summary>
    private AudioSourceKind SelectedSource
        => (AudioSourceKind)Math.Max(0, SourceCombo.SelectedIndex);

    // ── API Key 输入（不回显；留空不改，重新填写覆盖）────────

    /// <summary>
    /// 当前用于「测试连接 / 拉取模型列表」的 Key：本次填了新的就用新的，否则用已保存的。
    /// 输入框本身永远不回显已保存的 Key（见 <see cref="_savedKey"/> 的注释）。
    /// </summary>
    private string CurrentApiKey =>
        (ApiKeyInput.Overrides(_typedKey) ? _typedKey : _savedKey).Trim();

    private string CurrentBaseUrl => (BaseUrlBox.Text ?? "").Trim();

    private void ApiKeyBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        _typedKey = ApiKeyBox.Password ?? "";
        UpdateKeyState();
    }

    /// <summary>输入框下方那行"Key 状态"说明。</summary>
    private void UpdateKeyState()
    {
        if (ApiKeyInput.Overrides(_typedKey))
            ApiKeyStateText.Text = "已填写新的 Key：点「确定」后会覆盖原来保存的 Key。";
        else if (!string.IsNullOrEmpty(_savedKey))
            ApiKeyStateText.Text = "已保存 API Key（出于安全不回显）。留空则保持不变；重新填写会覆盖它。";
        else
            ApiKeyStateText.Text = "尚未配置 API Key：填写后点「确定」保存。";
    }

    /// <summary>明文 http（非本机）时给出非阻塞提示：Key 会明文走网络。</summary>
    private void UpdateHttpWarning()
    {
        if (BaseUrlHttpWarning == null) return;
        BaseUrlHttpWarning.Visibility = ApiEndpointSecurity.IsPlainHttp(CurrentBaseUrl)
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    // ── 模型列表 ─────────────────────────────────────────────

    /// <summary>把缓存/已保存的模型填进下拉框（保证当前配置的模型一定在候选里）。</summary>
    private void SeedModelCombo()
    {
        var models = new List<string>();
        var saved = ModelCombo.Text?.Trim() ?? "";
        if (IsCacheValid())
            models.AddRange(_cachedModels);
        if (!string.IsNullOrEmpty(saved) && !models.Contains(saved, StringComparer.OrdinalIgnoreCase))
            models.Insert(0, saved);

        ApplyModels(models.ToArray(), hint: null);
    }

    /// <summary>缓存是否对应当前的地址 + Key（Key 变了说明可能换了供应商）。</summary>
    private bool IsCacheValid()
        => _cachedModels.Count > 0
           && string.Equals(_cachedBaseUrl, CurrentBaseUrl, StringComparison.OrdinalIgnoreCase)
           && string.Equals(_cachedKeyFingerprint, DpapiKeyProtector.Fingerprint(CurrentApiKey),
               StringComparison.Ordinal);

    private void ApplyModels(IReadOnlyList<string> models, string? hint)
    {
        var current = ModelCombo.Text?.Trim() ?? "";
        ModelCombo.ItemsSource = models;

        // 已保存的模型不在新列表里时保留用户的选择，不做静默改写
        if (!string.IsNullOrEmpty(current))
            ModelCombo.Text = current;
        else if (models.Count > 0)
            ModelCombo.Text = models[0];

        if (hint != null)
        {
            ModelHint.Text = hint;
            ModelHint.Foreground = (Brush)FindResource("TextHintBrush");
        }
        else if (models.Count > 0)
        {
            ModelHint.Text = $"已载入 {models.Count} 个模型候选；换供应商或换 Key 后可用右上角按钮重新获取。";
            ModelHint.Foreground = (Brush)FindResource("TextHintBrush");
        }
    }

    private void ScheduleAutoFetch()
    {
        if (IsCacheValid() || _modelsLoading)
            return;
        if (string.IsNullOrWhiteSpace(CurrentBaseUrl) || string.IsNullOrWhiteSpace(CurrentApiKey))
            return;
        _autoFetchTimer.Stop();
        _autoFetchTimer.Start();
    }

    /// <summary>
    /// 地址 + Key 都有值时自动拉取可用模型；只自动成功一次，之后靠"刷新模型列表"按钮，
    /// 避免用户每次点开设置都打一次网络请求。
    /// </summary>
    private async Task TryAutoFetchModelsAsync()
    {
        if (_modelsLoading || IsCacheValid())
            return;
        if (string.IsNullOrWhiteSpace(CurrentBaseUrl) || string.IsNullOrWhiteSpace(CurrentApiKey))
            return;
        await FetchModelsAsync(announce: true);
    }

    private async Task FetchModelsAsync(bool announce)
    {
        if (_modelsLoading)
            return;

        _modelsLoading = true;
        RefreshModelsButton.IsEnabled = false;
        var previousHint = ModelHint.Text;
        if (announce)
        {
            ModelHint.Text = "正在获取模型列表…";
            ModelHint.Foreground = (Brush)FindResource("TextHintBrush");
        }

        try
        {
            var result = await new LlmService().ListModelsAsync(
                apiKey: CurrentApiKey,
                baseUrl: CurrentBaseUrl);

            if (result.IsOk)
            {
                var models = new List<string>(result.Models);
                var current = ModelCombo.Text?.Trim() ?? "";
                if (!string.IsNullOrEmpty(current) && !models.Contains(current, StringComparer.OrdinalIgnoreCase))
                    models.Insert(0, current);

                _cachedBaseUrl = CurrentBaseUrl;
                _cachedKeyFingerprint = DpapiKeyProtector.Fingerprint(CurrentApiKey);
                _cachedModels = result.Models;

                ApplyModels(models, result.Message);
            }
            else
            {
                // 拉取失败不打断用户：保留原候选（含已保存的模型名），只是提示原因
                ModelHint.Text = result.Message + "；可继续手动输入模型名称。";
                ModelHint.Foreground = (Brush)FindResource("TextHintBrush");
                if (!announce)
                    ModelHint.Text = previousHint;
            }
        }
        catch (Exception ex)
        {
            ModelHint.Text = "获取模型列表失败：" + ex.Message + "；可继续手动输入模型名称。";
            ModelHint.Foreground = (Brush)FindResource("TextHintBrush");
        }
        finally
        {
            _modelsLoading = false;
            RefreshModelsButton.IsEnabled = true;
        }
    }

    private async void RefreshModelsButton_Click(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(CurrentBaseUrl) || string.IsNullOrWhiteSpace(CurrentApiKey))
        {
            ModelHint.Text = "请先填写 API 基础地址与 API Key。";
            ModelHint.Foreground = (Brush)FindResource("TextHintBrush");
            return;
        }
        await FetchModelsAsync(announce: true);
    }

    private void BaseUrlBox_LostFocus(object sender, RoutedEventArgs e) => ScheduleAutoFetch();

    private void BaseUrlBox_TextChanged(object sender, TextChangedEventArgs e) => UpdateHttpWarning();

    private void ApiKeyBox_LostFocus(object sender, RoutedEventArgs e) => ScheduleAutoFetch();

    // ── 录音设置 ─────────────────────────────────────────────

    private void SourceCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSourceChanged)
            return;
        ApplySourceVisibility();
    }

    /// <summary>按选中的来源显示/隐藏对应设备选择，并说明定时记录会用到的来源。</summary>
    private void ApplySourceVisibility()
    {
        var source = SelectedSource;
        bool needsMic = source is AudioSourceKind.Microphone or AudioSourceKind.Both;
        bool needsSystem = source is AudioSourceKind.System or AudioSourceKind.Both;

        MicSection.Visibility = needsMic ? Visibility.Visible : Visibility.Collapsed;
        SystemSection.Visibility = needsSystem ? Visibility.Visible : Visibility.Collapsed;

        string sourceText = AudioSourceKinds.ToDisplayName(source);
        ScheduleSourceHint.Text =
            $"定时记录将使用当前声音来源（{sourceText}）与上面的设备选择。定时触发时没有弹窗选择机会，" +
            "请在此固定设备；设备不可用时麦克风回退系统默认设备。";

        RecordingTipText.Text = source switch
        {
            AudioSourceKind.System =>
                "仅采集系统声音：麦克风不会被录音，适合在线课程 / 视频。注意区分耳机与扬声器，选错设备会录成静音。",
            AudioSourceKind.Both =>
                "麦克风与系统声音各录一份（分轨保存）、分别转写，笔记里会标明哪些内容来自「现场」、哪些来自「课件」，" +
                "适合既要现场人声又要设备声音的课堂；代价是两路各跑一次语音识别，处理时间约为单路的两倍。",
            _ =>
                "仅采集麦克风：教室现场人声。需要同时录下设备外放的声音时，请改选「仅系统声音」或「麦克风和系统声音」。",
        };
        RecordingTipText.Text += " 录音全程在本地完成，不会上传到任何服务器。";
    }

    // ── 定时记录（v1.2.1：设置里也能设，不再只有一个说明标题）──────────

    /// <summary>显示当前已保存的时间段概况（编辑器保存后立即刷新）。</summary>
    private void RefreshScheduleStateHint()
    {
        var entries = LocalRepository.Instance.ListScheduleEntries();
        var enabled = entries.Count(e => e.Enabled);
        ScheduleStateHint.Text = entries.Count == 0
            ? "暂无时间段：点上面按钮添加（保存课表立即生效，不需要关闭本窗口）。"
            : $"已保存 {entries.Count} 个时间段（启用 {enabled} 个）。点上面按钮修改；改完点「保存课表」立即生效。";
    }

    /// <summary>「编辑时间段（课程安排）…」：直接打开课表编辑器（与主界面「定时记录」页是同一个编辑器）。</summary>
    private void OpenScheduleEditorButton_Click(object sender, RoutedEventArgs e)
    {
        var editor = new ScheduleEditorWindow(LocalRepository.Instance.ListScheduleEntries())
        {
            Owner = this,
        };
        editor.ShowDialog();
        RefreshScheduleStateHint();   // 取消/保存都刷新：期间可能改过
    }

    // ── 截图素材形态（v1.2）────────────────────────────────────

    /// <summary>当前选中的截图输入模式。</summary>
    private ScreenshotInputMode SelectedScreenshotInput
        => ScreenshotInputModes.FromIndex(ScreenshotInputCombo.SelectedIndex);

    /// <summary>只有选了"带图片"的模式才显示张数/长边两个数字框（纯 OCR 模式用不上）。</summary>
    private void ApplyVisionVisibility()
    {
        if (VisionOptionsPanel == null) return;   // 构造过程中控件尚未就绪
        VisionOptionsPanel.Visibility = SelectedScreenshotInput.UsesVision()
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    private void ScreenshotInputCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
        => ApplyVisionVisibility();

    /// <summary>把两个数字框解析成安全值：非法输入回退默认，不因为手滑挡住整次保存。</summary>
    private (int MaxImages, int MaxEdgePx) ParsedVisionOptions()
    {
        int maxImages = 30, maxEdge = 1600;
        if (int.TryParse(VisionMaxImagesBox.Text?.Trim(), out int m) && m >= 1 && m <= 200)
            maxImages = m;
        if (int.TryParse(VisionMaxEdgeBox.Text?.Trim(), out int e) && e >= 0 && e <= 4096)
            maxEdge = e;
        return (maxImages, maxEdge);
    }

    // ── 测试连接 ─────────────────────────────────────────────

    private async void TestButton_Click(object sender, RoutedEventArgs e)
    {
        TestButton.IsEnabled = false;
        TestResultText.Text = "检测中…";
        TestResultText.Foreground = (Brush)FindResource("TextSecondaryBrush");
        try
        {
            // 使用界面上当前填写的地址/Key 测试（未保存也能测）
            var result = await new LlmService().CheckHealthAsync(
                apiKey: CurrentApiKey,
                baseUrl: CurrentBaseUrl);
            TestResultText.Text = result.Message;
            TestResultText.Foreground = (Brush)FindResource(
                result.IsOk ? "SuccessBrush" : result.IsConfigured ? "DangerBrush" : "TextHintBrush");
        }
        catch (Exception ex)
        {
            TestResultText.Text = "检测失败：" + ex.Message;
            TestResultText.Foreground = (Brush)FindResource("DangerBrush");
        }
        finally
        {
            TestButton.IsEnabled = true;
        }
    }

    // ── 保存 ─────────────────────────────────────────────────

    private void SaveButton_Click(object sender, RoutedEventArgs e)
    {
        int timeout = LlmService.DefaultTimeoutSeconds;
        if (!string.IsNullOrWhiteSpace(TimeoutBox.Text))
        {
            if (!int.TryParse(TimeoutBox.Text.Trim(), out timeout)
                || timeout < 60 || timeout > 7200)
            {
                MessageBox.Show("请求超时请输入 60–7200 之间的整数（秒）。",
                    "设置无效", MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }

        // 明文 http 也放行（v1.2.1）：只拦住格式明显写错的地址（缺协议 / 非 http(s) / 内嵌账号密码）
        var unsafeReason = ApiEndpointSecurity.Validate(CurrentBaseUrl);
        if (unsafeReason != null)
        {
            MessageBox.Show(unsafeReason, "API 地址无效", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        // 路径类输入只接受下拉框里存在的设备，绝不把界面上的任意文本当设备 ID 用
        string micId = "", micName = "";
        if (MicCombo.SelectedIndex > 0 && MicCombo.SelectedIndex < _micIds.Length)
        {
            micId = _micIds[MicCombo.SelectedIndex];
            micName = _micNames[MicCombo.SelectedIndex];
        }

        string outputId = "", outputName = "";
        if (OutputCombo.SelectedIndex > 0 && OutputCombo.SelectedIndex < _outputIds.Length)
        {
            outputId = _outputIds[OutputCombo.SelectedIndex];
            outputName = _outputNames[OutputCombo.SelectedIndex];
        }

        AppSettings.Instance.Update(s =>
        {
            // Key：输入框留空 = 保持已保存的 Key；重新填写 = 覆盖（v1.2.1，见 ApiKeyInput）
            s.LlmApiKey = ApiKeyInput.Resolve(ApiKeyBox.Password, _savedKey);
            s.LlmBaseUrl = CurrentBaseUrl;
            s.LlmModel = (ModelCombo.Text ?? "").Trim();
            s.LlmTimeoutSeconds = timeout;
            s.RecordingSource = AudioSourceKinds.ToStorage(SelectedSource);
            s.RecordingMicId = micId;
            s.RecordingMicName = micName;
            s.RecordingOutputDeviceId = outputId;
            s.RecordingOutputDeviceName = outputName;
            s.ClassroomTranscription = ((ClassroomTranscriptionMode)Math.Max(0,
                ClassroomTranscriptionCombo.SelectedIndex)).ToString();
            s.ScreenshotInput = ScreenshotInputModes.ToStorage(SelectedScreenshotInput);
            s.VisionMaxImagesPerNote = ParsedVisionOptions().MaxImages;
            s.VisionMaxEdgePx = ParsedVisionOptions().MaxEdgePx;
            s.TouchOptimizations = TouchOptimizationsCheck.IsChecked == true;
            s.ScheduleEnabled = ScheduleEnabledCheck.IsChecked == true;
        });
        DialogResult = true;
    }

    private void CancelButton_Click(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}
