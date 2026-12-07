using System;
using System.IO;
using System.Linq;
using ClassNote.Models;
using ClassNote.Services;
using Xunit;

namespace ClassNote.Tests.Services;

/// <summary>
/// 课表的持久化（v1.2：**只有星期 + 时间段**，不再有科目与备注）。
/// 老库里的 course / title 列保留但不参与读写——升级后不能因为"少了两列"就丢课表。
/// </summary>
[Collection("localrepository")]
public class ScheduleRepositoryTests : IDisposable
{
    private readonly string _dbPath;
    private readonly LocalRepository _repo;
    private readonly LocalRepository _previousInstance;

    public ScheduleRepositoryTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), "classnote_schedule_" + Guid.NewGuid().ToString("N") + ".db");
        _previousInstance = LocalRepository.RedirectTo(_dbPath);
        _repo = LocalRepository.Instance;
    }

    public void Dispose()
    {
        // 还原**原来的实例**（而不是重新指向真实库：那会顺带对用户真实库再跑一遍启动迁移）
        LocalRepository.Restore(_previousInstance);
        try { File.Delete(_dbPath); } catch { }
    }

    [Fact]
    public void RoundTrip_KeepsSlotsOnly()
    {
        var first = new ScheduleEntry
        {
            Id = Guid.NewGuid(), WeekdayIndex = 0, StartMin = 8 * 60, EndMin = 8 * 60 + 45,
        };
        var second = new ScheduleEntry
        {
            Id = Guid.NewGuid(), WeekdayIndex = 2, StartMin = 14 * 60, EndMin = 15 * 60 + 30, Enabled = false,
        };

        _repo.ReplaceScheduleEntries(new[] { first, second });
        var loaded = _repo.ListScheduleEntries();

        Assert.Equal(2, loaded.Count);
        var a = loaded.Single(e => e.Id == first.Id);
        Assert.Equal(0, a.WeekdayIndex);
        Assert.Equal(8 * 60, a.StartMin);
        Assert.Equal(8 * 60 + 45, a.EndMin);
        Assert.True(a.Enabled);

        var b = loaded.Single(e => e.Id == second.Id);
        Assert.Equal(2, b.WeekdayIndex);
        Assert.False(b.Enabled);
        Assert.Equal("14:00–15:30", b.TimeRange);
        Assert.Equal("周三 14:00–15:30", b.Describe());
    }

    [Fact]
    public void Replace_IsFullOverwrite()
    {
        _repo.ReplaceScheduleEntries(new[]
        {
            new ScheduleEntry { WeekdayIndex = 0, StartMin = 8 * 60, EndMin = 9 * 60 },
        });
        _repo.ReplaceScheduleEntries(Array.Empty<ScheduleEntry>());

        Assert.Empty(_repo.ListScheduleEntries());
    }

    [Fact]
    public void Describe_FormatsTimeRange()
    {
        var entry = new ScheduleEntry { WeekdayIndex = 4, StartMin = 13 * 60 + 5, EndMin = 14 * 60 };

        Assert.Equal("13:05–14:00", entry.TimeRange);
        Assert.Equal("周五 13:05–14:00", entry.Describe());
        Assert.Equal("周五 13:05–14:00", entry.ToString());
    }
}
