using System.Collections.ObjectModel;
using NamakeKaigi.Models;

namespace NamakeKaigi.ViewModels;

/// <summary>1日タイムライン上の●の状態。</summary>
public enum TimelineDotStatus
{
    Scheduled,
    Running,
    WaitingApproval,
    Completed,
    Error,
    Skipped,
}

/// <summary>1日タイムライン上の1つの●。</summary>
/// <param name="JobId">予約の識別名</param>
/// <param name="JobName">予約の名前</param>
/// <param name="GroupName">グループ名(未設定なら「未分類」)</param>
/// <param name="Time">表示する時刻</param>
/// <param name="Status">状態</param>
/// <param name="Note">補足(エラー理由など)</param>
public sealed record TimelineDot(
    string JobId,
    string JobName,
    string GroupName,
    DateTime Time,
    TimelineDotStatus Status,
    string Note = "")
{
    /// <summary>0:00〜24:00 の中での位置(0.0〜1.0)。</summary>
    public double Ratio => Math.Clamp(Time.TimeOfDay.TotalMinutes / 1440.0, 0.0, 1.0);

    /// <summary>状態を表す短い言葉。</summary>
    public string StatusLabel => Status switch
    {
        TimelineDotStatus.Completed => "✔ 完了",
        TimelineDotStatus.Running => "▶ 実行中",
        TimelineDotStatus.WaitingApproval => "⏸ 確認待ち(HITL)",
        TimelineDotStatus.Error => "✖ エラー",
        TimelineDotStatus.Skipped => "– 見送り",
        _ => "● 予定",
    };

    /// <summary>マウスを乗せたときに出す説明。</summary>
    public string ToolTipText
    {
        get
        {
            var group = string.IsNullOrWhiteSpace(GroupName) ? "" : $"[{GroupName}] ";
            var note = string.IsNullOrWhiteSpace(Note) ? "" : $" ({Note})";
            return $"{Time:HH:mm} {group}{JobName} — {StatusLabel}{note}";
        }
    }
}

/// <summary>
/// メイン画面ヘッダー中央に出す「1日の自動実行タイムライン」の状態。
/// 履歴・実行中・HITL確認待ち・今日の予定を集めて、0:00〜24:00 の●一覧とフォーカス時刻を管理する。
/// </summary>
public sealed class ScheduleTimelineViewModel : ViewModelBase
{
    private readonly ScheduleViewModel _schedule;
    private readonly Func<DateTime> _clock;
    private double _nowRatio;
    private string _nowText = "";
    private double? _scrubRatio;
    private string _scrubText = "";

    /// <summary>タイムラインの状態を作る。</summary>
    /// <param name="schedule">自動実行の状態</param>
    /// <param name="clock">現在時刻を返す関数</param>
    public ScheduleTimelineViewModel(ScheduleViewModel schedule, Func<DateTime> clock)
    {
        _schedule = schedule;
        _clock = clock;
        _schedule.TimelineChanged += Refresh;
        Refresh();
    }

    /// <summary>今日1日の●一覧(時刻昇順)。</summary>
    public ObservableCollection<TimelineDot> Dots { get; } = new();

    /// <summary>現在時刻の位置(0.0〜1.0)。</summary>
    public double NowRatio
    {
        get => _nowRatio;
        private set => Set(ref _nowRatio, value);
    }

    /// <summary>現在時刻の文字列。</summary>
    public string NowText
    {
        get => _nowText;
        private set => Set(ref _nowText, value);
    }

    /// <summary>ユーザーが線で動かしているプレビュー時刻の位置(0.0〜1.0。動かしていなければnull)。</summary>
    public double? ScrubRatio
    {
        get => _scrubRatio;
        private set
        {
            if (Set(ref _scrubRatio, value)) Raise(nameof(IsScrubbing));
        }
    }

    /// <summary>プレビュー線を動かしている最中ならtrue。</summary>
    public bool IsScrubbing => _scrubRatio.HasValue;

    /// <summary>プレビュー線付近の時刻・直近タスクの説明。</summary>
    public string ScrubText
    {
        get => _scrubText;
        private set => Set(ref _scrubText, value);
    }

