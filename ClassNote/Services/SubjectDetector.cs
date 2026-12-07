using System.Threading.Tasks;

namespace ClassNote.Services;

/// <summary>
/// 科目判别器：课表只填时间段（v1.2），到点录完才知道这是哪一科，
/// 由它根据转写与课件内容判出学科名。
/// 抽象成接口是为了让单测不去打真实 LLM。
/// </summary>
public interface ISubjectDetector
{
    /// <summary>
    /// 判别科目。返回归一化后的科目名；判别不出时返回 <c>null</c>（调用方保留「待识别」）。
    /// 实现**不应抛异常**：判别失败不能把整篇笔记变成失败。
    /// </summary>
    Task<string?> DetectAsync(string transcript, string ocrText);
}

/// <summary>生产实现：走 <see cref="LlmService.DetectSubjectAsync"/>（同一套地址 / Key / 模型配置）。</summary>
public sealed class LlmSubjectDetector : ISubjectDetector
{
    private readonly LlmService _llm;

    public LlmSubjectDetector(LlmService? llm = null) => _llm = llm ?? new LlmService();

    public Task<string?> DetectAsync(string transcript, string ocrText)
        => _llm.DetectSubjectAsync(transcript, ocrText);
}
