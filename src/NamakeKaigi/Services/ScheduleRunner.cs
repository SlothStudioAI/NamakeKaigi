using NamakeKaigi.Models;

namespace NamakeKaigi.Services;

/// <summary>
/// 予約の時計役。「いま何時か」を渡されるたびに、前に見た時刻からいままでの間に予定の時刻が来た予約を返す。
/// 時計や画面を知らない(試験では時刻を直接渡す)。
/// </summary>
public sealed class ScheduleRunner
{
    private readonly Dictionary<string, CronExpression> _crons = new();
    private readonly Dictionary<string, string> _cronErrors = new();
    private readonly Dictionary<string, CronExpression> _groupCrons = new();
    private readonly Dictionary<string, string> _groupCronErrors = new();
    private readonly Dictionary<string, DateTime> _oneShots = new();
    private readonly HashSet<string> _manualOneShots = new();
    private readonly Dictionary<string, (string? GroupName, int StepIndex, int? RemainingSteps)> _oneShotContext = new();
    private readonly Dictionary<string, PendingApproval> _approvals = new();
    private IReadOnlyList<ScheduledJob> _jobs = Array.Empty<ScheduledJob>();
    private IReadOnlyList<ScheduleGroupConfig> _groups = Array.Empty<ScheduleGroupConfig>();
    private TimeSpan _grace;
    private DateTime _lastCheck;

    /// <summary>時計役を作る。</summary>
    /// <param name="start">動き始めた時刻(これより前の予定は見ない)</param>
    /// <param name="graceMinutes">予定から、この分数までの遅れなら実行する</param>
    public ScheduleRunner(DateTime start, int graceMinutes)
    {
        _lastCheck = start;
        _grace = TimeSpan.FromMinutes(Math.Max(0, graceMinutes));
    }

    /// <summary>見ている予約の一覧。</summary>
    public IReadOnlyList<ScheduledJob> Jobs => _jobs;

    /// <summary>見ているグループ設定の一覧。</summary>
    public IReadOnlyList<ScheduleGroupConfig> Groups => _groups;

    /// <summary>人の確認(HITL)を待っている予約の一覧。</summary>
    public IReadOnlyList<PendingApproval> WaitingApprovals => _approvals.Values.ToList();

    /// <summary>予約とグループ設定を入れ替える(グループ所属タスクの個別cronは無効にし、グループ側のcronだけを読む)。</summary>
    /// <param name="jobs">新しい予約の一覧</param>
    /// <param name="graceMinutes">遅れを許す分数</param>
    /// <param name="groups">グループごとの開始設定(省略時は空)</param>
    public void SetJobs(IReadOnlyList<ScheduledJob> jobs, int graceMinutes, IReadOnlyList<ScheduleGroupConfig>? groups = null)
    {
        _jobs = jobs;
        _groups = groups ?? Array.Empty<ScheduleGroupConfig>();
        _grace = TimeSpan.FromMinutes(Math.Max(0, graceMinutes));
        _crons.Clear();
        _cronErrors.Clear();
        _groupCrons.Clear();
        _groupCronErrors.Clear();
        var ids = jobs.Select(j => j.Id).ToHashSet();
        foreach (var key in _oneShots.Keys.Where(k => !ids.Contains(k)).ToList()) _oneShots.Remove(key);
        foreach (var key in _approvals.Keys.Where(k => !ids.Contains(k)).ToList()) _approvals.Remove(key);
        var inAnyGroupSteps = _groups
            .Where(g => g.Steps is { Count: > 0 })
            .SelectMany(g => g.Steps!.Select(s => s.JobId))
            .ToHashSet();
        foreach (var job in jobs)
        {
            // グループに入った時点で、個々タスクの cron は無効(グループの cron に一本化)
            if (!string.IsNullOrWhiteSpace(job.Group) || inAnyGroupSteps.Contains(job.Id)) continue;
            if (string.IsNullOrWhiteSpace(job.Cron)) continue;
            if (CronExpression.TryParse(job.Cron, out var cron, out var error)) _crons[job.Id] = cron!;
            else _cronErrors[job.Id] = error;
        }
        // グループの自動定期実行(cron)は安全設計上無効化し、手動1周実行のみとする
    }

