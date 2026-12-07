using System;

namespace ClassNote.Services;

/// <summary>
/// 笔记生成成败的收敛判定与自动重试节奏（纯逻辑，便于单测）。
///
/// v1.2 的原料策略（用户要求）：
/// · **笔记生成成功 → 立刻删掉这节课的录音、截图与转写**，只留笔记本身；
/// · **生成失败 → 原料全部保留**，并由软件主动重试生成（指数退避），成功后照常清理；
/// · 重试到 <see cref="MaxAttempts"/> 次仍失败 → 停止自动重试（避免无限打 API），
///   原料**继续保留**，用户可以在笔记页手动「重新生成」。
///
/// "成功"的判定比"LLM 没抛异常"更严格：如果这一节本来有音频，却一点转写都没拿到
/// （典型：语音识别模型缺失、麦克风全程静音），那么笔记只是"课件的笔记"，讲课内容全丢了——
/// 这种也按失败处理并保留音频重试，因为音频是唯一还能补救的素材。
/// </summary>
public static class NoteRetryPolicy
{
    /// <summary>自动重试的次数上限（超过后只保留原料，等用户手动重新生成）。</summary>
    public const int MaxAttempts = 8;

    /// <summary>
    /// 第 <paramref name="failureCount"/> 次失败之后，隔多久再试。
    /// 节奏：3 分钟 → 10 分钟 → 30 分钟 → 2 小时 → 4 小时 → 之后每 8 小时一次。
    /// 前几次贴得紧（LLM 抖动/限流通常几分钟就恢复），后面逐步放长，
    /// 既保证"电脑一直开着就会自动补上"，又不会长时间反复打接口。
    /// </summary>
    /// <param name="failureCount">已失败次数（从 1 开始）。</param>
    public static TimeSpan DelayAfter(int failureCount) => failureCount switch
    {
        <= 1 => TimeSpan.FromMinutes(3),
        2 => TimeSpan.FromMinutes(10),
        3 => TimeSpan.FromMinutes(30),
        4 => TimeSpan.FromHours(2),
        5 => TimeSpan.FromHours(4),
        _ => TimeSpan.FromHours(8),
    };

    /// <summary>是否还有自动重试机会。</summary>
    public static bool CanRetry(int failureCount) => failureCount < MaxAttempts;

    /// <summary>
    /// 是否允许删除这节课的原料。
    /// </summary>
    /// <param name="noteGenerated">LLM 是否真的生成了符合格式的笔记（兜底原文笔记不算）。</param>
    /// <param name="audioHadSamples">这一节是否有可用音频（有就意味着"讲课内容"本应在转写里）。</param>
    /// <param name="transcriptPresent">是否拿到了非空转写。</param>
    public static bool CanPurgeMaterial(bool noteGenerated, bool audioHadSamples, bool transcriptPresent)
        => noteGenerated && (!audioHadSamples || transcriptPresent);
}
