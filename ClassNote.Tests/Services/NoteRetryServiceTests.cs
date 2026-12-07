using System;
using System.IO;
using System.Threading.Tasks;
using ClassNote.Services;
using Xunit;

namespace ClassNote.Tests.Services;

/// <summary>
/// 笔记自动重试服务：没配 Key 不打网络、上课时让路、没有原料的课直接放弃。
/// 「软件要主动重新生成笔记」就是靠这条链路，必须锁住这几个前置条件，
/// 否则会出现"半夜反复打接口"或"上课时抢 CPU"。
/// </summary>
[Collection("localrepository")]
public class NoteRetryServiceTests : IDisposable
{
    private readonly string _dbPath;
    private readonly LocalRepository _repo;
    private readonly LocalRepository _previousInstance;

    public NoteRetryServiceTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "classnote_retry_" + Guid.NewGuid().ToString("N") + ".db");
        _previousInstance = LocalRepository.RedirectTo(_dbPath);
        _repo = LocalRepository.Instance;
    }

    public void Dispose()
    {
        // 还原**原来的实例**（而不是重新指向真实库：那会顺带对用户真实库再跑一遍启动迁移）
        LocalRepository.Restore(_previousInstance);
        try { File.Delete(_dbPath); } catch { }
    }

    /// <summary>记录"管线被调用了几次"的假管线。</summary>
    private sealed class CountingProcessor : INoteProcessor
    {
        public int Calls;
        public Task ProcessAsync(Guid sessionId, RecordingAudio? audio, IProgress<string>? progress = null)
        {
            Calls++;
            return Task.CompletedTask;
        }
        public Task RegenerateAsync(Guid sessionId, IProgress<string>? progress = null)
            => ProcessAsync(sessionId, null, progress);
    }

    private Guid SeedFailedSessionWithAudio()
    {
        var id = _repo.CreateSession(SubjectCatalog.Pending, null);
        _repo.EndSession(id, 2400);
        _repo.UpdateSessionStatus(id, "note_failed");
        var audio = Path.Combine(Path.GetTempPath(), "classnote_retry_" + Guid.NewGuid().ToString("N") + ".wav");
        File.WriteAllBytes(audio, new byte[64]);
        _repo.SetSessionAudioTracks(id, audio, null);
        return id;
    }

    private NoteRetryService Build(INoteProcessor processor, bool hasKey = true, bool recording = false)
        => new(() => processor, () => hasKey, () => recording, _repo);

    [Fact]
    public async Task NoApiKey_DoesNotRunAnything()
    {
        var id = SeedFailedSessionWithAudio();
        var processor = new CountingProcessor();

        int processed = await Build(processor, hasKey: false).RunOnceAsync();

        Assert.Equal(0, processed);
        Assert.Equal(0, processor.Calls);
        Assert.Equal(1, _repo.CountSessionsAwaitingNoteRetry());   // 仍然等着，没被烧掉
    }

    [Fact]
    public async Task RecordingInProgress_DoesNotRunAnything()
    {
        SeedFailedSessionWithAudio();
        var processor = new CountingProcessor();

        int processed = await Build(processor, recording: true).RunOnceAsync();

        Assert.Equal(0, processed);
        Assert.Equal(0, processor.Calls);
    }

    [Fact]
    public async Task DueSessionWithMaterial_RunsPipeline()
    {
        var id = SeedFailedSessionWithAudio();
        var processor = new CountingProcessor();

        // 假管线不改变状态，相当于"重试后仍失败"——只要它真的被调用过即可
        await Build(processor).RunOnceAsync();

        Assert.Equal(1, processor.Calls);
        Assert.True(_repo.HasSessionMaterial(id));
    }

    [Fact]
    public async Task SessionWithoutMaterial_IsAbandonedInsteadOfRetried()
    {
        var id = _repo.CreateSession("数学", null);
        _repo.EndSession(id, 2400);
        _repo.UpdateSessionStatus(id, "note_failed");
        var processor = new CountingProcessor();

        await Build(processor).RunOnceAsync();

        Assert.Equal(0, processor.Calls);
        Assert.Equal(0, _repo.CountSessionsAwaitingNoteRetry());   // 不再每分钟扫它
        Assert.Empty(_repo.ListDueNoteRetries(DateTime.UtcNow.AddDays(1), NoteRetryPolicy.MaxAttempts));
        // 补不出来了就落到终态"失败"，别让主页永远挂着"笔记待重试"
        Assert.Equal("failed", _repo.GetSession(id)!.Status);
    }

    [Fact]
    public async Task NothingDue_IsNoOp()
    {
        var processor = new CountingProcessor();

        Assert.Equal(0, await Build(processor).RunOnceAsync());
        Assert.Equal(0, processor.Calls);
    }

    [Fact]
    public async Task PurgeLeftoverMaterialInBackground_Completes()
    {
        // 只是确认后台入口不会抛异常（真实清理语义见 MaterialLifecycleTests）
        await NoteRetryService.PurgeLeftoverMaterialInBackgroundAsync(_repo);
    }
}