    /// <summary>cron式が読めなかった予約の理由(読めていれば空)。</summary>
    /// <param name="jobId">予約の識別名</param>
    /// <returns>理由</returns>
    public string CronError(string jobId) => _cronErrors.GetValueOrDefault(jobId, "");

    /// <summary>グループのcron式が読めなかった理由(読めていれば空)。</summary>
    /// <param name="groupName">グループ名</param>
    /// <returns>理由</returns>
    public string GroupCronError(string groupName) => _groupCronErrors.GetValueOrDefault(groupName, "");

    /// <summary>
    /// 連鎖(NextJobId)が輪(循環)になっているのに、その輪の中に1つもHITL(RequireApproval)がない危険な構成を検出する。
    /// </summary>
    /// <param name="jobs">検査する予約一覧</param>
    /// <returns>HITLなしの輪が存在すればtrue</returns>
    public static bool HasCycleWithoutApproval(IReadOnlyList<ScheduledJob> jobs)
    {
        var byId = jobs.ToDictionary(j => j.Id);
        foreach (var start in jobs)
        {
            if (string.IsNullOrWhiteSpace(start.NextJobId)) continue;
            var path = new List<ScheduledJob>();
            var indexById = new Dictionary<string, int>();
            var cur = start;
            while (cur is not null)
            {
                if (indexById.TryGetValue(cur.Id, out var loopStart))
                {
                    var cycle = path.Skip(loopStart);
                    if (cycle.All(j => !j.RequireApproval)) return true;
                    break;
                }
                indexById[cur.Id] = path.Count;
                path.Add(cur);
                cur = !string.IsNullOrWhiteSpace(cur.NextJobId) && byId.TryGetValue(cur.NextJobId, out var next) ? next : null;
            }
        }
        return false;
    }

    /// <summary>待機中の1回限り予約(連鎖でセットされた時刻)を返す。なければnull。</summary>
    /// <param name="jobId">予約の識別名</param>
    /// <returns>予定時刻</returns>
    public DateTime? GetPendingRun(string jobId) => _oneShots.TryGetValue(jobId, out var t) ? t : null;

    /// <summary>待機中の1回限り予約のグループ文脈(グループ名・工程番号・残り工程数)を返す。</summary>
    public (string? GroupName, int StepIndex, int? RemainingSteps) GetPendingContext(string jobId) =>
        _oneShotContext.TryGetValue(jobId, out var ctx) ? ctx : (null, -1, null);

    /// <summary>指定した予約が人の確認(HITL)待ちならtrue。</summary>
    /// <param name="jobId">予約の識別名</param>
    /// <returns>承認待ちならtrue</returns>
    public bool IsWaitingApproval(string jobId) => _approvals.ContainsKey(jobId);

    /// <summary>1回限りの予定をセットする(連鎖の次工程・HITL承認後の再開)。</summary>
    /// <param name="jobId">予約の識別名</param>
    /// <param name="runAt">実行予定時刻</param>
    /// <param name="manual">手動グループ実行由来の連鎖ならtrue(停止中でも発火する)</param>
    /// <param name="groupName">実行中のグループ名</param>
    /// <param name="stepIndex">グループ内の工程インデックス(0始まり)</param>
    /// <param name="remainingSteps">1周実行時の残り工程数(自動ループ時はnull)</param>
    public void ScheduleNext(string jobId, DateTime runAt, bool manual = false,
        string? groupName = null, int stepIndex = -1, int? remainingSteps = null)
    {
        if (string.IsNullOrWhiteSpace(jobId)) return;
        _oneShots[jobId] = runAt;
        _oneShotContext[jobId] = (groupName, stepIndex, remainingSteps);
        if (manual) _manualOneShots.Add(jobId);
        else _manualOneShots.Remove(jobId);
    }

    /// <summary>待機中の1回限り予約を取り消す。</summary>
    /// <param name="jobId">予約の識別名</param>
    public void CancelPending(string jobId)
    {
        _oneShots.Remove(jobId);
        _manualOneShots.Remove(jobId);
        _oneShotContext.Remove(jobId);
    }

