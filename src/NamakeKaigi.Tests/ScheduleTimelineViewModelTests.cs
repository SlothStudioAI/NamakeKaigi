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

    [Fact]
    public void FindNearestDot_クリック位置に近い点だけを拾える()
    {
        var j1 = new ScheduledJob("j1", "昼チェック", "0 12 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true);
        var schedule = CreateSchedule(j1);
        var timeline = new ScheduleTimelineViewModel(schedule, () => _now);

        Assert.Equal("j1", timeline.FindNearestDot(0.505)?.JobId);
        Assert.Null(timeline.FindNearestDot(0.10));
    }

    [Fact]
    public void ResolveAutoRunDeskIndex_並び順が変わっても選択中JobIdを追従する()
    {
        var entries = new List<TimelineDot>
        {
            new("job-wait", "承認待ちジョブ", "", _now, TimelineDotStatus.WaitingApproval, "承認待ち"),
            new("job-run", "実行中ジョブ", "", _now, TimelineDotStatus.Running, "実行中"),
        };

        // 先頭に別ジョブが割り込んでも、選択していた job-run (元インデックス0→新インデックス1) を維持する
        var idx = NamakeKaigi.Views.MainWindow.ResolveAutoRunDeskIndex(entries, "job-run", 0);
        Assert.Equal(1, idx);

        // 選択中ジョブが消えた場合は範囲内に丸める
        var missingIdx = NamakeKaigi.Views.MainWindow.ResolveAutoRunDeskIndex(entries, "job-gone", 5);
        Assert.Equal(0, missingIdx);
    }

    [Fact]
    public void DetailEntry_同値更新では通知せず本文変化時だけPropertyChangedを出す()
    {
        var entry = new NamakeKaigi.Views.ScheduleDotDetailWindow.DetailEntry("Claude", "12:00", "初期");
        var changed = new List<string?>();
        entry.PropertyChanged += (_, e) => changed.Add(e.PropertyName);

        entry.Update("Claude", "12:00", "初期");
        Assert.Empty(changed);

        entry.Update("Claude", "12:00", "追記後");
        Assert.Equal(new[] { nameof(NamakeKaigi.Views.ScheduleDotDetailWindow.DetailEntry.Body) }, changed);
    }

    [Fact]
    public async Task MoveDay_前日へ戻すとその日の履歴だけが表示され今日より先には進めない()
    {
        var j1 = new ScheduledJob("j1", "朝タスク", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true, Group: "テスト");
        var j2 = new ScheduledJob("j2", "夜タスク", "0 18 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true);
        var schedule = CreateSchedule(j1, j2);
        schedule.SaveGroupConfig(new ScheduleGroupConfig("テスト", "", "j1", false));
        var timeline = new ScheduleTimelineViewModel(schedule, () => _now);

        // 2026-11-22 09:00 で j1 を1件実行して履歴を残す
        await schedule.RunGroupAsync(j1, "テスト", 0, 1);

        // 翌日 2026-11-23 09:00 へ進めた想定にする
        _now = DateTime.Parse("2026-11-23 09:00:00");
        timeline.Refresh();
        Assert.True(timeline.IsToday);
        Assert.False(timeline.CanMoveNext);
        Assert.Single(timeline.Dots); // 今日の j2(18:00予定) だけ
        Assert.Equal("j2", timeline.Dots[0].JobId);

        // 前日(2026-11-22)へ戻すと、前日の実行履歴(j1)だけが表示され、予定は出ない
        timeline.MoveDay(-1);
        Assert.False(timeline.IsToday);
        Assert.True(timeline.CanMoveNext);
        Assert.Equal(DateTime.Parse("2026-11-22"), timeline.DisplayDate);
        Assert.Single(timeline.Dots);
        Assert.Equal("j1", timeline.Dots[0].JobId);
        Assert.Equal(TimelineDotStatus.Completed, timeline.Dots[0].Status);

        // 今日より先へは進めない
        timeline.MoveDay(5);
        Assert.True(timeline.IsToday);
        Assert.False(timeline.CanMoveNext);
    }

    [Fact]
    public void FindNearbyDots_密集した複数の点をすべて拾える()
    {
        var j1 = new ScheduledJob("j1", "処理1", "44 5 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true);
        var j2 = new ScheduledJob("j2", "処理2", "45 5 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true);
        var j3 = new ScheduledJob("j3", "夜処理", "0 20 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true);
        var schedule = CreateSchedule(j1, j2, j3);
        var timeline = new ScheduleTimelineViewModel(schedule, () => _now);

        var nearby = timeline.FindNearbyDots((5 * 60 + 44.5) / 1440.0);
        Assert.Equal(2, nearby.Count);
        Assert.Contains(nearby, d => d.JobId == "j1");
        Assert.Contains(nearby, d => d.JobId == "j2");
    }
}
