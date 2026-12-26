using System.Collections.ObjectModel;
using System.Windows.Input;
using NamakeKaigi.Models;
using NamakeKaigi.Services;

namespace NamakeKaigi.ViewModels;

/// <summary>「自動実行」窓の1行(予約1件の表示と、ON/OFF・今すぐ実行)。</summary>
public sealed class ScheduleItemViewModel : ViewModelBase
{
    private readonly ScheduleViewModel _owner;
    private ScheduledJob _job;
    private string _nextRunText = "";
    private string _lastResultText = "";
    private bool _isRunning;
    private bool _isWaitingApproval;

    /// <summary>1行を作る。</summary>
    /// <param name="owner">予約の一覧</param>
    /// <param name="job">予約</param>
    public ScheduleItemViewModel(ScheduleViewModel owner, ScheduledJob job)
    {
        _owner = owner;
        _job = job;
        RunNowCommand = new RelayCommand(() => _ = _owner.RunNowAsync(Job), () => !IsRunning);
    }

    /// <summary>予約の中身。</summary>
    public ScheduledJob Job
    {
        get => _job;
        internal set
        {
            _job = value;
            Raise(nameof(Job));
            Raise(nameof(Name));
            Raise(nameof(AgentText));
            Raise(nameof(Enabled));
            Raise(nameof(ModelText));
            Raise(nameof(GroupName));
            Raise(nameof(GroupDisplayName));
        }
    }

    /// <summary>グループ名(未設定なら空文字)。</summary>
    public string GroupName => _job.Group ?? "";

    /// <summary>画面に出すグループ名(未設定なら「未分類」)。</summary>
    public string GroupDisplayName => string.IsNullOrWhiteSpace(_job.Group) ? "未分類" : _job.Group!;

    /// <summary>名前。</summary>
    public string Name => _job.Name;

    /// <summary>実行する時刻のcron式。</summary>
    public string Cron => _job.Cron;

    /// <summary>相手と段階の表示(例: ジェミリー・何でもできる / 簡易表示時は Gemini・何でもできる)。</summary>
    public string AgentText
    {
        get
        {
            var agentName = _owner.ResolveAgentName(_job.Agent);
            var level = PermissionLevelOption.For(canFull: true).FirstOrDefault(o => o.Id == _job.Level)?.Label ?? _job.Level;
            return $"{agentName}・{level}";
        }
    }

    /// <summary>モデルの表示(省略=ふだんの設定のまま / 空=指定なし / モデル名)。</summary>
    public string ModelText => _job.Model is null ? "ふだんのまま" : _job.Model.Length == 0 ? "指定なし" : _job.Model;

    /// <summary>送る本文。</summary>
    public string Prompt => _job.Prompt;

    /// <summary>動かすか。切り替えると、保存ファイルにも書く。</summary>
    public bool Enabled
    {
        get => _job.Enabled;
        set
        {
            if (value == _job.Enabled) return;
            _owner.SetEnabled(_job.Id, value);
        }
    }

    /// <summary>次に動く時刻の表示(OFFなら「止まっています」、式が読めなければその理由)。</summary>
    public string NextRunText
    {
        get => _nextRunText;
        internal set => Set(ref _nextRunText, value);
    }

    /// <summary>最後の実行結果の表示。</summary>
    public string LastResultText
    {
        get => _lastResultText;
        internal set => Set(ref _lastResultText, value);
    }

    /// <summary>いま実行中か。</summary>
    public bool IsRunning
    {
        get => _isRunning;
        internal set
        {
            if (!Set(ref _isRunning, value)) return;
            ((RelayCommand)RunNowCommand).RaiseCanExecuteChanged();
        }
    }

    /// <summary>人の確認(HITL)を待っているか。</summary>
    public bool IsWaitingApproval
    {
        get => _isWaitingApproval;
        internal set => Set(ref _isWaitingApproval, value);
    }

    /// <summary>今すぐ実行する命令。</summary>
    public ICommand RunNowCommand { get; }
}

/// <summary>
/// 「自動実行」窓の状態。予約の一覧を読み、時刻になったら新しい会議室で実行し、結果を履歴に残す。
/// 時計(いまの時刻の取得と、定期的に Tick を呼ぶこと)は外から渡す。
/// </summary>
public sealed class ScheduleViewModel : ViewModelBase
{
    /// <summary>汎用状況報告・検収窓口テンプレートの予約ID。</summary>
    public const string GenericIntakeJobId = "generic_hitl_intake";
    private const int MaxGroupDigests = 20;
    private const int MaxExcerptChars = 150;

    /// <summary>直近の差し戻し・やり直し情報(輪の逆走表示用)。</summary>
    public sealed record GroupRewindInfo(string FromJobId, string ToJobId, int StepOffset, DateTime At);

    private sealed record GroupStepDigest(string JobName, DateTime StartedAt, DateTime FinishedAt, string Result, string Excerpt, string LogPath);

    private readonly MeetingRooms _rooms;
    private readonly ScheduleStore _store;
    private readonly Func<DateTime> _clock;
    private readonly Func<string>? _getWorkDir;
    private readonly Func<IReadOnlyList<RosterMember>>? _scanRoster;
    private readonly HashSet<string> _running = new();
    private readonly HashSet<string> _abortedJobs = new();
    private readonly Dictionary<string, DateTime> _runningStarted = new();
    private readonly Dictionary<string, string> _groupRunIds = new();
    private readonly Dictionary<string, List<GroupStepDigest>> _groupDigests = new();
    private readonly Dictionary<string, string> _groupHumanFeedback = new();
    private readonly Dictionary<string, GroupRewindInfo> _groupLastRewinds = new();
    private ScheduleFile _file = ScheduleFile.Empty;
    private bool _loadFailed; // 保存ファイルを読めなかったとき true(空の一覧で、壊れたファイルを上書きしないため)
    private ScheduleRunner _runner;
    private string _errorText = "";

