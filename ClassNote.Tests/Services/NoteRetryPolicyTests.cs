using System;
using ClassNote.Services;
using Xunit;

namespace ClassNote.Tests.Services;

/// <summary>
/// 笔记失败重试的节奏与"能不能删原料"的判定。
/// 这两条直接决定：失败的课会不会被自动补上、成功了磁盘会不会被原料吃满。
/// </summary>
public class NoteRetryPolicyTests
{
    [Fact]
    public void DelayAfter_GrowsAndThenCaps()
    {
        Assert.Equal(TimeSpan.FromMinutes(3), NoteRetryPolicy.DelayAfter(1));
        Assert.Equal(TimeSpan.FromMinutes(10), NoteRetryPolicy.DelayAfter(2));
        Assert.Equal(TimeSpan.FromMinutes(30), NoteRetryPolicy.DelayAfter(3));
        Assert.Equal(TimeSpan.FromHours(2), NoteRetryPolicy.DelayAfter(4));
        Assert.Equal(TimeSpan.FromHours(4), NoteRetryPolicy.DelayAfter(5));
        Assert.Equal(TimeSpan.FromHours(8), NoteRetryPolicy.DelayAfter(6));
        Assert.Equal(TimeSpan.FromHours(8), NoteRetryPolicy.DelayAfter(50));   // 封顶
    }

    [Fact]
    public void DelayAfter_IsMonotonic()
    {
        var previous = TimeSpan.Zero;
        for (int i = 1; i <= NoteRetryPolicy.MaxAttempts + 2; i++)
        {
            var delay = NoteRetryPolicy.DelayAfter(i);
            Assert.True(delay >= previous, $"第 {i} 次的退避时长不应小于上一次");
            previous = delay;
        }
    }

    [Fact]
    public void CanRetry_StopsAtMaxAttempts()
    {
        Assert.True(NoteRetryPolicy.CanRetry(0));
        Assert.True(NoteRetryPolicy.CanRetry(NoteRetryPolicy.MaxAttempts - 1));
        Assert.False(NoteRetryPolicy.CanRetry(NoteRetryPolicy.MaxAttempts));
        Assert.False(NoteRetryPolicy.CanRetry(NoteRetryPolicy.MaxAttempts + 1));
    }

    [Fact]
    public void CanPurgeMaterial_RequiresSuccessfulNote()
    {
        Assert.True(NoteRetryPolicy.CanPurgeMaterial(
            noteGenerated: true, audioHadSamples: true, transcriptPresent: true));
        Assert.False(NoteRetryPolicy.CanPurgeMaterial(
            noteGenerated: false, audioHadSamples: true, transcriptPresent: true));
    }

    [Fact]
    public void CanPurgeMaterial_KeepsAudioWhenSpeechWasNotTranscribed()
    {
        // 有音频却一个字都没转出来 → 讲课内容全丢了，音频必须留着等重试
        Assert.False(NoteRetryPolicy.CanPurgeMaterial(
            noteGenerated: true, audioHadSamples: true, transcriptPresent: false));
    }

    [Fact]
    public void CanPurgeMaterial_AllowsPurgingPureSlidesLesson()
    {
        // 只放课件、没有音频的课：笔记来自截图，本来就没什么可保留的原料
        Assert.True(NoteRetryPolicy.CanPurgeMaterial(
            noteGenerated: true, audioHadSamples: false, transcriptPresent: false));
    }
}