    /// <summary>指定したグループの待機中予約とHITL承認待ちをすべて破棄する(緊急停止・グループ停止用)。</summary>
    /// <param name="groupName">グループ名</param>
    public void CancelGroup(string groupName)
    {
        var gName = (groupName ?? "").Trim();
        if (string.IsNullOrEmpty(gName)) return;
        var ids = GetGroupJobIds(gName);
        foreach (var id in _oneShots.Keys.Where(k => ids.Contains(k) || (_oneShotContext.TryGetValue(k, out var c) && c.GroupName == gName)).ToList())
            CancelPending(id);
        foreach (var id in _approvals.Keys.Where(k => ids.Contains(k) || _approvals[k].GroupName == gName).ToList())
            _approvals.Remove(id);
    }

    /// <summary>指定したグループに含まれるすべての予約IDを返す。</summary>
    public HashSet<string> GetGroupJobIds(string groupName)
    {
        var gName = (groupName ?? "").Trim();
        var set = new HashSet<string>();
        if (string.IsNullOrEmpty(gName)) return set;
        var cfg = _groups.FirstOrDefault(g => g.Name == gName);
        if (cfg?.Steps is { Count: > 0 } steps)
        {
            foreach (var s in steps) set.Add(s.JobId);
        }
        foreach (var j in _jobs.Where(j => string.Equals(j.Group?.Trim(), gName, StringComparison.Ordinal)))
            set.Add(j.Id);
        return set;
    }

    /// <summary>
    /// 予約が1回終わったあとの連鎖処理を行う。
    /// 成功かつ次の工程があれば、承認待ち(HITL)にするか、待機分数後に次をセットする。
    /// </summary>
    public void CompleteJob(ScheduledJob job, bool ok, DateTime now, bool manualChain = false,
        string? groupName = null, int stepIndex = -1, int? remainingSteps = null, string logPath = "")
    {
        if (!ok) return;
        var gName = !string.IsNullOrWhiteSpace(groupName) ? groupName!.Trim()
            : !string.IsNullOrWhiteSpace(job.Group) ? job.Group.Trim()
            : _groups.FirstOrDefault(g => g.Steps?.Any(s => s.JobId == job.Id) == true)?.Name;
        var grpCfg = gName is not null ? _groups.FirstOrDefault(g => g.Name == gName) : null;

        if (grpCfg?.Steps is { Count: > 0 } steps)
        {
            if (steps.Where(s => s.Enabled).All(s => !s.RequireApproval)) return;
            var idx = stepIndex >= 0 && stepIndex < steps.Count
                ? stepIndex
                : steps.ToList().FindIndex(s => s.JobId == job.Id);
            if (idx < 0) return;

            var curStep = steps[idx];
            var nextRem = remainingSteps.HasValue ? remainingSteps.Value - 1 : (int?)null;
            if (nextRem is <= 0)
            {
                if (curStep.RequireApproval)
                    _approvals[job.Id] = new PendingApproval(job.Id, "", 0, now, manualChain, gName, idx, 0, logPath, idx);
                return;
            }

            // スキップ(Enabled=false)の工程を飛ばして、次の有効な工程を探す
            var nextIdx = -1;
            for (var offset = 1; offset <= steps.Count; offset++)
            {
                var cand = (idx + offset) % steps.Count;
                if (steps[cand].Enabled) { nextIdx = cand; break; }
            }
            if (nextIdx < 0) return;

            var nextStep = steps[nextIdx];
            var nextJob = _jobs.FirstOrDefault(j => j.Id == nextStep.JobId);
            if (nextJob is null || (!grpCfg.Enabled && !manualChain)) return;
            var stepDelay = Math.Max(0, curStep.DelayMinutes);
            if (curStep.RequireApproval)
            {
                _approvals[job.Id] = new PendingApproval(job.Id, nextJob.Id, stepDelay, now, manualChain, gName, nextIdx, nextRem, logPath, idx);
                return;
            }
            ScheduleNext(nextJob.Id, now.AddMinutes(stepDelay), manualChain, gName, nextIdx, nextRem);
            return;
        }

        var remOld = remainingSteps.HasValue ? remainingSteps.Value - 1 : (int?)null;
        if (remOld is <= 0)
        {
            if (job.RequireApproval)
                _approvals[job.Id] = new PendingApproval(job.Id, "", 0, now, manualChain, gName, stepIndex, 0, logPath, stepIndex);
            return;
        }
        if (string.IsNullOrWhiteSpace(job.NextJobId)) return;
        if (HasCycleWithoutApproval(_jobs)) return;
        var fallbackNext = _jobs.FirstOrDefault(j => j.Id == job.NextJobId);
        if (fallbackNext is null || (!IsEffectiveEnabled(fallbackNext) && !manualChain)) return;
        var delay = Math.Max(0, job.DelayMinutes);
        var nextStepIdx = stepIndex >= 0 ? stepIndex + 1 : -1;
        if (job.RequireApproval)
        {
            _approvals[job.Id] = new PendingApproval(job.Id, job.NextJobId, delay, now, manualChain, gName, nextStepIdx, remOld, logPath, stepIndex);
            return;
        }
        ScheduleNext(job.NextJobId, now.AddMinutes(delay), manualChain, gName, nextStepIdx, remOld);
    }