    /// <summary>時間線を指定比率(0.0〜1.0)へ動かし、その時刻と最も近い予定を案内文にする。</summary>
    /// <param name="ratio">0.0(00:00)〜1.0(24:00)の比率</param>
    public void ScrubTo(double ratio)
    {
        var clamped = Math.Clamp(ratio, 0.0, 1.0);
        ScrubRatio = clamped;
        var minutes = (int)Math.Round(clamped * 1440.0);
        if (minutes >= 1440) minutes = 1439;
        var target = _clock().Date.AddMinutes(minutes);
        var nearest = Dots
            .OrderBy(d => Math.Abs((d.Time - target).TotalMinutes))
            .FirstOrDefault();
        ScrubText = nearest is not null && Math.Abs((nearest.Time - target).TotalMinutes) <= 45
            ? $"{target:HH:mm} | {nearest.Time:HH:mm} {nearest.JobName} ({nearest.StatusLabel})"
            : $"{target:HH:mm}";
    }

    /// <summary>プレビュー線の操作を終えて、通常表示に戻す。</summary>
    public void ClearScrub()
    {
        ScrubRatio = null;
        ScrubText = "";
    }

    /// <summary>今日の●一覧と現在時刻の位置を作り直す。</summary>
    public void Refresh()
    {
        var now = _clock();
        var today = now.Date;
        var tomorrow = today.AddDays(1);
        NowRatio = Math.Clamp(now.TimeOfDay.TotalMinutes / 1440.0, 0.0, 1.0);
        NowText = now.ToString("HH:mm");

        var itemsById = _schedule.Items.ToDictionary(i => i.Job.Id, i => i);
        var dots = new List<TimelineDot>();
        var coveredKeys = new HashSet<string>();

        // 1. 今日すでに実行された履歴(完了・エラー・見送り)
        foreach (var h in _schedule.History)
        {
            var t = h.ScheduledAt;
            if (t < today || t >= tomorrow) continue;
            var group = itemsById.TryGetValue(h.JobId, out var item) ? item.GroupDisplayName : "";
            var status = h.Result switch
            {
                ScheduleRunRecord.Ok => TimelineDotStatus.Completed,
                ScheduleRunRecord.Error => TimelineDotStatus.Error,
                _ => TimelineDotStatus.Skipped,
            };
            dots.Add(new TimelineDot(h.JobId, h.JobName, group, t, status, h.Note));
            coveredKeys.Add(DotKey(h.JobId, t));
        }

        // 2. いま実行中の予約
        foreach (var item in _schedule.Items.Where(i => i.IsRunning))
        {
            var started = _schedule.GetRunningStartedAt(item.Job.Id) ?? now;
            if (started < today || started >= tomorrow) continue;
            dots.Add(new TimelineDot(item.Job.Id, item.Name, item.GroupDisplayName, started, TimelineDotStatus.Running));
            coveredKeys.Add(DotKey(item.Job.Id, started));
        }

        // 3. HITL 確認待ちの予約
        foreach (var approval in _schedule.WaitingApprovals)
        {
            if (approval.CompletedAt < today || approval.CompletedAt >= tomorrow) continue;
            var name = itemsById.TryGetValue(approval.JobId, out var item) ? item.Name : approval.JobId;
            var group = item is not null ? item.GroupDisplayName : "";
            dots.Add(new TimelineDot(approval.JobId, name, group, approval.CompletedAt, TimelineDotStatus.WaitingApproval, "承認待ち"));
        }

        // 4. 今日の残り予定(cron＋連鎖でセットされた1回限り予約。有効判定はGetScheduledTimesForDay側でグループ設定も加味する)
        foreach (var item in _schedule.Items)
        {
            foreach (var scheduled in _schedule.GetScheduledTimesForDay(item.Job, today))
            {
                if (coveredKeys.Contains(DotKey(item.Job.Id, scheduled))) continue;
                dots.Add(new TimelineDot(item.Job.Id, item.Name, item.GroupDisplayName, scheduled, TimelineDotStatus.Scheduled));
            }
        }

        Dots.Clear();
        foreach (var dot in dots.OrderBy(d => d.Time)) Dots.Add(dot);
    }

    private static string DotKey(string jobId, DateTime time) => $"{jobId}|{time:yyyyMMddHHmm}";
}
