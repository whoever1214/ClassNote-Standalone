using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using ClassNote.Services;
using Moq;
using Xunit;

namespace ClassNote.Tests.Services;

/// <summary>
/// v1.2 课后原料策略（用户要求）：**笔记生成成功 → 录音、截图与转写全部立刻删掉**；
/// **生成失败（或"有音频却没转出文字"）→ 原料全保留**，并登记自动重试。
///
/// 这两条是"磁盘不会爆"和"失败的课不会丢"的分界，必须有回归测试。
/// </summary>
[Collection("localrepository")]
public class PostTranscriptionCleanupTests : IDisposable
{
    private readonly string _dbPath;
    private readonly LocalRepository _repo;
    private readonly LocalRepository _previousInstance;

    public PostTranscriptionCleanupTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "classnote_cleanup_" + Guid.NewGuid().ToString("N") + ".db");
        _previousInstance = LocalRepository.RedirectTo(_dbPath);
        _repo = LocalRepository.Instance;
    }

    public void Dispose()
    {
        // 还原**原来的实例**（而不是重新指向真实库：那会顺带对用户真实库再跑一遍启动迁移）
        LocalRepository.Restore(_previousInstance);
        try { File.Delete(_dbPath); } catch { }
    }

    private static AppSettingsData OcrSettings() => new()
    {
        ScreenshotInput = nameof(ScreenshotInputMode.Ocr),
    };

    /// <summary>最小合法 WAV：16kHz 单声道 PCM16，带若干采样。</summary>
    private static string WriteWav(int dataBytes = 32000)
    {
        var path = Path.Combine(Path.GetTempPath(), "classnote_cleanup_" + Guid.NewGuid().ToString("N") + ".wav");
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

    private (Guid Id, string AudioPath) SeedWithAudio()
    {
        var id = _repo.CreateSession("英语", null);
        _repo.EndSession(id, 2400);
        var audio = WriteWav();
        _repo.SetSessionAudioTracks(id, audio, null);
        return (id, audio);
    }

    private static NoteProcessor BuildProcessor(ILlmService llm, ISttService stt,
        ISubjectDetector? subjectDetector = null)
        => new(stt, Mock.Of<IOcrService>(), llm, assembler: null, ocrQueue: null,
            settingsProvider: OcrSettings, subjectDetector: subjectDetector);

    private static Mock<ILlmService> SuccessfulLlm()
    {
        var llm = new Mock<ILlmService>();
        llm.Setup(l => l.GenerateNoteAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IProgress<string>>(), It.IsAny<TranscriptTimeline?>(), It.IsAny<IReadOnlyList<NoteImage>>()))
           .ReturnsAsync(new NoteGenerationResult("# 英语 课堂笔记\n- 内容", 1, 0, 0));
        return llm;
    }

    [Fact]
    public async Task NoteSucceeded_DeletesAudioScreenshotsAndTranscript()
    {
        var (id, audio) = SeedWithAudio();
        _repo.SaveTranscriptChunk(id, RecordingAudioSource.Microphone, 0, 0, "已算好的转写块");

        var stt = new Mock<ISttService>();
        stt.Setup(s => s.TranscribeAsync(It.IsAny<string>(), It.IsAny<IProgress<string>>()))
           .ReturnsAsync("这是一段真实转写文本，长度足够作为素材");

        var processor = BuildProcessor(SuccessfulLlm().Object, stt.Object);
        await processor.ProcessAsync(id, new RecordingAudio(new[]
        {
            new RecordingAudioFile(RecordingAudioSource.Microphone, audio),
        }));

        Assert.False(File.Exists(audio));                              // 录音已删
        var (micPath, _) = _repo.GetSessionAudioTracks(id);
        Assert.True(string.IsNullOrEmpty(micPath));                    // 路径也置空
        Assert.NotNull(_repo.GetNote(id));                              // 笔记在
        Assert.Equal("completed", _repo.GetSession(id)!.Status);
        Assert.Equal(0, _repo.GetNoteRetryAttempts(id));                // 成功后不留重试登记
    }

    [Fact]
    public async Task NoteFailed_KeepsMaterialAndSchedulesRetry()
    {
        var (id, audio) = SeedWithAudio();

        var stt = new Mock<ISttService>();
        stt.Setup(s => s.TranscribeAsync(It.IsAny<string>(), It.IsAny<IProgress<string>>()))
           .ReturnsAsync("转写正常，但下面 LLM 会失败");

        var llm = new Mock<ILlmService>();
        llm.Setup(l => l.GenerateNoteAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IProgress<string>>(), It.IsAny<TranscriptTimeline?>(), It.IsAny<IReadOnlyList<NoteImage>>()))
           .ThrowsAsync(new InvalidOperationException("模拟 LLM 故障"));

        var processor = BuildProcessor(llm.Object, stt.Object);
        await processor.ProcessAsync(id, new RecordingAudio(new[]
        {
            new RecordingAudioFile(RecordingAudioSource.Microphone, audio),
        }));

        // 失败：原料必须留着（音频是唯一能补救的素材），并进入自动重试队列
        Assert.True(File.Exists(audio));
        Assert.True(_repo.HasSessionMaterial(id));
        Assert.Equal("note_failed", _repo.GetSession(id)!.Status);
        Assert.Equal(1, _repo.GetNoteRetryAttempts(id));
        Assert.Contains(_repo.ListDueNoteRetries(DateTime.UtcNow.AddHours(1), NoteRetryPolicy.MaxAttempts),
            c => c.Id == id);

        try { File.Delete(audio); } catch { }
    }

    [Fact]
    public async Task TranscriptionFailed_KeepsAudioAndSchedulesRetry()
    {
        var (id, audio) = SeedWithAudio();

        var stt = new Mock<ISttService>();
        stt.Setup(s => s.TranscribeAsync(It.IsAny<string>(), It.IsAny<IProgress<string>>()))
           .ThrowsAsync(new InvalidOperationException("模拟语音识别模型缺失"));

        // 转写失败时不该调用 LLM（没有素材可整理）
        var llm = new Mock<ILlmService>(MockBehavior.Strict);

        var processor = BuildProcessor(llm.Object, stt.Object);
        await processor.ProcessAsync(id, new RecordingAudio(new[]
        {
            new RecordingAudioFile(RecordingAudioSource.Microphone, audio),
        }));

        // 音频必须留着（这是唯一的补救素材），并且会被自动重试
        Assert.True(File.Exists(audio));
        Assert.Equal("note_failed", _repo.GetSession(id)!.Status);
        Assert.Equal(1, _repo.GetNoteRetryAttempts(id));

        try { File.Delete(audio); } catch { }
    }

    [Fact]
    public async Task PendingSubject_IsDetectedAndWrittenBack()
    {
        // 课表不填科目：会话先挂「待识别」，管线用素材判出科目并回写
        var id = _repo.CreateSession(SubjectCatalog.Pending, null);
        _repo.EndSession(id, 2400);
        _repo.SaveTranscriptChunk(id, RecordingAudioSource.Microphone, 0, 0,
            "今天我们讲一元二次方程的判别式");

        string? courseSeenByLlm = null;
        var llm = new Mock<ILlmService>();
        llm.Setup(l => l.GenerateNoteAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<IProgress<string>>(), It.IsAny<TranscriptTimeline?>(), It.IsAny<IReadOnlyList<NoteImage>>()))
           .Callback<string, string, string, IProgress<string>?, TranscriptTimeline?, IReadOnlyList<NoteImage>?>(
               (course, _, _, _, _, _) => courseSeenByLlm = course)
           .ReturnsAsync(new NoteGenerationResult("# 数学 课堂笔记\n- 判别式", 1, 0, 0));

        var detector = new Mock<ISubjectDetector>();
        detector.Setup(d => d.DetectAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync("数学");

        await BuildProcessor(llm.Object, Mock.Of<ISttService>(), detector.Object)
            .RegenerateAsync(id);

        Assert.Equal("数学", _repo.GetSession(id)!.Course);   // 科目已回写
        Assert.Equal("数学", courseSeenByLlm);                // 笔记提示词也用的是判出来的科目

        // 成功后原料清理（这节课只有转写块）
        Assert.Empty(_repo.ListStoredTranscripts(id));
    }

    [Fact]
    public async Task PendingSubject_UnchangedWhenDetectorGivesUp()
    {
        var id = _repo.CreateSession(SubjectCatalog.Pending, null);
        _repo.EndSession(id, 2400);
        _repo.SaveTranscriptChunk(id, RecordingAudioSource.Microphone, 0, 0, "听不清在讲什么");

        var llm = SuccessfulLlm();
        var detector = new Mock<ISubjectDetector>();
        detector.Setup(d => d.DetectAsync(It.IsAny<string>(), It.IsAny<string>()))
                .ReturnsAsync((string?)null);

        await BuildProcessor(llm.Object, Mock.Of<ISttService>(), detector.Object)
            .RegenerateAsync(id);

        // 判不出来就保留占位名，不能瞎猜一个学科
        Assert.Equal(SubjectCatalog.Pending, _repo.GetSession(id)!.Course);
    }
}