    /// <summary>HITLの承認待ちを解除して、待機分数後に次の予約をセットする(1周実行の末尾確認ならそのまま完了する)。</summary>
    /// <param name="jobId">承認待ちしている予約の識別名</param>
    /// <param name="now">承認した時刻</param>
    /// <returns>承認待ちを解除できたらtrue</returns>
    public bool ApproveAndContinue(string jobId, DateTime now)
    {
        if (!_approvals.Remove(jobId, out var pending)) return false;
        if (pending.RemainingSteps is <= 0 || string.IsNullOrWhiteSpace(pending.NextJobId))
            return true;
        var nextJob = _jobs.FirstOrDefault(j => j.Id == pending.NextJobId);
        if (nextJob is null || (!IsEffectiveEnabled(nextJob) && !pending.Manual)) return false;
        ScheduleNext(pending.NextJobId, now.AddMinutes(pending.DelayMinutes), pending.Manual,
            pending.GroupName, pending.NextStepIndex, pending.RemainingSteps);
        return true;
    }

    /// <summary>HITLの承認待ちを取り消して、連鎖を止める。</summary>
    /// <param name="jobId">承認待ちしている予約の識別名</param>
    /// <returns>取り消したらtrue</returns>
    public bool RejectApproval(string jobId) => _approvals.Remove(jobId);

    /// <summary>HITLの承認待ちから、1つ前の工程へ差し戻せるか(有効な直前工程が存在するか)を返す。</summary>
    /// <param name="jobId">承認待ちしている予約の識別名</param>
    public bool CanRewindPrevious(string jobId) => ResolvePreviousStep(jobId) is not null;

    /// <summary>HITLの承認待ちを解除して、同じ工程のやり直し(stepOffset=0)または1つ前の工程への差し戻し(stepOffset=-1)を行う。</summary>
    /// <param name="jobId">承認待ちしている予約の識別名</param>
    /// <param name="stepOffset">0=同じ工程をやり直し / -1=1つ前の工程へ差し戻し</param>
    /// <param name="now">差し戻した時刻</param>
    /// <returns>再スケジュールできたらtrue</returns>
    public bool RewindApproval(string jobId, int stepOffset, DateTime now)
    {
        if (!_approvals.TryGetValue(jobId, out var pending)) return false;
        if (stepOffset < 0)
        {
            var prev = ResolvePreviousStep(jobId);
            if (prev is null) return false;
            _approvals.Remove(jobId);
            var rem = pending.RemainingSteps.HasValue ? pending.RemainingSteps.Value + 2 : (int?)null;
            ScheduleNext(prev.Value.JobId, now, pending.Manual, pending.GroupName, prev.Value.StepIndex, rem);
            return true;
        }
        var currentJob = _jobs.FirstOrDefault(j => j.Id == jobId);
        if (currentJob is null) return false;
        _approvals.Remove(jobId);
        var retryRem = pending.RemainingSteps.HasValue ? pending.RemainingSteps.Value + 1 : (int?)null;
        ScheduleNext(jobId, now, pending.Manual, pending.GroupName, pending.CurrentStepIndex, retryRem);
        return true;
    }

