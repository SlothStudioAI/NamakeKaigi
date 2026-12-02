using System.IO;
using NamakeKaigi.Models;
using NamakeKaigi.Services;
using NamakeKaigi.ViewModels;

namespace NamakeKaigi.Tests;

/// <summary>メイン画面ヘッダー中央の「1日の自動実行タイムライン」の試験。</summary>
public class ScheduleTimelineViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "namake_timeline_" + Guid.NewGuid().ToString("N"));
    private DateTime _now = DateTime.Parse("2026-11-22 09:00:00");

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private ScheduleViewModel CreateSchedule(params ScheduledJob[] jobs)
    {
        var rooms = new MeetingRooms(() => new MainViewModel(() => new FakeSession
        {
            Script = _ => new[] { new ChatProgress(Participants.ClaudeId, ChatProgressKind.Done, "ok") },
        }), 3, 3);
        var store = new ScheduleStore(Path.Combine(_dir, "schedule.json"));
        store.Save(new ScheduleFile(jobs, GraceMinutes: 5));
        return new ScheduleViewModel(rooms, store, () => _now);
    }

    [Fact]
    public void Refresh_予定と時間線の比率が正しく計算される()
    {
        var j1 = new ScheduledJob("j1", "朝KPI", "0 6 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true);
        var j2 = new ScheduledJob("j2", "夜棚卸し", "0 18 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true);
        var jOff = new ScheduledJob("joff", "停止中", "0 12 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false);
        var schedule = CreateSchedule(j1, j2, jOff);

        var timeline = new ScheduleTimelineViewModel(schedule, () => _now);

        Assert.Equal(2, timeline.Dots.Count);
        Assert.Equal("09:00", timeline.NowText);
        Assert.Equal(9.0 / 24.0, timeline.NowRatio, 3);
        Assert.Equal(0.25, timeline.Dots[0].Ratio, 3);
        Assert.Equal(0.75, timeline.Dots[1].Ratio, 3);
        Assert.All(timeline.Dots, d => Assert.Equal(TimelineDotStatus.Scheduled, d.Status));
    }

    [Fact]
    public async Task Refresh_実行完了とHITL確認待ちがタイムラインに反映される()
    {
        var j1 = new ScheduledJob("j1", "台本作成", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true,
            Group: "動画制作", NextJobId: "j2", DelayMinutes: 5, RequireApproval: true);
        var j2 = new ScheduledJob("j2", "台本査読", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true,
            Group: "動画制作");
        var schedule = CreateSchedule(j1, j2);
        schedule.SaveGroupConfig(new ScheduleGroupConfig("動画制作", "", "j1", false));
        var timeline = new ScheduleTimelineViewModel(schedule, () => _now);

        _now = DateTime.Parse("2026-11-22 10:00:00");
        await schedule.RunGroupAsync(j1, "動画制作", 0, 2);

        Assert.Contains(timeline.Dots, d => d.JobId == "j1" && d.Status == TimelineDotStatus.Completed);
        Assert.Contains(timeline.Dots, d => d.JobId == "j1" && d.Status == TimelineDotStatus.WaitingApproval);

        _now = DateTime.Parse("2026-11-22 10:02:00");
        Assert.True(schedule.ApproveJob("j1"));

        Assert.Contains(timeline.Dots, d => d.JobId == "j2" && d.Status == TimelineDotStatus.Scheduled && d.Time == DateTime.Parse("2026-11-22 10:07:00"));
    }

    [Fact]
    public void ScrubTo_時間線を動かすと時刻と近い予定の説明が出て_ClearScrubで戻る()
    {
        var j1 = new ScheduledJob("j1", "昼チェック", "0 12 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true);
        var schedule = CreateSchedule(j1);
        var timeline = new ScheduleTimelineViewModel(schedule, () => _now);

        timeline.ScrubTo(0.5); // 12:00
        Assert.True(timeline.IsScrubbing);
        Assert.Contains("12:00", timeline.ScrubText);
        Assert.Contains("昼チェック", timeline.ScrubText);

        timeline.ClearScrub();
        Assert.False(timeline.IsScrubbing);
        Assert.Equal("", timeline.ScrubText);
    }
}
