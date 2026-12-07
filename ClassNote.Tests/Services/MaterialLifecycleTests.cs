using System;
using System.IO;
using System.Linq;
using ClassNote.Services;
using Xunit;

namespace ClassNote.Tests.Services;

/// <summary>
/// v1.2 原料清理：**笔记生成成功就立刻删掉录音 / 截图 / 转写**（不再按天数留存），
/// 只保留笔记本身；同时覆盖自动重试的登记/查询/放弃与"重试到期的挑人规则"。
///
/// 这些语义直接决定"用户会不会丢课"或"磁盘会不会被原料吃满"，
/// 必须和 NoteRetryPolicy 一起有回归测试。
/// </summary>
[Collection("localrepository")]
public class MaterialLifecycleTests : IDisposable
{
    private readonly string _dbPath;
    private readonly LocalRepository _repo;
    private readonly LocalRepository _previousInstance;
    private readonly string _screenshotRoot;

    public MaterialLifecycleTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "classnote_material_" + Guid.NewGuid().ToString("N") + ".db");
        // RedirectTo 返回被替换掉的旧实例：收尾要还原它，而不是重新指向真实库
        _previousInstance = LocalRepository.RedirectTo(_dbPath);
        _repo = LocalRepository.Instance;

        // 截图目录指到唯一临时目录：既不污染用户真实截图目录，断言也能算出确切路径
        _repo.ScreenshotRoot = Path.Combine(
            Path.GetTempPath(), "classnote_material_shots_" + Guid.NewGuid().ToString("N"));
        _screenshotRoot = _repo.ScreenshotRoot;
    }

    public void Dispose()
    {
        LocalRepository.Restore(_previousInstance);
        try { Directory.Delete(_screenshotRoot, recursive: true); } catch { /* 临时目录删不掉不影响结论 */ }
        try { File.Delete(_dbPath); } catch { /* 临时库删不掉不影响结论 */ }
    }

    private static string CreateAudioFile()
    {
        var path = Path.Combine(Path.GetTempPath(), "classnote_material_audio_" + Guid.NewGuid().ToString("N") + ".wav");
        File.WriteAllBytes(path, new byte[2048]);
        return path;
    }

    /// <summary>造一个"原料齐全"的会话：录音（两路）+ 转写块 + 截图（文件与行）+ 笔记。</summary>
    private (Guid Id, string Mic, string Sys, string ShotsDir) SeedSession(string status = "completed")
    {
        var id = _repo.CreateSession("数学", "第 3 讲");
        _repo.EndSession(id, 2400);
        _repo.UpdateSessionStatus(id, status);

        var mic = CreateAudioFile();
        var sys = CreateAudioFile();
        _repo.SetSessionAudioTracks(id, mic, sys);

        _repo.SaveTranscriptChunk(id, RecordingAudioSource.Microphone, 0, 0, "第一块转写");
        _repo.SaveTranscriptChunk(id, RecordingAudioSource.Microphone, 1, 30, "第二块转写");

        _repo.SaveScreenshot(id, seqNo: 1, timestamp: 10, type: "new_slide", imageData: new byte[1024], url: null);
        var shotsDir = Path.Combine(_repo.ScreenshotRoot, id.ToString());

        _repo.SaveNote(new ClassNote.Models.Note
        {
            SessionId = id,
            Title = "第 3 讲",
            ContentMarkdown = "# 数学 课堂笔记\n- 内容",
        });

        return (id, mic, sys, shotsDir);
    }

    [Fact]
    public void PurgeSessionMaterial_RemovesAudioScreenshotsAndTranscript_KeepsNote()
    {
        var (id, mic, sys, shotsDir) = SeedSession();

        var result = _repo.PurgeSessionMaterial(id);

        Assert.True(result.FilesDeleted >= 2);                 // 两路录音（+ 截图）
        Assert.False(File.Exists(mic));
        Assert.False(File.Exists(sys));
        Assert.False(Directory.Exists(shotsDir));
        Assert.Empty(_repo.ListScreenshotsDetailed(id));
        Assert.Empty(_repo.ListStoredTranscripts(id));
        Assert.False(_repo.HasSessionMaterial(id));

        // 笔记与会话本身必须还在：用户仍然能看/导出这节课
        Assert.NotNull(_repo.GetNote(id));
        Assert.NotNull(_repo.GetSession(id));
        Assert.Equal("completed", _repo.GetSession(id)!.Status);
    }

    [Fact]
    public void HasSessionMaterial_TrueWhenAnyRawMaterialRemains()
    {
        var (id, _, _, _) = SeedSession();
        Assert.True(_repo.HasSessionMaterial(id));

        _repo.PurgeSessionMaterial(id);
        Assert.False(_repo.HasSessionMaterial(id));
    }

    [Fact]
    public void PurgeSessionMaterial_IsIdempotent()
    {
        var (id, _, _, _) = SeedSession();
        _repo.PurgeSessionMaterial(id);

        var again = _repo.PurgeSessionMaterial(id);

        Assert.Equal(0, again.FilesDeleted);
        Assert.NotNull(_repo.GetNote(id));
    }

    [Fact]
    public void PurgeLeftoverMaterial_OnlyTouchesCompletedSessions()
    {
        var (completedId, completedMic, _, _) = SeedSession("completed");
        var (pendingId, pendingMic, _, _) = SeedSession("note_failed");

        int purged = _repo.PurgeLeftoverMaterialOfCompletedSessions();

        Assert.Equal(1, purged);
        Assert.False(File.Exists(completedMic));      // 已完成：原料清掉
        Assert.True(File.Exists(pendingMic));         // 待重试：原料必须留着
        Assert.NotNull(_repo.GetSession(pendingId));
        Assert.True(_repo.HasSessionMaterial(pendingId));
        Assert.False(_repo.HasSessionMaterial(completedId));
    }

    [Fact]
    public void DeleteSession_RemovesBothAudioTracksAndEverythingElse()
    {
        var (id, mic, sys, shotsDir) = SeedSession("note_failed");

        _repo.DeleteSession(id);

        // 回归：旧实现只删 audio_path（麦克风那一路），系统声音那一路永远残留
        Assert.False(File.Exists(mic));
        Assert.False(File.Exists(sys));
        Assert.False(Directory.Exists(shotsDir));
        Assert.Null(_repo.GetSession(id));
        Assert.Null(_repo.GetNote(id));
    }

    // ── 启动兜底：别把"等我重试"洗成 hard failed ────────────────

    [Fact]
    public void RecoverStaleSessions_DoesNotWipeNoteFailedState()
    {
        var id = _repo.CreateSession(SubjectCatalog.Pending, null);
        _repo.EndSession(id, 2400);
        _repo.UpdateSessionStatus(id, "note_failed");

        // 负数阈值 = 截止时刻在未来 → 库里所有会话都算"停留过久"，等价于最严格的启动扫描
        _repo.RecoverStaleSessions(staleAfterSeconds: -3600);

        // note_failed 是"原料已保留、软件还会自己再试"的主动等待态，不是崩溃残留：
        // 被洗成 failed 后主页徽标会从「笔记待重试」变成「失败」，用户以为软件放弃了
        Assert.Equal("note_failed", _repo.GetSession(id)!.Status);
    }

    [Fact]
    public void RecoverStaleSessions_StillMarksCrashedRecordingAsFailed()
    {
        var id = _repo.CreateSession("数学", null);   // status = 'recording'，模拟进程中途退出

        _repo.RecoverStaleSessions(staleAfterSeconds: -3600);

        Assert.Equal("failed", _repo.GetSession(id)!.Status);
    }

    // ── 自动重试的登记 / 查询 ────────────────────────────────

    [Fact]
    public void NoteRetry_IsDueImmediately_WhenNoNextAttemptRecorded()
    {
        var id = _repo.CreateSession("数学", null);
        _repo.EndSession(id, 2400);
        _repo.UpdateSessionStatus(id, "note_failed");

        var due = _repo.ListDueNoteRetries(DateTime.UtcNow, NoteRetryPolicy.MaxAttempts);

        Assert.Contains(due, c => c.Id == id);
    }

    [Fact]
    public void NoteRetry_NotDueBeforeScheduledTime()
    {
        var id = _repo.CreateSession("数学", null);
        _repo.EndSession(id, 2400);
        _repo.UpdateSessionStatus(id, "note_failed");
        _repo.ScheduleNoteRetry(id, 1, DateTime.UtcNow.AddMinutes(10));

        Assert.Empty(_repo.ListDueNoteRetries(DateTime.UtcNow, NoteRetryPolicy.MaxAttempts));
        Assert.Single(_repo.ListDueNoteRetries(DateTime.UtcNow.AddMinutes(11), NoteRetryPolicy.MaxAttempts));
    }

    [Fact]
    public void NoteRetry_StopsAfterMaxAttempts()
    {
        var id = _repo.CreateSession("数学", null);
        _repo.EndSession(id, 2400);
        _repo.UpdateSessionStatus(id, "note_failed");
        _repo.AbandonNoteRetry(id, NoteRetryPolicy.MaxAttempts);

        Assert.Empty(_repo.ListDueNoteRetries(DateTime.UtcNow.AddDays(30), NoteRetryPolicy.MaxAttempts));
        Assert.Equal(0, _repo.CountSessionsAwaitingNoteRetry());
    }

    [Fact]
    public void NoteRetry_RecordsAttemptCount_AndCanBeCleared()
    {
        var id = _repo.CreateSession("数学", null);
        _repo.EndSession(id, 2400);
        _repo.UpdateSessionStatus(id, "note_failed");

        _repo.ScheduleNoteRetry(id, 2, DateTime.UtcNow);
        Assert.Equal(2, _repo.GetNoteRetryAttempts(id));

        _repo.ClearNoteRetry(id);
        Assert.Equal(0, _repo.GetNoteRetryAttempts(id));
    }

    [Fact]
    public void UpdateSessionCourse_ReplacesPendingPlaceholder()
    {
        // 课表不填科目：会话先挂「待识别」，LLM 判出来之后回写
        var id = _repo.CreateSession(SubjectCatalog.Pending, null);
        _repo.EndSession(id, 2400);

        _repo.UpdateSessionCourse(id, "化学");

        Assert.Equal("化学", _repo.GetSession(id)!.Course);
        Assert.Equal("化学", _repo.ListSessions(20).First(s => s.Id == id).Course);
    }

    // ── 重试时重建音频（自动重试 / 手动重新生成都用它）────────

    [Fact]
    public void LoadRecordingAudio_PrefersArchivedCopy()
    {
        var id = _repo.CreateSession("数学", null);
        var archived = CreateAudioFile();
        _repo.SetSessionAudioTracks(id, archived, null);

        var audio = _repo.LoadRecordingAudio(id);

        Assert.NotNull(audio);
        Assert.Equal(archived, audio!.Files.Single().Path);
        Assert.Equal(RecordingAudioSource.Microphone, audio.Files.Single().Source);

        try { File.Delete(archived); } catch { }
    }

    [Fact]
    public void LoadRecordingAudio_FallsBackToTempOriginalForSingleTrack()
    {
        // 归档副本丢了，但 %TEMP% 里的原始录音还在（单路录音没有 _mic 后缀）
        var id = _repo.CreateSession("数学", null);
        var temp = Path.Combine(Path.GetTempPath(), $"classnote_{id}.wav");
        File.WriteAllBytes(temp, new byte[64]);

        var audio = _repo.LoadRecordingAudio(id);

        Assert.NotNull(audio);
        Assert.Equal(temp, audio!.Files.Single().Path);

        try { File.Delete(temp); } catch { }
    }

    [Fact]
    public void LoadRecordingAudio_FallsBackToTempOriginalForDualTrack()
    {
        var id = _repo.CreateSession("数学", null);
        var micTemp = Path.Combine(Path.GetTempPath(), $"classnote_{id}_mic.wav");
        var sysTemp = Path.Combine(Path.GetTempPath(), $"classnote_{id}_system.wav");
        File.WriteAllBytes(micTemp, new byte[64]);
        File.WriteAllBytes(sysTemp, new byte[64]);

        var audio = _repo.LoadRecordingAudio(id);

        Assert.NotNull(audio);
        Assert.Equal(2, audio!.Files.Count);
        Assert.Contains(audio.Files, f => f.Source == RecordingAudioSource.Microphone && f.Path == micTemp);
        Assert.Contains(audio.Files, f => f.Source == RecordingAudioSource.System && f.Path == sysTemp);

        try { File.Delete(micTemp); } catch { }
        try { File.Delete(sysTemp); } catch { }
    }

    [Fact]
    public void LoadRecordingAudio_ReturnsNullWithoutAnyAudio()
    {
        var id = _repo.CreateSession("数学", null);

        Assert.Null(_repo.LoadRecordingAudio(id));
    }
}
