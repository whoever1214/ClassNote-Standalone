using System;
using System.Diagnostics;
using System.Threading;
using System.Threading.Tasks;

namespace ClassNote.Services;

/// <summary>
/// 笔记自动重试服务（v1.2）：笔记没生成成功的课，原料全部保留，由它在后台按退避节奏重新生成，
/// 成功后照常清理原料（走的是与"刚下课"完全相同的 <see cref="NoteProcessor"/> 管线）。
///
/// 为什么需要它：用户明确要求"生成失败才保留原料，并且软件要主动重新生成笔记"。
/// 现场最常见的失败是 LLM 抖动 / 限流 / 断网 / 没配 Key，这些都会在几分钟到几小时内恢复——
/// 让用户自己想起来去点「重新生成」是不现实的。
///
/// 约束：
/// · 没配 API Key 时**不打网络**（必然失败，留着等用户配置）；
/// · 正在录音时**不跑**（课后处理与课堂采集抢 CPU 会卡录音）；
/// · 已有管线在跑时跳过（<see cref="NoteProcessor.ActivePipelines"/>）；
/// · 每节课的重试节奏由 <see cref="NoteRetryPolicy"/> 决定，服务本身只负责"到点就试"。
/// </summary>
public sealed class NoteRetryService : IDisposable
{
    /// <summary>扫描间隔：每 1 分钟看一次"有没有到点该重试的课"。</summary>
    public static readonly TimeSpan ScanInterval = TimeSpan.FromMinutes(1);

    /// <summary>启动后第一次扫描的延迟：让启动期的清理、UI 初始化先跑完。</summary>
    private static readonly TimeSpan FirstScanDelay = TimeSpan.FromSeconds(20);

    private readonly Func<INoteProcessor> _processorFactory;
    private readonly Func<bool> _hasLlmKey;
    private readonly Func<bool> _recordingActive;
    private readonly LocalRepository _repo;
    private readonly IProgress<string>? _notice;

    private Timer? _timer;
    private int _running;

    /// <param name="processorFactory">管线装配（生产用 <see cref="NoteProcessorFactory.CreateDefault"/>）。</param>
    /// <param name="hasLlmKey">是否已配置 API Key（未配置时不做任何重试）。</param>
    /// <param name="recordingActive">此刻是否正在录音。</param>
    /// <param name="repository">库（默认 <see cref="LocalRepository.Instance"/>）。</param>
    /// <param name="notice">给用户的进度/结果提示（可空）。</param>
    public NoteRetryService(Func<INoteProcessor> processorFactory, Func<bool> hasLlmKey,
        Func<bool> recordingActive, LocalRepository? repository = null, IProgress<string>? notice = null)
    {
        _processorFactory = processorFactory;
        _hasLlmKey = hasLlmKey;
        _recordingActive = recordingActive;
        _repo = repository ?? LocalRepository.Instance;
        _notice = notice;
    }

    /// <summary>启动周期性重试。</summary>
    public void Start()
    {
        if (_timer != null)
            return;
        _timer = new Timer(_ => _ = RunOnceAsync(), null, FirstScanDelay, ScanInterval);
    }

    /// <summary>
    /// 立即扫描一次：把到点该重试的课逐个重跑管线。返回本次真正处理了几节。
    /// 重入安全；失败不抛出（重试服务自身出错绝不能影响应用的其它部分）。
    /// </summary>
    public async Task<int> RunOnceAsync()
    {
        if (Interlocked.Exchange(ref _running, 1) != 0)
            return 0;

        try
        {
            if (!_hasLlmKey())
            {
                // 没配 Key 时重试必然失败，还会把失败次数白白烧掉——等用户配置好再试
                return 0;
            }
            if (_recordingActive())
                return 0;   // 正在上课：把 CPU 留给采集与课堂转写
            if (NoteProcessor.ActivePipelines > 0)
                return 0;   // 刚下课的处理还没跑完，别抢

            var due = _repo.ListDueNoteRetries(DateTime.UtcNow, NoteRetryPolicy.MaxAttempts);
            if (due.Count == 0)
                return 0;

            int processed = 0;
            foreach (var candidate in due)
            {
                // 没有原料可重试（例如升级前就被清理过）→ 标记为放弃，别再每分钟扫一次。
                // 状态一并落到终态 failed：主页显示"失败"而不是永远挂着"笔记待重试"——
                // 一节什么都没留下的课，软件确实再也补不出来了。
                if (!_repo.HasSessionMaterial(candidate.Id))
                {
                    _repo.AbandonNoteRetry(candidate.Id, NoteRetryPolicy.MaxAttempts);
                    _repo.UpdateSessionStatus(candidate.Id, "failed");
                    Debug.WriteLine($"[NoteRetry] 会话 {candidate.Id} 已无原料，停止自动重试");
                    continue;
                }

                if (_recordingActive())
                    break;   // 期间用户开始上课了：立刻让路，剩下的下一轮再说

                try
                {
                    var processor = _processorFactory();
                    var audio = _repo.LoadRecordingAudio(candidate.Id);
                    await processor.ProcessAsync(candidate.Id, audio, null);

                    var session = _repo.GetSession(candidate.Id);
                    if (session?.Status == "completed")
                    {
                        processed++;
                        _notice?.Report(
                            $"已自动补上 {(string.IsNullOrWhiteSpace(session.Course) ? "一节课" : "「" + session.Course + "」")}的笔记。");
                    }
                }
                catch (Exception ex)
                {
                    // 单节失败不影响其它课；下一次扫描会按退避时间再来
                    Debug.WriteLine($"[NoteRetry] 会话 {candidate.Id} 重试失败: {ex}");
                }
            }
            return processed;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[NoteRetry] 重试扫描失败: {ex}");
            return 0;
        }
        finally
        {
            Interlocked.Exchange(ref _running, 0);
        }
    }

    /// <summary>
    /// 启动兜底清扫：<c>completed</c> 的课按 v1.2 策略不该再残留录音/截图/转写。
    /// 处理升级前的旧数据与"删到一半崩溃"的残留。后台跑，不阻塞启动。
    /// </summary>
    public static Task<int> PurgeLeftoverMaterialInBackgroundAsync(LocalRepository? repository = null)
        => Task.Run(() =>
        {
            try
            {
                var repo = repository ?? LocalRepository.Instance;
                int purged = repo.PurgeLeftoverMaterialOfCompletedSessions();
                if (purged > 0)
                    Debug.WriteLine($"[NoteRetry] 已清理 {purged} 节已完成课程的残留原料");
                return purged;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[NoteRetry] 残留原料清理失败: {ex}");
                return 0;
            }
        });

    public void Dispose()
    {
        _timer?.Dispose();
        _timer = null;
    }
}
