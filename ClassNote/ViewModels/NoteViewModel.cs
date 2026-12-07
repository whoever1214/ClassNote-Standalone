using System.IO;
using ClassNote.Models;
using ClassNote.Services;

namespace ClassNote.ViewModels;

public class NoteViewModel : BaseViewModel
{
    private readonly IApiService _api;
    private Note? _note;
    private string _markdownHtml = "";
    private bool _isLoading;
    private string _errorMessage = "";
    private string _statusText = "";
    private bool _canRegenerate = true;
    private bool _isRegenerating;
    private string _regenerateHint = "";

    /// <summary>
    /// Markdown 管线与 HTML 文档模板都收在 <see cref="NoteHtmlRenderer"/> 里：
    /// 公式渲染的三段（Markdig 吐出的分隔符 / MathJax 认的分隔符 / CSS 选择器）必须彼此对齐，
    /// 分散到多处曾直接导致"每对括号都被当成公式"的线上事故（详见该类注释）。
    /// </summary>
    public NoteViewModel(IApiService api) { _api = api; }

    public Note? Note { get => _note; set { _note = value; OnPropertyChanged(); } }
    public string MarkdownHtml { get => _markdownHtml; set { _markdownHtml = value; OnPropertyChanged(); } }
    public bool IsLoading { get => _isLoading; set { _isLoading = value; OnPropertyChanged(); } }
    public string ErrorMessage { get => _errorMessage; set { _errorMessage = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasError)); } }
    public bool HasError => !string.IsNullOrEmpty(ErrorMessage);

    /// <summary>工具栏上的短状态（"正在用已保存的转写重新生成…"）。</summary>
    public string StatusText
    {
        get => _statusText;
        set { _statusText = value; OnPropertyChanged(); OnPropertyChanged(nameof(HasStatus)); }
    }

    public bool HasStatus => !string.IsNullOrEmpty(_statusText);

    /// <summary>
    /// 还能不能「重新生成」。v1.2 起笔记成功后原料（录音/截图/转写）立刻被清掉，
    /// 那时重生成没有素材可用，按钮必须禁用并说明原因，而不是点了弹一个失败的框。
    /// </summary>
    public bool CanRegenerate
    {
        get => _canRegenerate;
        private set
        {
            if (_canRegenerate == value) return;
            _canRegenerate = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsRegenerateEnabled));
        }
    }

    /// <summary>
    /// 正在重新生成（一次 LLM 调用，可能十几分钟）。
    ///
    /// 为什么要单独建这个标志、而不是在 code-behind 里直接 <c>RegenerateButton.IsEnabled = false</c>：
    /// 该按钮的 IsEnabled 绑在 <see cref="IsRegenerateEnabled"/> 上，而**给带 OneWay 绑定的属性赋局部值
    /// 会把绑定取代掉**——旧实现 <c>finally { RegenerateButton.IsEnabled = true; }</c> 于是让绑定永久失效，
    /// 之后原料被清理（CanRegenerate 变 false）时按钮依然是亮的，用户能反复点、每点一次白跑一趟。
    /// </summary>
    public bool IsRegenerating
    {
        get => _isRegenerating;
        set
        {
            if (_isRegenerating == value) return;
            _isRegenerating = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(IsRegenerateEnabled));
        }
    }

    /// <summary>按钮真正的可用性：有原料，且当前没在跑。</summary>
    public bool IsRegenerateEnabled => _canRegenerate && !_isRegenerating;

    /// <summary>「重新生成」按钮的提示文案（说明能做什么 / 为什么不能点）。</summary>
    public string RegenerateHint
    {
        get => _regenerateHint;
        private set { _regenerateHint = value; OnPropertyChanged(); }
    }

    public async Task LoadNoteAsync(Guid sessionId)
    {
        IsLoading = true;
        ErrorMessage = "";
        try
        {
            Note = await _api.GetNoteAsync(sessionId);
            MarkdownHtml = "";
            if (Note?.ContentMarkdown != null)
                MarkdownHtml = NoteHtmlRenderer.RenderDocument(Note.ContentMarkdown);

            await RefreshRegenerateStateAsync(sessionId);
        }
        catch (Exception ex)
        {
            // 不再让异常冒泡到 async void 事件处理器导致进程崩溃，改为展示错误信息
            ErrorMessage = $"加载笔记失败: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>按"库里还有没有原料"刷新「重新生成」的可用性与提示。</summary>
    private async Task RefreshRegenerateStateAsync(Guid sessionId)
    {
        try
        {
            bool hasMaterial = await _api.HasMaterialAsync(sessionId);
            CanRegenerate = hasMaterial;
            RegenerateHint = hasMaterial
                ? "用已保存的转写与截图重新生成笔记（不会重新录音；缺的转写块会自动补算）"
                : "这节课的录音、截图与转写已在笔记生成成功后清理，无法重新生成（笔记本身永久保留）";
        }
        catch
        {
            // 判断失败时不禁用按钮：让用户点一下比"按钮莫名灰掉"更好解释
            CanRegenerate = true;
            RegenerateHint = "用已保存的转写与截图重新生成笔记";
        }
    }

    /// <summary>
    /// 用**已保存的转写 + 截图**重新生成笔记（缺的转写块会用留存的音频补算）。
    /// 完成后自动重新加载正文。
    /// </summary>
    /// <returns>失败原因；成功返回 null。</returns>
    public async Task<string?> RegenerateAsync(Guid sessionId)
    {
        IsLoading = true;
        IsRegenerating = true;      // 禁用按钮的唯一来源（见 IsRegenerating 的注释）
        ErrorMessage = "";
        StatusText = "正在用已保存的素材重新生成…";
        try
        {
            var processor = NoteProcessorFactory.CreateDefault();
            await processor.RegenerateAsync(sessionId,
                new Progress<string>(m => StatusText = m));

            await LoadNoteAsync(sessionId);
            if (Note == null)
                return "重新生成后没有读到笔记（可能这节课没有可用的转写或截图素材）";
            return null;
        }
        catch (Exception ex)
        {
            ErrorMessage = $"重新生成失败: {ex.Message}";
            return ex.Message;
        }
        finally
        {
            StatusText = "";
            IsLoading = false;
            IsRegenerating = false;
        }
    }

    /// <summary>
    /// 导出课堂笔记为 PDF 并保存到用户桌面（客户端本地渲染，基于 QuestPDF），
    /// 返回保存的完整路径。
    /// </summary>
    public async Task<string> ExportPdfToDesktopAsync(Guid sessionId)
    {
        IsLoading = true;
        try
        {
            var bytes = await _api.ExportNotePdfAsync(sessionId);
            if (bytes == null || bytes.Length == 0)
                throw new InvalidOperationException("笔记尚未生成");

            var title = Note?.Title ?? sessionId.ToString();
            var safeTitle = string.Concat(title.Split(Path.GetInvalidFileNameChars()));
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var path = Path.Combine(desktop, $"{safeTitle}.pdf");

            await File.WriteAllBytesAsync(path, bytes);
            return path;
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>删除当前会话（含笔记与仍保留的原料）。</summary>
    public async Task DeleteSessionAsync(Guid sessionId)
    {
        await _api.DeleteSessionAsync(sessionId);
    }
}
