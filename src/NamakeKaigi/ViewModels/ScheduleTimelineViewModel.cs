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
/// <param name="LogPath">会議ログファイルのパス(履歴・HITL用)</param>
public sealed record TimelineDot(
    string JobId,
    string JobName,
    string GroupName,
    DateTime Time,
    TimelineDotStatus Status,
    string Note = "",
    string? LogPath = null)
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
    private DateTime? _selectedDate;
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

    /// <summary>現在表示している日付(0:00基準)。</summary>
    public DateTime DisplayDate => (_selectedDate ?? _clock()).Date;

    /// <summary>今日を表示中ならtrue。</summary>
    public bool IsToday => DisplayDate == _clock().Date;

    /// <summary>翌日(今日方向)へ進めるならtrue。</summary>
    public bool CanMoveNext => DisplayDate < _clock().Date;

    /// <summary>表示対象日の●一覧(時刻昇順)。</summary>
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

    /// <summary>表示日付を前後に移動する(今日より未来には進めない)。</summary>
    /// <param name="delta">日数差(-1で前日、+1で翌日)</param>
    public void MoveDay(int delta)
    {
        var today = _clock().Date;
        var next = DisplayDate.AddDays(delta);
        if (next >= today)
            _selectedDate = null;
        else
            _selectedDate = next;
        ClearScrub();
        Refresh();
    }

    /// <summary>表示日付を今日に戻す。</summary>
    public void ResetToToday()
    {
        if (_selectedDate is null) return;
        _selectedDate = null;
        ClearScrub();
        Refresh();
    }

    /// <summary>時間線を指定比率(0.0〜1.0)へ動かし、その時刻と最も近い予定を案内文にする。</summary>
    /// <param name="ratio">0.0(00:00)〜1.0(24:00)の比率</param>
    public void ScrubTo(double ratio)
    {
        var clamped = Math.Clamp(ratio, 0.0, 1.0);
        ScrubRatio = clamped;
        var minutes = (int)Math.Round(clamped * 1440.0);
        if (minutes >= 1440) minutes = 1439;
        var target = DisplayDate.AddMinutes(minutes);
        var nearest = Dots
            .OrderBy(d => Math.Abs((d.Time - target).TotalMinutes))
            .FirstOrDefault();
        var timePrefix = IsToday ? $"{target:HH:mm}" : $"{target:MM/dd HH:mm}";
        ScrubText = nearest is not null && Math.Abs((nearest.Time - target).TotalMinutes) <= 45
            ? $"{timePrefix} | {nearest.Time:HH:mm} {nearest.JobName} ({nearest.StatusLabel})"
            : timePrefix;
    }

    /// <summary>プレビュー線の操作を終えて、通常表示に戻す。</summary>
    public void ClearScrub()
    {
        ScrubRatio = null;
        ScrubText = "";
    }

    /// <summary>表示対象日の●一覧と現在時刻の位置を作り直す。</summary>
    public void Refresh()
    {
        var now = _clock();
        var targetDate = DisplayDate;
        var nextDate = targetDate.AddDays(1);
        var isToday = targetDate == now.Date;
        NowRatio = Math.Clamp(now.TimeOfDay.TotalMinutes / 1440.0, 0.0, 1.0);
        NowText = now.ToString("HH:mm");

        var itemsById = _schedule.Items.ToDictionary(i => i.Job.Id, i => i);
        var dots = new List<TimelineDot>();
        var coveredKeys = new HashSet<string>();

        // 1. 対象日に実行された履歴(完了・エラー・見送り)
        foreach (var h in _schedule.History)
        {
            var t = h.ScheduledAt;
            if (t < targetDate || t >= nextDate) continue;
            var group = itemsById.TryGetValue(h.JobId, out var item) ? item.GroupDisplayName : "";
            var status = h.Result switch
            {
                ScheduleRunRecord.Ok => TimelineDotStatus.Completed,
                ScheduleRunRecord.Error => TimelineDotStatus.Error,
                _ => TimelineDotStatus.Skipped,
            };
            dots.Add(new TimelineDot(h.JobId, h.JobName, group, t, status, h.Note, h.LogPath));
            coveredKeys.Add(DotKey(h.JobId, t));
        }

        // 2. いま実行中の予約
        foreach (var item in _schedule.Items.Where(i => i.IsRunning))
        {
            var started = _schedule.GetRunningStartedAt(item.Job.Id) ?? now;
            if (started < targetDate || started >= nextDate) continue;
            dots.Add(new TimelineDot(item.Job.Id, item.Name, item.GroupDisplayName, started, TimelineDotStatus.Running));
            coveredKeys.Add(DotKey(item.Job.Id, started));
        }

        // 3. HITL 確認待ちの予約
        foreach (var approval in _schedule.WaitingApprovals)
        {
            if (approval.CompletedAt < targetDate || approval.CompletedAt >= nextDate) continue;
            var name = itemsById.TryGetValue(approval.JobId, out var item) ? item.Name : approval.JobId;
            var group = item is not null ? item.GroupDisplayName : "";
            dots.Add(new TimelineDot(approval.JobId, name, group, approval.CompletedAt, TimelineDotStatus.WaitingApproval, "承認待ち", approval.LogPath));
        }

        // 4. 今日の残り予定(今日表示のときだけ出す。過去日に未実行予定は出さない)
        if (isToday)
        {
            foreach (var item in _schedule.Items)
            {
                foreach (var scheduled in _schedule.GetScheduledTimesForDay(item.Job, targetDate))
                {
                    if (coveredKeys.Contains(DotKey(item.Job.Id, scheduled))) continue;
                    dots.Add(new TimelineDot(item.Job.Id, item.Name, item.GroupDisplayName, scheduled, TimelineDotStatus.Scheduled));
                }
            }
        }

        Dots.Clear();
        foreach (var dot in dots.OrderBy(d => d.Time)) Dots.Add(dot);
        Raise(nameof(DisplayDate));
        Raise(nameof(IsToday));
        Raise(nameof(CanMoveNext));
    }

    /// <summary>指定した比率(0.0〜1.0)の近くにある●を距離順ですべて返す。</summary>
    /// <param name="ratio">横軸の位置(0.0〜1.0)</param>
    /// <param name="maxDelta">許容する最大距離</param>
    public IReadOnlyList<TimelineDot> FindNearbyDots(double ratio, double maxDelta = 0.025)
    {
        var clamped = Math.Clamp(ratio, 0.0, 1.0);
        return Dots
            .Select(d => (Dot: d, Dist: Math.Abs(d.Ratio - clamped)))
            .Where(x => x.Dist <= maxDelta)
            .OrderBy(x => x.Dist)
            .ThenBy(x => x.Dot.Time)
            .Select(x => x.Dot)
            .ToList();
    }

    /// <summary>指定した比率(0.0〜1.0)の近くにある●を返す(見つからなければnull)。</summary>
    /// <param name="ratio">横軸の位置(0.0〜1.0)</param>
    /// <param name="maxDelta">許容する最大距離</param>
    public TimelineDot? FindNearestDot(double ratio, double maxDelta = 0.025)
        => FindNearbyDots(ratio, maxDelta).FirstOrDefault();

    private static string DotKey(string jobId, DateTime time) => $"{jobId}|{time:yyyyMMddHHmm}";
}