    /// <summary>作る。</summary>
    /// <param name="rooms">会議室の一覧(予約はここに部屋を開いて実行する)</param>
    /// <param name="store">予約と履歴の保存先</param>
    /// <param name="clock">いまの時刻を返す関数</param>
    /// <param name="getWorkDir">現在の作業フォルダを返す関数(指示書の解決に使用、省略可)</param>
    /// <param name="scanRoster">名簿を走査する関数(サブエージェント性格の解決に使用、省略可)</param>
    public ScheduleViewModel(MeetingRooms rooms, ScheduleStore store, Func<DateTime> clock,
        Func<string>? getWorkDir = null, Func<IReadOnlyList<RosterMember>>? scanRoster = null)
    {
        _rooms = rooms;
        _store = store;
        _clock = clock;
        _getWorkDir = getWorkDir;
        _scanRoster = scanRoster;
        _runner = new ScheduleRunner(clock(), 5);
        ReloadCommand = new RelayCommand(Reload);
        Reload();
    }

    /// <summary>予約の一覧(画面の行)。</summary>
    public ObservableCollection<ScheduleItemViewModel> Items { get; } = new();

    /// <summary>実行の履歴(新しい順)。</summary>
    public ObservableCollection<ScheduleRunRecord> History { get; } = new();

    /// <summary>予約・履歴・実行中・承認待ちのいずれかが変わったときに通知する(タイムライン更新用)。</summary>
    public event Action? TimelineChanged;

    /// <summary>人の確認(HITL)を待っている連鎖予約の一覧。</summary>
    public IReadOnlyList<PendingApproval> WaitingApprovals => _runner.WaitingApprovals;

    /// <summary>指定した予約がいま実行中なら開始時刻を返す(実行中でなければnull)。</summary>
    /// <param name="jobId">予約の識別名</param>
    /// <returns>開始時刻</returns>
    public DateTime? GetRunningStartedAt(string jobId) => _runningStarted.TryGetValue(jobId, out var t) ? t : null;

    /// <summary>指定した予約の1日分の予定時刻を返す(cron＋連鎖でセットされた1回限り予定)。</summary>
    /// <param name="job">予約</param>
    /// <param name="day">対象の日</param>
    /// <returns>予定時刻の一覧</returns>
    public IReadOnlyList<DateTime> GetScheduledTimesForDay(ScheduledJob job, DateTime day) => _runner.GetScheduledTimesForDay(job, day);

    /// <summary>待機中の1回限り予定(連鎖でセットされた時刻)を返す。</summary>
    /// <param name="jobId">予約の識別名</param>
    /// <returns>予定時刻</returns>
    public DateTime? GetPendingRun(string jobId) => _runner.GetPendingRun(jobId);

    /// <summary>保存ファイルが読めないなどの、気づいてほしい知らせ(なければ空)。</summary>
    public string ErrorText
    {
        get => _errorText;
        private set => Set(ref _errorText, value);
    }

    /// <summary>気づいてほしい知らせを画面に出す(想定外の失敗を、黙って捨てないため)。</summary>
    /// <param name="message">知らせの文</param>
    public void ReportError(string message) => ErrorText = message;

    /// <summary>保存ファイルの場所(画面に出して、直接開けるようにする)。</summary>
    public string FilePath => _store.Path;

    /// <summary>時刻を見に行く間隔(秒。保存ファイルの値)。</summary>
    public int TickSec => Math.Max(1, _file.TickSec);

    /// <summary>保存ファイルを読み直す命令。</summary>
    public ICommand ReloadCommand { get; }

    /// <summary>保存ファイルを読み直して、一覧と次の時刻を作り直す(動かし始めた時刻は、そのまま)。</summary>
    public void Reload()
    {
        try
        {
            _file = _store.Load();
            _loadFailed = false;
            ErrorText = "";
        }
        catch (Exception ex)
        {
            // 壊れているときは、前に読めた内容のまま動かし続けず、止めて知らせる(気づかないまま夜が空振りしないように)
            _file = ScheduleFile.Empty;
            _loadFailed = true;
            ErrorText = ex.Message;
        }
        _runner.SetJobs(_file.Jobs, _file.GraceMinutes, _file.Groups);
        RebuildItems();
        RefreshHistory();
        RefreshTexts();
    }

    /// <summary>時刻を見て、来ている予約を実行する(タイマーが、TickSec ごとに呼ぶ)。実行が終わるまで待つ。</summary>
    public async Task TickAsync()
    {
        var now = _clock();
        var tick = _runner.Check(now);
        foreach (var missed in tick.Missed)
        {
            Record(new ScheduleRunRecord(missed.Job.Id, missed.Job.Name, missed.ScheduledAt, now, now, ScheduleRunRecord.Skipped,
                $"予定の時刻から{_file.GraceMinutes}分以上遅れて気づいたため、見送りました(スリープ中だった可能性があります)。", false, ""));
        }
        var runs = tick.Due.Select(d => RunAsync(d.Job, d.ScheduledAt, manual: d.Manual, chainManual: d.Manual,
            d.GroupName, d.StepIndex, d.RemainingSteps)).ToList();
        RefreshTexts();
        await Task.WhenAll(runs);
        RefreshTexts();
    }

    /// <summary>「今すぐ実行」。予定とは別に、いま1回実行する。</summary>
    /// <param name="job">実行する予約(OFFでも、手動なら実行する)</param>
    public Task RunNowAsync(ScheduledJob job) => RunAsync(job, _clock(), manual: true);

    /// <summary>「今すぐ1周実行」。グループの開始工程から手動で1周ぶんだけ連鎖実行する。</summary>
    /// <param name="startJob">グループの開始タスク</param>
    /// <param name="groupName">グループ名(省略時はタスクの所属グループ)</param>
    /// <param name="startStepIndex">開始工程のインデックス(0始まり)</param>
    /// <param name="totalSteps">1周ぶんの工程数(省略時はグループの工程数から自動算出)</param>
    public Task RunGroupAsync(ScheduledJob startJob, string? groupName = null, int startStepIndex = 0, int? totalSteps = null)
    {
        var gName = !string.IsNullOrWhiteSpace(groupName) ? groupName!.Trim() : startJob.Group?.Trim();
        if (!string.IsNullOrEmpty(gName)) ResetGroupSession(gName);
        var count = totalSteps;
        if (count is null && !string.IsNullOrEmpty(gName))
        {
            var cfg = GetGroupConfig(gName);
            count = cfg.Steps is { Count: > 0 } ? cfg.Steps.Count
                : _file.Jobs.Count(j => string.Equals(j.Group?.Trim(), gName, StringComparison.Ordinal));
        }
        return RunAsync(startJob, _clock(), manual: true, chainManual: true,
            gName, startStepIndex, count is > 0 ? count : null);
    }