    private (string JobId, int StepIndex)? ResolvePreviousStep(string jobId)
    {
        if (!_approvals.TryGetValue(jobId, out var pending)) return null;
        if (string.IsNullOrWhiteSpace(pending.GroupName)) return null;
        var grpCfg = _groups.FirstOrDefault(g => g.Name == pending.GroupName);
        if (grpCfg?.Steps is not { Count: > 0 } steps) return null;
        var curIdx = pending.CurrentStepIndex >= 0 && pending.CurrentStepIndex < steps.Count
            ? pending.CurrentStepIndex
            : steps.ToList().FindIndex(s => s.JobId == jobId);
        if (curIdx <= 0) return null;
        for (var i = curIdx - 1; i >= 0; i--)
        {
            if (steps[i].Enabled && _jobs.Any(j => j.Id == steps[i].JobId))
                return (steps[i].JobId, i);
        }
        return null;
    }

    /// <summary>
    /// 予約が実際に有効かどうかを返す。
    /// グループに所属している予約は、個別の Enabled ではなく「グループ側の Enabled」に従う。
    /// </summary>
    public bool IsEffectiveEnabled(ScheduledJob job)
    {
        var stepsGroups = _groups.Where(g => g.Steps?.Any(s => s.JobId == job.Id) == true).ToList();
        if (stepsGroups.Count > 0) return stepsGroups.Any(g => g.Enabled);
        if (string.IsNullOrWhiteSpace(job.Group)) return job.Enabled;
        var gName = job.Group.Trim();
        var group = _groups.FirstOrDefault(g => g.Name == gName);
        return group is not null ? group.Enabled : job.Enabled;
    }

    /// <summary>次に動く時刻(動かない・式が読めない予約はnull。cronと1回限り予定のうち早い方を返す)。</summary>
    /// <param name="job">予約</param>
    /// <param name="from">この時刻より後を探す</param>
    /// <returns>次の時刻</returns>
    public DateTime? NextRun(ScheduledJob job, DateTime from)
    {
        if (!IsEffectiveEnabled(job)) return null;
        var cron = EffectiveCronFor(job);
        DateTime? cronNext = cron is not null ? cron.Next(from) : null;
        DateTime? oneShot = _oneShots.TryGetValue(job.Id, out var t) ? t : null;
        if (cronNext is null) return oneShot;
        if (oneShot is null) return cronNext;
        return oneShot.Value < cronNext.Value ? oneShot : cronNext;
    }

    /// <summary>指定した1日(00:00〜23:59)における予約の予定時刻一覧を返す(タイムライン表示用)。</summary>
    /// <param name="job">予約</param>
    /// <param name="day">対象の日</param>
    /// <returns>予定時刻の一覧(昇順)</returns>
    public IReadOnlyList<DateTime> GetScheduledTimesForDay(ScheduledJob job, DateTime day)
    {
        var start = day.Date;
        var end = start.AddDays(1);
        if (!IsEffectiveEnabled(job))
        {
            if (_oneShots.TryGetValue(job.Id, out var oneShotOnly) && oneShotOnly >= start && oneShotOnly < end)
                return new[] { oneShotOnly };
            return Array.Empty<DateTime>();
        }
        var set = new SortedSet<DateTime>();
        var cron = EffectiveCronFor(job);
        if (cron is not null)
        {
            // Next() は指定時刻より後を返すため、1分前から探して 00:00 を拾う
            var cursor = start.AddMinutes(-1);
            while (true)
            {
                var next = cron.Next(cursor);
                if (next is null || next.Value >= end) break;
                set.Add(next.Value);
                cursor = next.Value;
            }
        }
        if (_oneShots.TryGetValue(job.Id, out var pending) && pending >= start && pending < end)
            set.Add(pending);
        return set.ToList();
    }

