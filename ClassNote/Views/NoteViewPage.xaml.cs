using System.Windows;
using System.Windows.Controls;
using ClassNote.Services;
using ClassNote.ViewModels;

namespace ClassNote.Views;

public partial class NoteViewPage : Page
{
    private readonly NoteViewModel _viewModel;
    private readonly Guid? _sessionId;

    /// <summary>Raised when the user clicks the "← 返回" button.</summary>
    public event EventHandler? BackRequested;

    public NoteViewPage()
    {
        InitializeComponent();

        _viewModel = new NoteViewModel(new ApiService());
        DataContext = _viewModel;
    }

    public NoteViewPage(Guid sessionId) : this()
    {
        _sessionId = sessionId;
        Loaded += OnLoaded;
    }

    private async void OnLoaded(object sender, System.Windows.RoutedEventArgs e)
    {
        if (_sessionId is not Guid sid)
            return;

        try
        {
            await MarkdownBrowser.EnsureCoreWebView2Async();

            // 本地化 MathJax：将虚拟主机 appassets.local 映射到输出目录 assets 文件夹，
            // 使笔记 HTML 无需联网即可加载数学公式渲染脚本（离线渲染）。
            var assetsDir = System.IO.Path.Combine(AppContext.BaseDirectory, "assets");
            if (MarkdownBrowser.CoreWebView2 != null && System.IO.Directory.Exists(assetsDir))
            {
                MarkdownBrowser.CoreWebView2.SetVirtualHostNameToFolderMapping(
                    "appassets.local", assetsDir,
                    Microsoft.Web.WebView2.Core.CoreWebView2HostResourceAccessKind.Allow);
            }
        }
        catch
        {
            // WebView2 runtime unavailable — browser stays empty
        }

        try
        {
            await _viewModel.LoadNoteAsync(sid);
        }
        catch (Exception ex)
        {
            // LoadNoteAsync 内部已捕获，这里兜底防止任何未预期异常令 async void 崩溃
            System.Diagnostics.Debug.WriteLine($"[NoteViewPage] 加载笔记异常: {ex}");
        }

        if (MarkdownBrowser.CoreWebView2 != null && !string.IsNullOrEmpty(_viewModel.MarkdownHtml))
            MarkdownBrowser.NavigateToString(_viewModel.MarkdownHtml);
    }

    private void BackButton_Click(object sender, RoutedEventArgs e)
    {
        BackRequested?.Invoke(this, EventArgs.Empty);
    }

    private async void DeleteButton_Click(object sender, RoutedEventArgs e)
    {
        if (_sessionId is not Guid sid)
            return;

        var confirm = MessageBox.Show(
            "确认删除这条课堂记录？删除后其录音、截图与笔记将一并永久移除，且无法恢复。",
            "删除会话",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);
        if (confirm != MessageBoxResult.OK)
            return;

        DeleteButton.IsEnabled = false;
        try
        {
            await _viewModel.DeleteSessionAsync(sid);
            BackRequested?.Invoke(this, EventArgs.Empty);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"删除失败：{ex.Message}",
                "删除失败",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            DeleteButton.IsEnabled = true;
        }
    }

    /// <summary>
    /// 用已保存的转写 + 截图重新生成笔记（不会重新录音；缺的转写块用留存音频补算）。
    /// 会花掉一次 LLM 调用，所以先问一句。
    /// </summary>
    private async void RegenerateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_sessionId is not Guid sid)
            return;

        if (!_viewModel.CanRegenerate)
        {
            MessageBox.Show(_viewModel.RegenerateHint, "无法重新生成",
                MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        // 同一节课只允许一条管线：后台可能正在自动补生成它（NoteRetryService）。
        // 先问一句，比"点了没反应"或在管线里被静默拒绝好解释。
        if (NoteProcessor.IsPipelineBusy(sid))
        {
            MessageBox.Show("这节课正在后台处理中（可能是软件在自动补生成笔记），请等它结束后再试。",
                "暂时无法重新生成", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var confirm = MessageBox.Show(
            "用已保存的课堂素材重新生成笔记？\n\n" +
            "· 不会重新录音；缺的转写块会用留存的音频补算；\n" +
            "· 会消耗一次 LLM 调用（按当前模型计费）；\n" +
            "· 原来的笔记会被新生成的笔记覆盖。",
            "重新生成笔记",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.OK)
            return;

        // 不要在这里碰 RegenerateButton.IsEnabled：该属性绑在 IsRegenerateEnabled 上，
        // 直接赋值会把绑定取代掉（详见 NoteViewModel.IsRegenerating 的注释）。
        // 可用性由 VM 的 IsRegenerating 驱动，这里只管导出按钮。
        ExportPdfButton.IsEnabled = false;
        try
        {
            var error = await _viewModel.RegenerateAsync(sid);
            if (error != null)
            {
                MessageBox.Show($"重新生成失败：{error}", "重新生成失败",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }

            if (MarkdownBrowser.CoreWebView2 != null && !string.IsNullOrEmpty(_viewModel.MarkdownHtml))
                MarkdownBrowser.NavigateToString(_viewModel.MarkdownHtml);
        }
        finally
        {
            ExportPdfButton.IsEnabled = true;
        }
    }

    private async void ExportPdfButton_Click(object sender, RoutedEventArgs e)
    {
        if (_sessionId is not Guid sid)
            return;

        ExportPdfButton.IsEnabled = false;
        ExportPdfButton.Content = "导出中...";
        try
        {
            var path = await _viewModel.ExportPdfToDesktopAsync(sid);
            MessageBox.Show(
                $"笔记 PDF 已保存到：{path}",
                "导出成功",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                $"导出 PDF 失败：{ex.Message}",
                "导出失败",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
        finally
        {
            ExportPdfButton.Content = "导出 PDF";
            ExportPdfButton.IsEnabled = true;
        }
    }
}