    /// <summary>保存されているグループ設定の一覧。</summary>
    public IReadOnlyList<ScheduleGroupConfig> GroupConfigs => _file.Groups ?? Array.Empty<ScheduleGroupConfig>();

    /// <summary>指定したグループの進行中の実行・次工程待機・HITL確認待ちをすべて緊急停止する。</summary>
    /// <param name="groupName">停止するグループ名</param>
    public void StopGroupExecution(string groupName)
    {
        var target = (groupName ?? "").Trim();
        if (string.IsNullOrEmpty(target)) return;
        _runner.CancelGroup(target);
        ClearGroupSession(target);
        var ids = _runner.GetGroupJobIds(target);
        foreach (var id in ids.Where(id => _running.Contains(id)).ToList())
        {
            _abortedJobs.Add(id);
            _rooms.CancelRunningJob(id);
        }
        RefreshTexts();
    }

    /// <summary>予約のON/OFFを切り替えて、保存する。</summary>
    /// <param name="jobId">予約の識別名</param>
    /// <param name="enabled">動かすならtrue</param>
    public void SetEnabled(string jobId, bool enabled)
    {
        var jobs = _file.Jobs.Select(j => j.Id == jobId ? j with { Enabled = enabled } : j).ToList();
        // 切り替えた行は、その場で更新する(行を作り直すと、いま押しているチェックが消えて見えるため)
        if (!Persist(jobs, rebuild: false)) return;
        foreach (var item in Items.Where(i => i.Job.Id == jobId)) item.Job = jobs.First(j => j.Id == jobId);
        RefreshTexts();
    }

    /// <summary>グループ自体の有効/無効(ON/OFF)を切り替えて保存する(個別タスクのEnabledは書き換えない)。</summary>
    /// <param name="groupName">グループ名</param>
    /// <param name="enabled">グループを有効にするならtrue</param>
    public void SetGroupEnabled(string groupName, bool enabled)
    {
        static string Norm(string? g) => string.IsNullOrWhiteSpace(g) ? "" : g.Trim();
        var target = groupName == "未分類" ? "" : Norm(groupName);
        if (!string.IsNullOrEmpty(target))
        {
            if (!enabled) StopGroupExecution(target);
            var cur = GetGroupConfig(target);
            SaveGroupConfig(cur with { Name = target, Enabled = enabled });
            return;
        }
        var jobs = _file.Jobs.Select(j => Norm(j.Group) == target ? j with { Enabled = enabled } : j).ToList();
        if (!Persist(jobs, rebuild: false)) return;
        foreach (var item in Items.Where(i => Norm(i.Job.Group) == target))
            item.Job = jobs.First(j => j.Id == item.Job.Id);
        RefreshTexts();
    }

    /// <summary>指定したグループが有効(ON)かどうかを返す。</summary>
    public bool IsGroupEnabled(string groupName)
    {
        var target = (groupName ?? "").Trim();
        if (string.IsNullOrEmpty(target) || target == "未分類") return false;
        var saved = (_file.Groups ?? Array.Empty<ScheduleGroupConfig>()).FirstOrDefault(g => g.Name == target);
        if (saved is not null) return saved.Enabled;
        var groupJobs = _file.Jobs.Where(j => string.Equals(j.Group?.Trim(), target, StringComparison.Ordinal)).ToList();
        return groupJobs.Count > 0 && groupJobs.All(j => j.Enabled);
    }

    /// <summary>予約が実際に有効かどうか(グループ所属ならグループのON/OFFに従う)を返す。</summary>
    public bool IsJobEffectiveEnabled(ScheduledJob job) => _runner.IsEffectiveEnabled(job);