    /// <summary>前に見た時刻からいままでの間に、予定の時刻が来た予約を返す(1つの予約は、1回の確認で1回まで)。</summary>
    /// <param name="now">いまの時刻</param>
    /// <returns>動かす予約と、見送る予約(遅れが許す範囲を超えたもの)</returns>
    public ScheduleTick Check(DateTime now)
    {
        var due = new List<DueJob>();
        var missed = new List<DueJob>();
        if (now <= _lastCheck) return new ScheduleTick(due, missed);
        foreach (var job in _jobs)
        {
            var effectiveEnabled = IsEffectiveEnabled(job);
            var isManualOneShot = !effectiveEnabled && _manualOneShots.Contains(job.Id);
            if (!effectiveEnabled && !isManualOneShot) continue;

            DateTime? scheduled = null;
            var cron = effectiveEnabled ? EffectiveCronFor(job) : null;
            if (cron is not null)
            {
                // 何分も空いた(スリープ明けなど)ときは、その間の最後の予定を対象にする
                for (var t = cron.Next(_lastCheck); t is not null && t <= now; t = cron.Next(t.Value)) scheduled = t;
            }
            var firedManualOneShot = false;
            (string? GroupName, int StepIndex, int? RemainingSteps) ctx = (null, -1, null);
            if (_oneShots.TryGetValue(job.Id, out var oneShot) && oneShot <= now)
            {
                _oneShots.Remove(job.Id);
                firedManualOneShot = _manualOneShots.Remove(job.Id);
                if (_oneShotContext.TryGetValue(job.Id, out var c))
                {
                    ctx = c;
                    _oneShotContext.Remove(job.Id);
                }
                if (scheduled is null || oneShot > scheduled.Value) scheduled = oneShot;
            }
            if (scheduled is null) continue;
            (now - scheduled.Value <= _grace ? due : missed).Add(new DueJob(job, scheduled.Value, firedManualOneShot, ctx.GroupName, ctx.StepIndex, ctx.RemainingSteps));
        }
        _lastCheck = now;
        return new ScheduleTick(due, missed);
    }

    /// <summary>この予約に適用されるcron式(グループ所属なら手動1周実行専用のため常にnull)。</summary>
    private CronExpression? EffectiveCronFor(ScheduledJob job)
    {
        if (_groups.Any(g => g.Steps?.Any(s => s.JobId == job.Id) == true)) return null;
        if (!string.IsNullOrWhiteSpace(job.Group)) return null;
        return _crons.GetValueOrDefault(job.Id);
    }
}

/// <summary>時刻が来た予約と、その予定の時刻。</summary>
/// <param name="Job">予約</param>
/// <param name="ScheduledAt">予定の時刻</param>
/// <param name="Manual">手動グループ実行由来の連鎖ならtrue</param>
/// <param name="GroupName">グループ名</param>
/// <param name="StepIndex">グループ内の工程インデックス</param>
/// <param name="RemainingSteps">1周実行時の残り工程数</param>
public sealed record DueJob(ScheduledJob Job, DateTime ScheduledAt, bool Manual = false,
    string? GroupName = null, int StepIndex = -1, int? RemainingSteps = null);

/// <summary>1回の確認の結果。</summary>
/// <param name="Due">いま動かす予約</param>
/// <param name="Missed">遅れが大きすぎて見送る予約</param>
public sealed record ScheduleTick(IReadOnlyList<DueJob> Due, IReadOnlyList<DueJob> Missed);

/// <summary>人の確認(HITL)を待っている連鎖予約の情報。</summary>
/// <param name="JobId">完了した予約の識別名</param>
/// <param name="NextJobId">承認後に動かす次の予約の識別名(1周実行の末尾確認時は空)</param>
/// <param name="DelayMinutes">承認から何分後に動かすか</param>
/// <param name="CompletedAt">前の予約が終わった時刻</param>
/// <param name="Manual">手動グループ実行由来の連鎖ならtrue</param>
/// <param name="GroupName">グループ名</param>
/// <param name="NextStepIndex">承認後に動かす次工程のインデックス</param>
/// <param name="RemainingSteps">1周実行の残り工程数(0なら承認時点で完了)</param>
/// <param name="LogPath">確認対象となった会議室のログファイルパス</param>
/// <param name="CurrentStepIndex">完了した工程のインデックス(やり直し・差し戻し用)</param>
public sealed record PendingApproval(string JobId, string NextJobId, int DelayMinutes, DateTime CompletedAt,
    bool Manual = false, string? GroupName = null, int NextStepIndex = -1, int? RemainingSteps = null,
    string LogPath = "", int CurrentStepIndex = -1);
