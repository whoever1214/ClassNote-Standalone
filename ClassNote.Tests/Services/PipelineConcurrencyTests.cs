using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using ClassNote.Services;
using Moq;
using Xunit;

namespace ClassNote.Tests.Services;

/// <summary>
/// 同一节课**同时只能有一条管线在跑**（v1.2 回归）。
///
/// 两条来源都是真实存在的：后台 <see cref="NoteRetryService"/> 每分钟扫一次（一次可能跑十几分钟），
/// 期间用户完全可能在笔记页点「重新生成」。并发的后果不只是白花一次 STT + LLM：
/// 两条线都会 SaveNote（后写覆盖先写，好笔记可能被素材退化的兜底笔记盖掉），
/// 而先完成的一条会 PurgeSessionMaterial 删掉另一条正在读的音频/转写。
/// </summary>
[Collection("localrepository")]
public class PipelineConcurrencyTests : IDisposable
{
    private readonly string _dbPath;
    private readonly string _audioPath;
    private readonly LocalRepository _repo;
    private readonly LocalRepository _previousInstance;

    public PipelineConcurrencyTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "classnote_concurrency_" + Guid.NewGuid().ToString("N") + ".db");
        _previousInstance = LocalRepository.RedirectTo(_dbPath);
        _repo = LocalRepository.Instance;
        _audioPath = WriteWav();
    }

    public void Dispose()
    {
        LocalRepository.Restore(_previousInstance);
        try { File.Delete(_audioPath); } catch { }
        try { File.Delete(_dbPath); } catch { }
    }

    /// <summary>最小合法 WAV：16kHz 单声道 PCM16，带若干采样（否则会被判成"没录到声音"而跳过 STT）。</summary>
    private static string WriteWav(int dataBytes = 32000)
    {
        var path = Path.Combine(Path.GetTempPath(), "classnote_concurrency_" + Guid.NewGuid().ToString("N") + ".wav");
        using var stream = File.Create(path);
        using var writer = new BinaryWriter(stream);
        writer.Write(Encoding.ASCII.GetBytes("RIFF"));
        writer.Write(36 + dataBytes);
        writer.Write(Encoding.ASCII.GetBytes("WAVE"));
        writer.Write(Encoding.ASCII.GetBytes("fmt "));
        writer.Write(18);
        writer.Write((short)1);
        writer.Write((short)1);
        writer.Write(16000);
        writer.Write(32000);
        writer.Write((short)2);
        writer.Write((short)16);
        writer.Write((short)0);
        writer.Write(Encoding.ASCII.GetBytes("data"));
        writer.Write(dataBytes);
        writer.Write(new byte[dataBytes]);
        return path;
    }

    /// <summary>同步收集进度消息（<see cref="Progress{T}"/> 会 post 到同步上下文，断言时机不确定）。</summary>
    private sealed class SyncProgress : IProgress<string>
    {
        private readonly List<string> _messages = new();
        public void Report(string value) { lock (_messages) _messages.Add(value ?? ""); }
        public IReadOnlyList<string> Messages { get { lock (_messages) return _messages.ToList(); } }
    }

    private NoteProcessor BuildProcessor(ISttService stt, ILlmService llm)
        => new(stt, Mock.Of<IOcrService>(), llm, assembler: null, ocrQueue: null,
            settingsProvider: () => new AppSettingsData { ScreenshotInput = nameof(ScreenshotInputMode.Ocr) });

    private static Mock<ILlmService> SuccessfulLlm()
    {
        var llm = new Mock<ILlmService>();
        llm.Setup(l => l.GenerateNoteAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IProgress<string>>(), It.IsAny<TranscriptTimeline?>(), It.IsAny<IReadOnlyList<NoteImage>>()))
           .ReturnsAsync(new NoteGenerationResult("# 数学 课堂笔记\n- 内容", 1, 0, 0));
        return llm;
    }

    [Fact]
    public async Task SecondPipelineOnSameSession_IsRejectedWhileFirstStillRuns()
    {
        var id = _repo.CreateSession("数学", null);
        _repo.EndSession(id, 2400);

        // 第一轮管线在 STT 里停住，好让"第二条进来"这件事确定发生
        var entered = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        int sttCalls = 0;

        var stt = new Mock<ISttService>();
        stt.Setup(s => s.TranscribeAsync(It.IsAny<string>(), It.IsAny<IProgress<string>>()))
           .Returns(async (string _, IProgress<string>? __) =>
           {
               Interlocked.Increment(ref sttCalls);
               entered.TrySetResult();
               await release.Task;
               return "这是一段真实转写文本，长度足够作为素材";
           });

        var processor = BuildProcessor(stt.Object, SuccessfulLlm().Object);
        var audio = new RecordingAudio(new[]
        {
            new RecordingAudioFile(RecordingAudioSource.Microphone, _audioPath),
        });

        var first = processor.ProcessAsync(id, audio);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(10));   // 第一条已进入 STT = 已持有该会话的管线锁

        // 第二条 = 用户此刻在笔记页点「重新生成」：必须被拒，而不是并行再跑一遍
        var secondProgress = new SyncProgress();
        await processor.ProcessAsync(id, audio, secondProgress);

        Assert.Contains(secondProgress.Messages, m => m.Contains("正在处理中"));
        Assert.Equal(1, sttCalls);                                // 没有被并行转写第二遍
        Assert.Equal("processing", _repo.GetSession(id)!.Status);  // 第一条还在跑，状态没被第二条搅乱

        release.TrySetResult();
        await first;

        Assert.Equal(1, sttCalls);
        Assert.Equal("completed", _repo.GetSession(id)!.Status);   // 第一条正常走完
    }

    [Fact]
    public async Task PipelineLock_IsReleasedAfterSuccess_SoNextRunCanStart()
    {
        var id = _repo.CreateSession("数学", null);
        _repo.EndSession(id, 2400);

        var stt = new Mock<ISttService>();
        stt.Setup(s => s.TranscribeAsync(It.IsAny<string>(), It.IsAny<IProgress<string>>()))
           .ReturnsAsync("这是一段真实转写文本，长度足够作为素材");

        var processor = BuildProcessor(stt.Object, SuccessfulLlm().Object);
        var audio = new RecordingAudio(new[]
        {
            new RecordingAudioFile(RecordingAudioSource.Microphone, _audioPath),
        });

        await processor.ProcessAsync(id, audio);
        Assert.Equal("completed", _repo.GetSession(id)!.Status);

        // 锁必须已经释放（否则第二次永远被拒，"手动重新生成"就废了）
        var second = new SyncProgress();
        await processor.ProcessAsync(id, audio, second);
        Assert.DoesNotContain(second.Messages, m => m.Contains("正在处理中"));
    }
}