    /// <summary>HITLの承認待ちを解除して、待機分数後に次の予約をセットする。</summary>
    /// <param name="jobId">承認待ちしている予約の識別名</param>
    /// <param name="comment">人間からの承認コメント・次工程への指示(任意)</param>
    /// <returns>承認できたらtrue</returns>
    public bool ApproveJob(string jobId, string? comment = null)
    {
        var approval = _runner.WaitingApprovals.FirstOrDefault(a => a.JobId == jobId);
        var now = _clock();
        if (!_runner.ApproveAndContinue(jobId, now)) return false;
        var gName = approval?.GroupName;
        if (!string.IsNullOrWhiteSpace(gName))
        {
            _groupLastRewinds.Remove(gName);
            if (approval!.RemainingSteps is <= 0 || string.IsNullOrWhiteSpace(approval.NextJobId))
                ClearGroupSession(gName);
            else
                ResetGroupSession(gName);

            var trimmed = comment?.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                _groupHumanFeedback[gName] = $"[人間からの承認コメント・次工程への指示]\n{trimmed}";
                AppendHumanNoteToSharedBoard(gName, $"承認コメント（{now:MM/dd HH:mm} / {approval.JobId} 完了後）", trimmed);
            }
        }
        RefreshTexts();
        LaunchReadyPendingJobs(now);
        return true;
    }

    /// <summary>HITLの承認待ちから、1つ前の工程へ差し戻せるかを返す。</summary>
    /// <param name="jobId">承認待ちしている予約の識別名</param>
    public bool CanRewindPrevious(string jobId) => _runner.CanRewindPrevious(jobId);

    /// <summary>指定グループの直近の差し戻し情報を返す(なければnull)。</summary>
    public GroupRewindInfo? GetLastRewind(string? groupName) =>
        !string.IsNullOrWhiteSpace(groupName) && _groupLastRewinds.TryGetValue(groupName, out var info) ? info : null;

    /// <summary>HITLの承認待ちを解除して、同じ工程のやり直し(stepOffset=0)または1つ前の工程への差し戻し(stepOffset=-1)を行う。</summary>
    /// <param name="jobId">承認待ちしている予約の識別名</param>
    /// <param name="stepOffset">0=この工程をやり直し / -1=1つ前の工程へ差し戻し</param>
    /// <param name="reason">差し戻し・やり直しの理由や指示(任意)</param>
    /// <returns>再スケジュールできたらtrue</returns>
    public bool RewindJob(string jobId, int stepOffset, string? reason = null)
    {
        var approval = _runner.WaitingApprovals.FirstOrDefault(a => a.JobId == jobId);
        var now = _clock();
        if (!_runner.RewindApproval(jobId, stepOffset, now)) return false;
        var gName = approval?.GroupName;
        if (!string.IsNullOrWhiteSpace(gName))
        {
            var toJobId = _runner.WaitingApprovals.FirstOrDefault(a => a.JobId == jobId)?.JobId
                ?? Items.FirstOrDefault(i => _runner.GetPendingRun(i.Job.Id) is not null && ResolveGroupNameForExecution(i.Job, gName) == gName)?.Job.Id
                ?? jobId;
            _groupLastRewinds[gName] = new GroupRewindInfo(jobId, toJobId, stepOffset, now);
            var actionLabel = stepOffset < 0 ? "1つ前の工程へ差し戻し" : "この工程をやり直し";
            var trimmed = reason?.Trim();
            var feedback = string.IsNullOrWhiteSpace(trimmed)
                ? $"[人間からの差し戻し通知]\n「{actionLabel}」が指示されました。直前のログ・指摘を確認して再実行してください。"
                : $"[人間からの差し戻し指示（{actionLabel}）]\n{trimmed}";
            _groupHumanFeedback[gName] = feedback;
            AppendHumanNoteToSharedBoard(gName, $"{actionLabel}（{now:MM/dd HH:mm}）", string.IsNullOrWhiteSpace(trimmed) ? "（理由なし）" : trimmed);
        }
        RefreshTexts();
        LaunchReadyPendingJobs(now);
        return true;
    }

    private void LaunchReadyPendingJobs(DateTime now)
    {
        var readyItem = Items.FirstOrDefault(i => _runner.GetPendingRun(i.Job.Id) is { } t && t <= now);
        if (readyItem is not null)
        {
            var ctx = _runner.GetPendingContext(readyItem.Job.Id);
            _runner.CancelPending(readyItem.Job.Id);
            _ = RunAsync(readyItem.Job, now, manual: true, chainManual: true, ctx.GroupName, ctx.StepIndex, ctx.RemainingSteps);
        }
    }

    /// <summary>HITLの承認待ちを取り消して、連鎖を止める。</summary>
    /// <param name="jobId">承認待ちしている予約の識別名</param>
    /// <returns>取り消したらtrue</returns>
    public bool RejectApproval(string jobId)
    {
        var approval = _runner.WaitingApprovals.FirstOrDefault(a => a.JobId == jobId);
        if (!_runner.RejectApproval(jobId)) return false;
        if (!string.IsNullOrWhiteSpace(approval?.GroupName))
            ClearGroupSession(approval.GroupName);
        RefreshTexts();
        return true;
    }

    /// <summary>確認待ち(HITL)の対象となった会議室を開いて選択する。</summary>
    /// <param name="jobId">確認待ちしている予約の識別名</param>
    /// <returns>該当する会議室を見つけて開いたらtrue</returns>
    public bool OpenApprovalRoom(string jobId)
    {
        var logPath = GetPendingApprovalLogPath(jobId);
        return _rooms.SelectByLogPath(logPath);
    }

    /// <summary>確認待ち(HITL)の対象となった会議室のログパスを返す(なければnull)。</summary>
    public string? GetPendingApprovalLogPath(string jobId) =>
        _runner.WaitingApprovals.FirstOrDefault(a => a.JobId == jobId)?.LogPath;

    /// <summary>実行中の予約のAI応答を中断する。</summary>
    /// <param name="jobId">中断する予約の識別名</param>
    public bool CancelRunningJob(string jobId) => _rooms.CancelRunningJob(jobId);

    /// <summary>汎用状況報告・検収窓口テンプレートが登録済みならtrue。</summary>
    public bool HasGenericIntakeTemplate => _file.Jobs.Any(j => j.Id == GenericIntakeJobId);

    /// <summary>汎用状況報告・検収窓口テンプレートを作成する(保存は呼び出し側で行う)。</summary>
    public static ScheduledJob CreateGenericIntakeTemplate() => new(
        Id: GenericIntakeJobId,
        Name: "📋 状況報告・検収窓口（汎用）",
        Cron: "",
        Agent: Participants.GeminiId,
        Level: PermissionLevelOption.ReadId,
        Prompt: """
            このグループ（輪）で直前までに動いた工程の状況を、人間が検収・判断できるようにまとめて報告してください。

            【確認の手順】
            1. このメッセージ末尾に自動付与されている「[この輪の実行記録]」を確認してください。
            2. 抜粋だけでは詳細がわからない工程や、エラー・気になる点がある工程は、記載されている「ログ:」のパスを読んで中身を確認してください。
            3. 以下の形式で簡潔に報告してください：
               - 完了した工程の要約（何ができたか）
               - 問題・注意点・不足しているもの（あれば）
               - 人間が確認・操作すべきこと（承認して次へ進めてよいか、止めて見直すべきか）
            """,
        Enabled: false);

    /// <summary>汎用窓口テンプレートが未登録なら予約一覧に追加して返す(既にあれば既存のものを返す)。</summary>
    public ScheduledJob EnsureGenericIntakeTemplate()
    {
        var existing = _file.Jobs.FirstOrDefault(j => j.Id == GenericIntakeJobId);
        if (existing is not null) return existing;
        var tpl = CreateGenericIntakeTemplate();
        AddOrUpdate(tpl);
        return tpl;
    }

    /// <summary>予約を足す。識別名がすでにあれば、その予約を置き換える(編集)。保存して、一覧を作り直す。</summary>
    /// <param name="job">足す(または置き換える)予約</param>
    public void AddOrUpdate(ScheduledJob job)
    {
        var jobs = _file.Jobs.ToList();
        var index = jobs.FindIndex(j => j.Id == job.Id);
        if (index >= 0) jobs[index] = job;
        else jobs.Add(job);
        Persist(jobs);
    }

    /// <summary>予約を消して、保存する(過去の実行の履歴は残す)。</summary>
    /// <param name="jobId">消す予約の識別名</param>
    public void Delete(string jobId) => Persist(_file.Jobs.Where(j => j.Id != jobId).ToList());

    /// <summary>現在の表示設定(簡易表示モード・名前変更)に合わせてAIの表示名を返す。</summary>
    /// <param name="agentId">AIの識別名</param>
    /// <returns>画面に表示する名前</returns>
    internal string ResolveAgentName(string agentId)
    {
        if (!Participants.All.Any(p => p.Id == agentId)) return agentId;
        return _rooms.Current.Appearance.ResolveParticipantName(agentId);
    }

    /// <summary>指定したグループの設定を返す(未登録なら空の既定設定)。</summary>
    /// <param name="groupName">グループ名</param>
    /// <returns>グループ設定</returns>
    public ScheduleGroupConfig GetGroupConfig(string groupName)
    {
        if (string.IsNullOrWhiteSpace(groupName) || groupName == "未分類")
            return new ScheduleGroupConfig(groupName, "", null, true);
        return (_file.Groups ?? Array.Empty<ScheduleGroupConfig>())
            .FirstOrDefault(g => g.Name == groupName)
            ?? new ScheduleGroupConfig(groupName, "", null, IsGroupEnabled(groupName));
    }

    /// <summary>グループ設定(開始cron・開始タスク・有効/無効)を保存して反映する。</summary>
    /// <param name="config">保存するグループ設定</param>
    /// <returns>保存できたらtrue</returns>
    public bool SaveGroupConfig(ScheduleGroupConfig config)
    {
        if (_loadFailed)
        {
            ErrorText = $"予約のファイルを読めないため、保存しませんでした({_store.Path})";
            return false;
        }
        var groups = (_file.Groups ?? Array.Empty<ScheduleGroupConfig>()).ToList();
        var index = groups.FindIndex(g => g.Name == config.Name);
        if (index >= 0) groups[index] = config;
        else groups.Add(config);
        var next = _file with { Groups = groups };
        try
        {
            _store.Save(next);
        }
        catch (Exception ex)
        {
            ErrorText = $"グループ設定を保存できませんでした: {ex.Message}";
            return false;
        }
        _file = next;
        _runner.SetJobs(_file.Jobs, _file.GraceMinutes, _file.Groups);
        RefreshTexts();
        return true;
    }

    /// <summary>グループ設定と、そのグループに関わる予約の変更(所属・順番・待機分数・HITL)をまとめて保存する。</summary>
    /// <param name="config">グループ設定</param>
    /// <param name="updatedJobs">更新する予約一覧(Id一致で置き換える)</param>
    /// <returns>保存できたらtrue</returns>
    public bool SaveGroupFlow(ScheduleGroupConfig config, IReadOnlyList<ScheduledJob> updatedJobs)
    {
        if (_loadFailed)
        {
            ErrorText = $"予約のファイルを読めないため、保存しませんでした({_store.Path})";
            return false;
        }
        var byId = updatedJobs.ToDictionary(j => j.Id);
        var jobs = _file.Jobs.Select(j => byId.TryGetValue(j.Id, out var u) ? u : j).ToList();
        var groups = (_file.Groups ?? Array.Empty<ScheduleGroupConfig>()).ToList();
        var index = groups.FindIndex(g => g.Name == config.Name);
        if (index >= 0) groups[index] = config;
        else groups.Add(config);
        var next = _file with { Jobs = jobs, Groups = groups };
        try
        {
            _store.Save(next);
        }
        catch (Exception ex)
        {
            ErrorText = $"グループ構成を保存できませんでした: {ex.Message}";
            return false;
        }
        _file = next;
        _runner.SetJobs(_file.Jobs, _file.GraceMinutes, _file.Groups);
        RebuildItems();
        RefreshTexts();
        return true;
    }

    /// <summary>グループ名を変更し、所属する予約とグループ設定をまとめて保存する。</summary>
    /// <param name="oldName">変更前のグループ名</param>
    /// <param name="newName">変更後のグループ名</param>
    /// <returns>変更できたらtrue</returns>
    public bool RenameGroup(string oldName, string newName)
    {
        var oldTrimmed = (oldName ?? "").Trim();
        var newTrimmed = (newName ?? "").Trim();
        if (string.IsNullOrEmpty(oldTrimmed) || oldTrimmed == "未分類"
            || string.IsNullOrEmpty(newTrimmed) || newTrimmed == "未分類"
            || oldTrimmed == newTrimmed)
            return false;
        if (_loadFailed)
        {
            ErrorText = $"予約のファイルを読めないため、保存しませんでした({_store.Path})";
            return false;
        }
        var exists = _file.Jobs.Any(j => string.Equals(j.Group?.Trim(), newTrimmed, StringComparison.Ordinal))
            || (_file.Groups?.Any(g => string.Equals(g.Name, newTrimmed, StringComparison.Ordinal)) ?? false);
        if (exists) return false;

        var jobs = _file.Jobs.Select(j => string.Equals(j.Group?.Trim(), oldTrimmed, StringComparison.Ordinal)
            ? j with { Group = newTrimmed } : j).ToList();
        var groups = (_file.Groups ?? Array.Empty<ScheduleGroupConfig>())
            .Select(g => g.Name == oldTrimmed ? g with { Name = newTrimmed } : g)
            .ToList();
        var next = _file with { Jobs = jobs, Groups = groups };
        try
        {
            _store.Save(next);
        }
        catch (Exception ex)
        {
            ErrorText = $"グループ名を変更できませんでした: {ex.Message}";
            return false;
        }
        _file = next;
        _runner.SetJobs(_file.Jobs, _file.GraceMinutes, _file.Groups);
        RebuildItems();
        RefreshTexts();
        return true;
    }

    /// <summary>グループを削除し、所属していた予約を未分類へ戻して保存する。</summary>
    /// <param name="groupName">削除するグループ名</param>
    /// <returns>削除できたらtrue</returns>
    public bool DeleteGroup(string groupName)
    {
        var trimmed = (groupName ?? "").Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed == "未分類") return false;
        if (_loadFailed)
        {
            ErrorText = $"予約のファイルを読めないため、保存しませんでした({_store.Path})";
            return false;
        }
        var hasJobs = _file.Jobs.Any(j => string.Equals(j.Group?.Trim(), trimmed, StringComparison.Ordinal));
        var hasConfig = _file.Groups?.Any(g => string.Equals(g.Name, trimmed, StringComparison.Ordinal)) ?? false;
        if (!hasJobs && !hasConfig) return false;

        var jobs = _file.Jobs.Select(j => string.Equals(j.Group?.Trim(), trimmed, StringComparison.Ordinal)
            ? j with { Group = null, NextJobId = null } : j).ToList();
        var groups = (_file.Groups ?? Array.Empty<ScheduleGroupConfig>())
            .Where(g => !string.Equals(g.Name, trimmed, StringComparison.Ordinal))
            .ToList();
        var next = _file with { Jobs = jobs, Groups = groups };
        try
        {
            _store.Save(next);
        }
        catch (Exception ex)
        {
            ErrorText = $"グループを削除できませんでした: {ex.Message}";
            return false;
        }
        _file = next;
        _runner.SetJobs(_file.Jobs, _file.GraceMinutes, _file.Groups);
        RebuildItems();
        RefreshTexts();
        return true;
    }

    /// <summary>追加・編集の窓の状態を作る。選べるモデルと表示名は、いま見ている会議室の設定を使う。</summary>
    /// <param name="job">編集する予約(新しく足すならnull)</param>
    /// <returns>編集の状態</returns>
    public ScheduleEditViewModel CreateEditor(ScheduledJob? job) =>
        new(job, _clock, agentId =>
            _rooms.Current.Members.FirstOrDefault(m => m.Participant.Id == agentId)?.ModelOptions.ToList()
            ?? new List<ModelOption>(),
            ResolveAgentName);

    /// <summary>ループ設定画面から工程を追加・編集するためのエディタを作る。</summary>
    /// <param name="job">編集対象の工程(新規ならnull)</param>
    /// <param name="groupName">所属グループ名</param>
    public StepEditViewModel CreateStepEditor(ScheduledJob? job, string groupName)
    {
        var workDir = _getWorkDir?.Invoke() ?? "";
        var roster = _scanRoster?.Invoke() ?? Array.Empty<RosterMember>();
        var instructions = InstructionScanner.Scan(workDir);
        return new StepEditViewModel(
            job,
            groupName,
            agentId => _rooms.Current.Members.FirstOrDefault(m => m.Participant.Id == agentId)?.ModelOptions.ToList()
                ?? new List<ModelOption>(),
            ResolveAgentName,
            roster,
            instructions);
    }

    /// <summary>予約の一覧を保存して、時計役と画面の一覧に反映する(保存に失敗したら、画面の一覧は変えず、知らせる)。</summary>
    /// <param name="jobs">新しい予約の一覧</param>
    /// <param name="rebuild">保存できたあと、画面の一覧を作り直すか</param>
    /// <returns>保存できたらtrue</returns>
    private bool Persist(List<ScheduledJob> jobs, bool rebuild = true)
    {
        if (_loadFailed)
        {
            // 読めなかったファイルは、直してもらうまで触らない(いま保存すると、それまでの予約がすべて消える)
            ErrorText = $"予約のファイルを読めないため、保存しませんでした。ファイルを直してから「読み直す」を押してください({_store.Path})";
            RebuildItems();
            RefreshTexts();
            return false;
        }
        var next = _file with { Jobs = jobs };
        try
        {
            _store.Save(next);
        }
        catch (Exception ex)
        {
            ErrorText = $"予約を保存できませんでした: {ex.Message}";
            RebuildItems(); // 画面のON/OFFなどを、保存されている状態に戻す
            RefreshTexts();
            return false;
        }
        _file = next;
        _runner.SetJobs(_file.Jobs, _file.GraceMinutes, _file.Groups);
        if (rebuild)
        {
            RebuildItems();
            RefreshTexts();
        }
        return true;
    }

    /// <summary>画面の一覧を、いまの予約から作り直す。</summary>
    private void RebuildItems()
    {
        Items.Clear();
        foreach (var job in _file.Jobs)
        {
            var item = new ScheduleItemViewModel(this, job);
            item.IsRunning = _running.Contains(job.Id);
            Items.Add(item);
        }
    }

    private async Task RunAsync(ScheduledJob job, DateTime scheduledAt, bool manual, bool chainManual = false,
        string? groupName = null, int stepIndex = -1, int? remainingSteps = null)
    {
        var gName = ResolveGroupNameForExecution(job, groupName);
        if (!_running.Add(job.Id))
        {
            var now = _clock();
            var skipRunId = !string.IsNullOrEmpty(gName) && _groupRunIds.TryGetValue(gName, out var existingRunId) ? existingRunId : null;
            Record(new ScheduleRunRecord(job.Id, job.Name, scheduledAt, now, now, ScheduleRunRecord.Skipped,
                "前の実行がまだ終わっていないため、見送りました。", manual, "", gName, skipRunId));
            return;
        }
        _abortedJobs.Remove(job.Id);
        _runningStarted[job.Id] = _clock();
        SetRunning(job.Id, true);
        TimelineChanged?.Invoke();
        ScheduledJob? immediateNext = null;
        (string? GroupName, int StepIndex, int? RemainingSteps) nextCtx = (null, -1, null);
        var nextScheduledAt = _clock();
        try
        {
            var runId = string.IsNullOrEmpty(gName) ? null : EnsureGroupRunId(gName);
            var basePrompt = InstructionScanner.ComposePrompt(job, _getWorkDir?.Invoke(), _scanRoster?.Invoke());
            var effectivePrompt = BuildGroupContextPrompt(gName, basePrompt);
            var runJob = effectivePrompt == job.Prompt ? job : job with { Prompt = effectivePrompt };
            var (rawRecord, lastReply) = await _rooms.RunScheduledWithReplyAsync(runJob, scheduledAt, manual, _clock);
            var record = string.IsNullOrEmpty(gName) ? rawRecord : rawRecord with { GroupName = gName, GroupRunId = runId };

            var aborted = _abortedJobs.Remove(job.Id);
            var ok = !aborted && record.Result == ScheduleRunRecord.Ok;
            nextScheduledAt = _clock();
            if (!aborted)
            {
                if (!string.IsNullOrEmpty(gName))
                    AppendGroupDigest(gName, record, lastReply);
                _runner.CompleteJob(job, ok, nextScheduledAt, chainManual, gName, stepIndex, remainingSteps, record.LogPath);
                if (!string.IsNullOrEmpty(gName) && remainingSteps is <= 1 && !_runner.IsWaitingApproval(job.Id))
                    ClearGroupSession(gName);
            }
            Record(record);

            if (ok)
            {
                var readyItem = Items.FirstOrDefault(i => _runner.GetPendingRun(i.Job.Id) is { } t && t <= nextScheduledAt);
                if (readyItem is not null)
                {
                    immediateNext = readyItem.Job;
                    nextCtx = _runner.GetPendingContext(immediateNext.Id);
                    _runner.CancelPending(immediateNext.Id);
                }
            }
        }
        finally
        {
            _running.Remove(job.Id);
            _runningStarted.Remove(job.Id);
            SetRunning(job.Id, false);
            TimelineChanged?.Invoke();
        }

        if (immediateNext is not null)
        {
            await RunAsync(immediateNext, nextScheduledAt, manual: chainManual, chainManual: chainManual,
                nextCtx.GroupName, nextCtx.StepIndex, nextCtx.RemainingSteps);
        }
    }

    private string? ResolveGroupNameForExecution(ScheduledJob job, string? groupName)
    {
        if (!string.IsNullOrWhiteSpace(groupName)) return groupName.Trim();
        if (!string.IsNullOrWhiteSpace(job.Group)) return job.Group.Trim();
        return (_file.Groups ?? Array.Empty<ScheduleGroupConfig>())
            .FirstOrDefault(g => g.Steps?.Any(s => s.JobId == job.Id) == true)?.Name;
    }

    private string EnsureGroupRunId(string groupName)
    {
        if (_groupRunIds.TryGetValue(groupName, out var existing)) return existing;
        ResetGroupSession(groupName);
        return _groupRunIds[groupName];
    }

    private void ResetGroupSession(string groupName)
    {
        _groupRunIds[groupName] = $"{_clock():yyyyMMdd_HHmmss}_{Guid.NewGuid().ToString("N")[..6]}";
        _groupDigests[groupName] = new List<GroupStepDigest>();
        _groupHumanFeedback.Remove(groupName);
    }

    private void ClearGroupSession(string groupName)
    {
        _groupRunIds.Remove(groupName);
        _groupDigests.Remove(groupName);
        _groupHumanFeedback.Remove(groupName);
        _groupLastRewinds.Remove(groupName);
    }

    /// <summary>グループの共有ボードパスを絶対パスへ解決する(未設定ならnull)。</summary>
    public string? ResolveSharedBoardPath(string? groupName)
    {
        if (string.IsNullOrWhiteSpace(groupName)) return null;
        var cfg = GetGroupConfig(groupName);
        return ResolvePath(cfg.SharedBoardPath);
    }

    /// <summary>指定パス(空なら自動生成名)の共有ボード(.md)を作成してパスを返す。</summary>
    /// <param name="groupName">グループ名</param>
    /// <param name="rawPath">画面入力のパス(空なら作業フォルダ配下に自動生成)</param>
    /// <param name="topic">お題(テンプレート初期値に使用)</param>
    /// <returns>作成または既存の絶対パス(失敗時はnull)</returns>
    public string? EnsureSharedBoardFile(string groupName, string? rawPath, string? topic)
    {
        var workDir = _getWorkDir?.Invoke();
        var candidate = rawPath?.Trim();
        if (string.IsNullOrWhiteSpace(candidate))
        {
            var safeName = string.Concat((groupName ?? "loop").Select(c => System.IO.Path.GetInvalidFileNameChars().Contains(c) ? '_' : c));
            var baseDir = !string.IsNullOrWhiteSpace(workDir) && System.IO.Directory.Exists(workDir)
                ? workDir
                : System.IO.Path.GetDirectoryName(_store.Path) ?? AppContext.BaseDirectory;
            candidate = System.IO.Path.Combine(baseDir, $"loop_board_{safeName}.md");
        }
        var fullPath = ResolvePath(candidate);
        if (string.IsNullOrWhiteSpace(fullPath)) return null;
        try
        {
            var dir = System.IO.Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir)) System.IO.Directory.CreateDirectory(dir);
            if (!System.IO.File.Exists(fullPath))
            {
                var topicLine = string.IsNullOrWhiteSpace(topic) ? "（ここに対象フォルダ・仕様書・ゴールを記入）" : topic.Trim();
                var content = $"""
                    # 共有ボード: {groupName}

                    ## 今回の目的・前提
                    {topicLine}

                    ## 各工程の引き継ぎ（要点3〜5行＋成果物・詳細へのリンク）
                    - 

                    ## 人間からの指示・メモ
                    - 
                    """;
                System.IO.File.WriteAllText(fullPath, content, new System.Text.UTF8Encoding(false));
            }
            return fullPath;
        }
        catch (Exception ex)
        {
            ErrorText = $"共有ボードを作成できませんでした: {ex.Message}";
            return null;
        }
    }

    private string? ResolvePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        var trimmed = rawPath.Trim();
        if (System.IO.Path.IsPathRooted(trimmed)) return trimmed;
        var workDir = _getWorkDir?.Invoke();
        return string.IsNullOrWhiteSpace(workDir) ? trimmed : System.IO.Path.GetFullPath(System.IO.Path.Combine(workDir, trimmed));
    }

    private void AppendHumanNoteToSharedBoard(string? groupName, string heading, string note)
    {
        var path = ResolveSharedBoardPath(groupName);
        if (string.IsNullOrWhiteSpace(path) || !System.IO.File.Exists(path)) return;
        try
        {
            var entry = $"\n\n### {heading}\n{note}\n";
            System.IO.File.AppendAllText(path, entry, new System.Text.UTF8Encoding(false));
        }
        catch
        {
            // 共有ボードへの追記失敗で進行を止めない
        }
    }

    private void AppendGroupDigest(string groupName, ScheduleRunRecord record, string? lastReply)
    {
        if (!_groupDigests.TryGetValue(groupName, out var list))
        {
            list = new List<GroupStepDigest>();
            _groupDigests[groupName] = list;
        }
        list.Add(new GroupStepDigest(
            record.JobName,
            record.StartedAt,
            record.FinishedAt,
            record.Result,
            FormatReplyExcerpt(lastReply),
            record.LogPath));
        while (list.Count > MaxGroupDigests) list.RemoveAt(0);
    }

    internal string BuildGroupContextPrompt(string? groupName, string basePrompt)
    {
        if (string.IsNullOrEmpty(groupName)) return basePrompt;

        var headerSections = new List<string>();
        var cfg = GetGroupConfig(groupName);
        var boardPath = ResolvePath(cfg.SharedBoardPath);
        if (!string.IsNullOrWhiteSpace(cfg.Topic) || !string.IsNullOrWhiteSpace(boardPath))
        {
            var ctxLines = new List<string> { $"[この輪の共通前提 | グループ: {groupName}]" };
            if (!string.IsNullOrWhiteSpace(cfg.Topic))
                ctxLines.Add($"今回の目的: {cfg.Topic.Trim()}");
            if (!string.IsNullOrWhiteSpace(boardPath))
            {
                ctxLines.Add($"共有ボード: {boardPath}");
                ctxLines.Add("※まず共有ボードを読んで前提と前工程の引き継ぎを確認し、作業完了後は自分の担当分の要点（3〜5行）と成果物・ログへのリンクを同ファイルへ追記・更新してください。");
            }
            headerSections.Add(string.Join("\n", ctxLines));
        }

        if (_groupHumanFeedback.Remove(groupName, out var feedback) && !string.IsNullOrWhiteSpace(feedback))
            headerSections.Add(feedback);

        var result = headerSections.Count > 0
            ? string.Join("\n\n", headerSections) + "\n\n" + basePrompt
            : basePrompt;

        if (!_groupDigests.TryGetValue(groupName, out var list) || list.Count == 0)
            return result;

        var runId = _groupRunIds.TryGetValue(groupName, out var id) ? id : "";
        var lines = new List<string>
        {
            $"[この輪の実行記録 | グループ: {groupName} | RunId: {runId}]"
        };
        for (var i = 0; i < list.Count; i++)
        {
            var d = list[i];
            var status = d.Result switch
            {
                ScheduleRunRecord.Ok => "返答あり",
                ScheduleRunRecord.Error => "実行エラー",
                _ => "見送り",
            };
            var excerptPart = string.IsNullOrEmpty(d.Excerpt) ? "" : $" | 抜粋: {d.Excerpt}";
            var logPart = string.IsNullOrEmpty(d.LogPath) ? " | ログ: (なし)" : $" | ログ: {d.LogPath}";
            lines.Add($"{i + 1}. {d.JobName} ({d.StartedAt:HH:mm}-{d.FinishedAt:HH:mm}) | {status}{excerptPart}{logPart}");
        }
        lines.Add("※抜粋で切れている詳細は、記載の『ログ:』または共有ボードのパスを読んで確認してください。");
        return result + "\n\n" + string.Join("\n", lines);
    }

    /// <summary>AI返答の本文を工程目次向けの1行抜粋(末尾150文字)に整える。</summary>
    public static string FormatReplyExcerpt(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return "";
        var normalized = string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim();
        if (normalized.Length <= MaxExcerptChars) return normalized;
        return "..." + normalized[^MaxExcerptChars..];
    }

    private void SetRunning(string jobId, bool running)
    {
        foreach (var item in Items.Where(i => i.Job.Id == jobId)) item.IsRunning = running;
    }

    /// <summary>結果を履歴ファイルと画面に足す。</summary>
    private void Record(ScheduleRunRecord record)
    {
        try
        {
            _store.AppendHistory(_store.HistoryPath(_file), record);
        }
        catch (Exception ex)
        {
            ErrorText = $"実行の記録を書けませんでした: {ex.Message}";
        }
        History.Insert(0, record);
        RefreshTexts();
    }

    private void RefreshHistory()
    {
        History.Clear();
        foreach (var r in _store.ReadRecentHistory(_store.HistoryPath(_file), 50)) History.Add(r);
    }

    /// <summary>各行の「次の時刻」「最後の結果」の表示を作り直す。</summary>
    private void RefreshTexts()
    {
        var now = _clock();
        foreach (var item in Items)
        {
            item.IsWaitingApproval = _runner.IsWaitingApproval(item.Job.Id);
            var error = _runner.CronError(item.Job.Id);
            var next = _runner.NextRun(item.Job, now);
            item.NextRunText = error.Length > 0 ? "⚠ " + error
                : item.IsWaitingApproval ? "⏸ 確認待ち(HITL)"
                : !_runner.IsEffectiveEnabled(item.Job) ? "止まっています"
                : next is null ? "(次の予定なし)"
                : next.Value.ToString("M/d(ddd) HH:mm");
            var last = History.FirstOrDefault(r => r.JobId == item.Job.Id);
            item.LastResultText = last is null ? "まだ実行していません"
                : $"{last.StartedAt:M/d HH:mm} {last.ResultLabel}" + (last.Note.Length > 0 ? $"({last.Note})" : "");
        }
        TimelineChanged?.Invoke();
    }

}
