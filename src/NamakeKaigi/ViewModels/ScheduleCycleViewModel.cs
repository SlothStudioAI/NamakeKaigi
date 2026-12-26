using System.Collections.ObjectModel;
using System.Windows.Input;
using NamakeKaigi.Models;
using NamakeKaigi.Services;

namespace NamakeKaigi.ViewModels;

/// <summary>円形サイクル図上の1工程の状態。</summary>
public enum CycleNodeStatus
{
    Disabled,
    Scheduled,
    PendingNext,
    Running,
    WaitingApproval,
    Completed,
    Error,
}

/// <summary>円形サイクル図上の1つの工程ノード。</summary>
public sealed class CycleNodeViewModel
{
    public required string JobId { get; init; }
    public required string Name { get; init; }
    public required string GroupName { get; init; }
    public required int Order { get; init; }
    public required double AngleDeg { get; init; }
    public required double X { get; init; }
    public required double Y { get; init; }
    public required CycleNodeStatus Status { get; init; }
    public required string StatusText { get; init; }
    public required bool RequireApproval { get; init; }
    public bool IsUserTask { get; init; }
    public int StepIndex { get; init; }
    public required string NextHint { get; init; }
    public required ScheduledJob Job { get; init; }
}

/// <summary>グループ流れビルダー上の1工程(順番・待機分数・HITL確認を編集する行)。</summary>
public sealed class GroupFlowStepViewModel : ViewModelBase
{
    private readonly Action _onChanged;
    private int _order;
    private int _delayMinutes;
    private bool _requireApproval;
    private bool _enabled;

    /// <summary>流れの1行を作る。</summary>
    public GroupFlowStepViewModel(ScheduledJob job, int order, Action onChanged, int? delayMinutes = null, bool? requireApproval = null, bool? enabled = null)
    {
        Job = job;
        _order = order;
        _delayMinutes = Math.Max(0, delayMinutes ?? job.DelayMinutes);
        _requireApproval = requireApproval ?? job.RequireApproval;
        _enabled = enabled ?? true;
        _onChanged = onChanged;
    }

    /// <summary>元の予約。</summary>
    public ScheduledJob Job { get; private set; }

    /// <summary>予約ID。</summary>
    public string JobId => Job.Id;

    /// <summary>予約名。</summary>
    public string Name => Job.Name;

    /// <summary>サブエージェントや指示書が設定されている場合の要約ラベル(未設定なら空)。</summary>
    public string StepTagText
    {
        get
        {
            var tags = new List<string>();
            if (!string.IsNullOrWhiteSpace(Job.SubAgentName)) tags.Add($"🎭 {Services.StepPresets.ShortPersonalityLabel(Job.SubAgentName)}");
            if (!string.IsNullOrWhiteSpace(Job.InstructionPath)) tags.Add($"📄 {Services.StepPresets.ShortInstructionLabel(Job.InstructionPath)}");
            return string.Join("  ", tags);
        }
    }

    /// <summary>工程編集ダイアログで更新された予約内容を反映する。</summary>
    /// <param name="updated">新しい予約内容</param>
    public void UpdateJob(ScheduledJob updated)
    {
        Job = updated;
        _delayMinutes = Math.Max(0, updated.DelayMinutes);
        _requireApproval = updated.RequireApproval;
        Raise(nameof(Job));
        Raise(nameof(Name));
        Raise(nameof(StepTagText));
        Raise(nameof(DelayMinutes));
        Raise(nameof(RequireApproval));
    }

    /// <summary>表示用の順番(1始まり)。</summary>
    public int Order
    {
        get => _order;
        set => Set(ref _order, value);
    }

    /// <summary>次工程までの待機分数。</summary>
    public int DelayMinutes
    {
        get => _delayMinutes;
        set
        {
            var clamped = Math.Max(0, value);
            if (Set(ref _delayMinutes, clamped)) _onChanged();
        }
    }

    /// <summary>完了後に人の確認(HITL)を待つならtrue。</summary>
    public bool RequireApproval
    {
        get => _requireApproval;
        set
        {
            if (Set(ref _requireApproval, value)) _onChanged();
        }
    }

    /// <summary>この工程を実行対象にするならtrue(falseなら今回スキップ)。</summary>
    public bool Enabled
    {
        get => _enabled;
        set
        {
            if (Set(ref _enabled, value)) _onChanged();
        }
    }
}

/// <summary>グループ選択タブ1件。</summary>
public sealed class ScheduleGroupTab : ViewModelBase
{
    private bool _isSelected;
    private bool _isRenaming;
    private string _editingName = "";

    public ScheduleGroupTab(string name, int count, int enabledCount, bool hasWaitingApproval, bool isSelected, bool isGroupEnabled = false)
    {
        Name = name;
        Count = count;
        EnabledCount = enabledCount;
        HasWaitingApproval = hasWaitingApproval;
        IsGroupEnabled = isGroupEnabled;
        _isSelected = isSelected;
        _editingName = name;
    }

    public string Name { get; }
    public int Count { get; }
    public int EnabledCount { get; }
    public bool HasWaitingApproval { get; }
    public bool IsGroupEnabled { get; }

    /// <summary>選択中のタブならtrue。</summary>
    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    /// <summary>タブ名をその場で編集中ならtrue。</summary>
    public bool IsRenaming
    {
        get => _isRenaming;
        set => Set(ref _isRenaming, value);
    }

    /// <summary>編集中の新しいグループ名。</summary>
    public string EditingName
    {
        get => _editingName;
        set => Set(ref _editingName, value ?? "");
    }

    /// <summary>タブ名の変更モードに入る。</summary>
    public void BeginRename()
    {
        EditingName = Name;
        IsRenaming = true;
    }

    /// <summary>タブ名の変更をキャンセルする。</summary>
    public void CancelRename()
    {
        EditingName = Name;
        IsRenaming = false;
    }
}

/// <summary>
/// 「グループ別・円形自動実行ウィンドウ(HITL)」の状態。
/// グループの作成・名前変更・工程の追加/並び替え/待機分数/HITL/輪(ループ)設定・開始時刻を1か所で編集し、
/// 円形サイクル図をリアルタイムにプレビュー＆HITL操作を行う。
/// </summary>
public sealed class ScheduleCycleViewModel : ViewModelBase
{
    public const double CanvasSize = 460;
    public const double Center = CanvasSize / 2.0;
    public const double Radius = 176;
    private const int CronPreviewCount = 3;

    private readonly ScheduleViewModel _schedule;
    private readonly Func<DateTime> _clock;
    private readonly Action? _activateMainWindow;
    private readonly Func<string, int, bool>? _confirmDeleteGroup;
    private readonly Action<string>? _openApprovalDetail;
    private readonly HashSet<string> _draftGroups = new();
    private string _selectedGroup = "";
    private string _newGroupName = "";
    private CycleNodeViewModel? _selectedNode;
    private string _centerTitle = "";
    private string _centerDetail = "";
    private string? _pendingApprovalJobId;
    private bool _isSelectedGroupAllEnabled;
    private string _groupCron = "";
    private string? _groupStartJobId;
    private bool _groupConfigEnabled = true;
    private string _groupCronStatus = "";
    private string _groupCronPreview = "";
    private string _groupTopic = "";
    private string _groupSharedBoardPath = "";
    private string _approvalComment = "";
    private bool _isLoopCycle = true;
    private ScheduledJob? _selectedJobToAdd;
    private string _flowValidationError = "";
    private bool _isGroupActive;
    private bool _isGroupRunningOrWaiting;
    private bool _hasUnsavedChanges;
    private bool _suppressTimelineRefresh;

    /// <summary>円形サイクル画面の状態を作る。</summary>
    /// <param name="schedule">自動実行の状態</param>
    /// <param name="clock">現在時刻を返す関数</param>
    /// <param name="activateMainWindow">メイン画面(会議室)を前面に出す処理</param>
    /// <param name="confirmDeleteGroup">グループ削除時の確認コールバック(名前, 工程数)</param>
    /// <param name="openApprovalDetail">承認待ちの詳細ウィンドウを開くコールバック(JobId)</param>
    public ScheduleCycleViewModel(ScheduleViewModel schedule, Func<DateTime> clock, Action? activateMainWindow = null, Func<string, int, bool>? confirmDeleteGroup = null, Action<string>? openApprovalDetail = null)
    {
        _schedule = schedule;
        _clock = clock;
        _activateMainWindow = activateMainWindow;
        _confirmDeleteGroup = confirmDeleteGroup;
        _openApprovalDetail = openApprovalDetail;
        ApproveCommand = new RelayCommand(ApprovePending, () => _pendingApprovalJobId is not null);
        RejectCommand = new RelayCommand(RejectPending, () => _pendingApprovalJobId is not null);
        RetryStepCommand = new RelayCommand(() => RewindPending(0), () => _pendingApprovalJobId is not null);
        RewindPrevStepCommand = new RelayCommand(() => RewindPending(-1), () => _pendingApprovalJobId is not null && _schedule.CanRewindPrevious(_pendingApprovalJobId));
        OpenApprovalRoomCommand = new RelayCommand(OpenApprovalRoom, CanOpenApprovalRoom);
        CreateOrOpenSharedBoardCommand = new RelayCommand(CreateOrOpenSharedBoard, () => CanConfigureGroup && CanEditFlow);
        ToggleGroupCommand = new RelayCommand(ToggleSelectedGroup, () => Nodes.Count > 0);
        RunSelectedCommand = new RelayCommand(RunSelected, () => _selectedNode is not null && !_schedule.Items.FirstOrDefault(i => i.Job.Id == _selectedNode.JobId)?.IsRunning == true);
        RunGroupCommand = new RelayCommand(RunGroupNow, CanRunGroupNow);
        EmergencyStopCommand = new RelayCommand(EmergencyStopGroup, () => IsGroupRunningOrWaiting);
        SaveGroupConfigCommand = new RelayCommand(SaveGroupFlow, CanSaveGroupFlow);
        CreateGroupCommand = new RelayCommand(CreateGroup);
        AddJobToGroupCommand = new RelayCommand(AddSelectedJobToGroup, () => CanEditFlow && _selectedJobToAdd is not null);
        _schedule.TimelineChanged += OnTimelineChanged;
        Refresh();
    }

    /// <summary>グループ一覧。</summary>
    public ObservableCollection<ScheduleGroupTab> Groups { get; } = new();

    /// <summary>選択中グループの円周ノード一覧(リアルタイムプレビュー)。</summary>
    public ObservableCollection<CycleNodeViewModel> Nodes { get; } = new();

    /// <summary>選択中グループの流れ編集行一覧。</summary>
    public ObservableCollection<GroupFlowStepViewModel> FlowSteps { get; } = new();

    /// <summary>このグループに追加できる他タスク一覧。</summary>
    public ObservableCollection<ScheduledJob> AvailableJobsToAdd { get; } = new();

    /// <summary>開始タスク欄の選択肢(先頭は「（1番目から開始）」)。</summary>
    public ObservableCollection<StartStepOption> StartStepOptions { get; } = new();

    /// <summary>選択中のグループ名。</summary>
    public string SelectedGroup
    {
        get => _selectedGroup;
        set
        {
            if (!Set(ref _selectedGroup, value ?? "")) return;
            foreach (var g in Groups) g.IsSelected = g.Name == _selectedGroup;
            LoadSelectedGroup();
        }
    }

    /// <summary>新規作成するグループ名。</summary>
    public string NewGroupName
    {
        get => _newGroupName;
        set
        {
            if (Set(ref _newGroupName, value ?? "")) ((RelayCommand)CreateGroupCommand).RaiseCanExecuteChanged();
        }
    }

    /// <summary>追加対象として選ばれている予約。</summary>
    public ScheduledJob? SelectedJobToAdd
    {
        get => _selectedJobToAdd;
        set
        {
            if (Set(ref _selectedJobToAdd, value)) ((RelayCommand)AddJobToGroupCommand).RaiseCanExecuteChanged();
        }
    }

    /// <summary>最後を先頭に戻して輪(ループ)にするならtrue。</summary>
    public bool IsLoopCycle
    {
        get => _isLoopCycle;
        set
        {
            if (!Set(ref _isLoopCycle, value)) return;
            OnFlowDraftChanged();
        }
    }

    /// <summary>流れ設定の検証エラー(なければ空)。</summary>
    public string FlowValidationError
    {
        get => _flowValidationError;
        private set
        {
            if (!Set(ref _flowValidationError, value)) return;
            ((RelayCommand)SaveGroupConfigCommand).RaiseCanExecuteChanged();
            ((RelayCommand)RunGroupCommand).RaiseCanExecuteChanged();
        }
    }

    /// <summary>選択中のグループがすべてONならtrue。</summary>
    public bool IsSelectedGroupAllEnabled
    {
        get => _isSelectedGroupAllEnabled;
        private set => Set(ref _isSelectedGroupAllEnabled, value);
    }

    /// <summary>選択中のグループが稼働中(1件でもON・実行中・承認待ち・待機中)ならtrue。</summary>
    public bool IsGroupActive
    {
        get => _isGroupActive;
        private set
        {
            if (!Set(ref _isGroupActive, value)) return;
            Raise(nameof(CanEditFlow));
            ((RelayCommand)AddJobToGroupCommand).RaiseCanExecuteChanged();
            ((RelayCommand)SaveGroupConfigCommand).RaiseCanExecuteChanged();
        }
    }

    /// <summary>選択中のグループがいま実際に動いている(実行中・次工程待機中・HITL確認待ち)ならtrue。</summary>
    public bool IsGroupRunningOrWaiting
    {
        get => _isGroupRunningOrWaiting;
        private set
        {
            if (!Set(ref _isGroupRunningOrWaiting, value)) return;
            ((RelayCommand)EmergencyStopCommand).RaiseCanExecuteChanged();
            ((RelayCommand)RunGroupCommand).RaiseCanExecuteChanged();
        }
    }

    /// <summary>選択中のグループが停止中で流れを編集できるならtrue。</summary>
    public bool CanEditFlow => CanConfigureGroup && !IsGroupActive;

    /// <summary>円上で選択されているノード。</summary>
    public CycleNodeViewModel? SelectedNode
    {
        get => _selectedNode;
        set
        {
            if (Set(ref _selectedNode, value)) ((RelayCommand)RunSelectedCommand).RaiseCanExecuteChanged();
        }
    }

    /// <summary>円の中央に出す見出し。</summary>
    public string CenterTitle
    {
        get => _centerTitle;
        private set => Set(ref _centerTitle, value);
    }

    /// <summary>円の中央に出す補足。</summary>
    public string CenterDetail
    {
        get => _centerDetail;
        private set => Set(ref _centerDetail, value);
    }

    /// <summary>HITL確認待ちがあるならtrue。</summary>
    public bool HasPendingApproval => _pendingApprovalJobId is not null;

    /// <summary>選択中グループが設定可能な名前付きグループ(「未分類」以外)ならtrue。</summary>
    public bool CanConfigureGroup => !string.IsNullOrEmpty(_selectedGroup) && _selectedGroup != "未分類";

    /// <summary>工程や開始タスクに未保存の変更があるならtrue。</summary>
    public bool HasUnsavedChanges => _hasUnsavedChanges;

    private void SetUnsavedChanges(bool value)
    {
        if (!Set(ref _hasUnsavedChanges, value, nameof(HasUnsavedChanges))) return;
        ((RelayCommand)RunGroupCommand).RaiseCanExecuteChanged();
    }

    /// <summary>グループの開始時刻(cron式)。</summary>
    public string GroupCron
    {
        get => _groupCron;
        set
        {
            if (!Set(ref _groupCron, value ?? "")) return;
            SetUnsavedChanges(true);
            ValidateGroupCron();
        }
    }

    /// <summary>グループの開始時に最初に動かす予約の識別名。</summary>
    public string? GroupStartJobId
    {
        get => _groupStartJobId;
        set
        {
            if (Set(ref _groupStartJobId, value)) SetUnsavedChanges(true);
        }
    }

    /// <summary>グループの自動開始を有効にするか。</summary>
    public bool GroupConfigEnabled
    {
        get => _groupConfigEnabled;
        set
        {
            if (Set(ref _groupConfigEnabled, value)) SetUnsavedChanges(true);
        }
    }

    /// <summary>グループcronのエラー表示(問題なければ空)。</summary>
    public string GroupCronStatus
    {
        get => _groupCronStatus;
        private set
        {
            if (Set(ref _groupCronStatus, value)) ((RelayCommand)SaveGroupConfigCommand).RaiseCanExecuteChanged();
        }
    }

    /// <summary>グループの開始時刻(cron式)の次回予定プレビュー。</summary>
    public string GroupCronPreview
    {
        get => _groupCronPreview;
        private set => Set(ref _groupCronPreview, value);
    }

    /// <summary>このグループ(輪)の共通お題・ゴール(全工程の先頭に注入)。</summary>
    public string GroupTopic
    {
        get => _groupTopic;
        set
        {
            if (Set(ref _groupTopic, value)) SetUnsavedChanges(true);
        }
    }

    /// <summary>グループ共有ボード(.md)のファイルパス。</summary>
    public string GroupSharedBoardPath
    {
        get => _groupSharedBoardPath;
        set
        {
            if (Set(ref _groupSharedBoardPath, value)) SetUnsavedChanges(true);
        }
    }

    /// <summary>HITL 承認・差し戻し時に添えるコメント(任意)。</summary>
    public string ApprovalComment
    {
        get => _approvalComment;
        set => Set(ref _approvalComment, value);
    }

    /// <summary>現在選択中グループの直近の差し戻し情報(なければnull)。</summary>
    public ScheduleViewModel.GroupRewindInfo? LastRewind => _schedule.GetLastRewind(_selectedGroup);

    public ICommand ApproveCommand { get; }
    public ICommand RejectCommand { get; }
    public ICommand RetryStepCommand { get; }
    public ICommand RewindPrevStepCommand { get; }
    public ICommand OpenApprovalRoomCommand { get; }
    public ICommand CreateOrOpenSharedBoardCommand { get; }
    public ICommand ToggleGroupCommand { get; }
    public ICommand RunSelectedCommand { get; }
    public ICommand RunGroupCommand { get; }
    public ICommand EmergencyStopCommand { get; }
    public ICommand SaveGroupConfigCommand { get; }
    public ICommand CreateGroupCommand { get; }
    public ICommand AddJobToGroupCommand { get; }

    /// <summary>グループとノードの状態を最新化する。</summary>
    public void Refresh()
    {
        RefreshTabsOnly();
        LoadSelectedGroup();
    }

    /// <summary>稼働中のグループを表示しているときだけ定期リロードを行う。</summary>
    public void RefreshIfRunning()
    {
        if (IsGroupActive) Refresh();
    }

    private void OnTimelineChanged()
    {
        if (_suppressTimelineRefresh)
        {
            RefreshTabsOnly();
            return;
        }
        // 停止中で未保存の編集があるときは、他グループの自動実行で入力内容が消えないようタブ件数のみ更新する
        if (!IsGroupActive && _hasUnsavedChanges)
        {
            RefreshTabsOnly();
            return;
        }
        Refresh();
    }

    private void RefreshTabsOnly()
    {
        var waitingIds = _schedule.WaitingApprovals.Select(a => a.JobId).ToHashSet();
        var byGroup = _schedule.Items
            .Where(i => i.GroupDisplayName != "未分類")
            .GroupBy(i => i.GroupDisplayName)
            .ToDictionary(g => g.Key, g => g.ToList());
        var configNames = _schedule.GroupConfigs
            .Select(g => g.Name)
            .Where(n => !string.IsNullOrWhiteSpace(n) && n != "未分類");
        var allNames = byGroup.Keys.Concat(configNames).Concat(_draftGroups).Distinct().ToList();

        Groups.Clear();
        foreach (var name in allNames)
        {
            var list = byGroup.TryGetValue(name, out var l) ? l : new List<ScheduleItemViewModel>();
            var cfg = _schedule.GetGroupConfig(name);
            var stepCount = cfg.Steps is { Count: > 0 } ? cfg.Steps.Count : list.Count;
            var hasWaiting = cfg.Steps is { Count: > 0 }
                ? cfg.Steps.Any(s => waitingIds.Contains(s.JobId))
                : list.Any(x => waitingIds.Contains(x.Job.Id));
            var groupEnabled = _schedule.IsGroupEnabled(name);
            Groups.Add(new ScheduleGroupTab(name, stepCount, groupEnabled ? stepCount : 0,
                hasWaiting, name == _selectedGroup, groupEnabled));
        }

        if (Groups.Count == 0)
        {
            _selectedGroup = "";
            Raise(nameof(SelectedGroup));
        }
        else if (Groups.All(g => g.Name != _selectedGroup))
        {
            _selectedGroup = (Groups.FirstOrDefault(g => g.HasWaitingApproval) ?? Groups[0]).Name;
            foreach (var g in Groups) g.IsSelected = g.Name == _selectedGroup;
            Raise(nameof(SelectedGroup));
        }
    }

    /// <summary>タブの名前変更を確定する(下書きグループ・保存済みグループの両方に対応)。</summary>
    public void CommitRenameGroup(ScheduleGroupTab tab)
    {
        var newName = (tab.EditingName ?? "").Trim();
        tab.IsRenaming = false;
        if (string.IsNullOrEmpty(newName) || newName == "未分類" || newName == tab.Name) return;
        if (Groups.Any(g => g.Name == newName)) return;

        var wasSelected = _selectedGroup == tab.Name;
        if (_draftGroups.Remove(tab.Name))
        {
            _draftGroups.Add(newName);
            if (wasSelected) _selectedGroup = newName;
            RefreshTabsOnly();
            if (wasSelected) Raise(nameof(SelectedGroup));
            return;
        }

        if (_schedule.RenameGroup(tab.Name, newName))
        {
            if (wasSelected) _selectedGroup = newName;
            Refresh();
        }
    }

    /// <summary>流れビルダー上で工程を1つ上または下へ移動する。</summary>
    public void MoveStep(GroupFlowStepViewModel step, int delta)
    {
        var idx = FlowSteps.IndexOf(step);
        if (idx < 0) return;
        MoveStepTo(step, idx + delta);
    }

    /// <summary>流れビルダー上で工程を指定位置へ移動する(ドラッグ並び替え用)。</summary>
    public void MoveStepTo(GroupFlowStepViewModel step, int targetIndex)
    {
        if (!CanEditFlow) return;
        var idx = FlowSteps.IndexOf(step);
        if (idx < 0 || targetIndex < 0 || targetIndex >= FlowSteps.Count || idx == targetIndex) return;
        FlowSteps.Move(idx, targetIndex);
        RenumberSteps();
        OnFlowDraftChanged();
    }

    /// <summary>流れビルダーから工程を外す(グループから外れて未分類になる)。</summary>
    public void RemoveStep(GroupFlowStepViewModel step)
    {
        if (!CanEditFlow || !FlowSteps.Remove(step)) return;
        RenumberSteps();
        RefreshAvailableJobs();
        if (_groupStartJobId == step.JobId)
        {
            _groupStartJobId = FlowSteps.FirstOrDefault()?.JobId;
            Raise(nameof(GroupStartJobId));
        }
        OnFlowDraftChanged();
    }

    private void CreateGroup()
    {
        var typed = _newGroupName.Trim();
        var autoNamed = string.IsNullOrEmpty(typed);
        var name = autoNamed ? GenerateNewGroupName() : typed;
        if (name == "未分類") return;
        _draftGroups.Add(name);
        NewGroupName = "";
        Refresh();
        SelectedGroup = name;
        if (autoNamed) Groups.FirstOrDefault(g => g.Name == name)?.BeginRename();
    }

    private string GenerateNewGroupName()
    {
        const string baseName = "新しいグループ";
        if (Groups.All(g => g.Name != baseName)) return baseName;
        for (var i = 2; ; i++)
        {
            var candidate = $"{baseName} {i}";
            if (Groups.All(g => g.Name != candidate)) return candidate;
        }
    }

    /// <summary>グループを削除する(実行中・確認待ちは不可。保存済みグループは確認のうえ未分類に戻す)。</summary>
    /// <param name="tab">削除対象のグループタブ</param>
    /// <returns>削除できたらtrue</returns>
    public bool DeleteGroup(ScheduleGroupTab? tab)
    {
        if (tab is null || string.IsNullOrEmpty(tab.Name) || tab.Name == "未分類") return false;
        if (IsGroupBusy(tab.Name)) return false;

        if (_draftGroups.Remove(tab.Name))
        {
            Refresh();
            return true;
        }

        if (_confirmDeleteGroup is not null && !_confirmDeleteGroup(tab.Name, tab.Count)) return false;
        if (!_schedule.DeleteGroup(tab.Name)) return false;
        Refresh();
        return true;
    }

    private bool IsGroupBusy(string groupName)
    {
        var cfg = _schedule.GetGroupConfig(groupName);
        var stepIds = cfg.Steps?.Select(s => s.JobId).ToHashSet() ?? new HashSet<string>();
        return _schedule.Items.Any(i =>
            (i.GroupName == groupName || stepIds.Contains(i.Job.Id))
            && (i.IsRunning || i.IsWaitingApproval || _schedule.GetPendingRun(i.Job.Id) is not null));
    }

    private void AddSelectedJobToGroup()
    {
        if (!CanEditFlow || _selectedJobToAdd is null) return;
        var job = _selectedJobToAdd;
        FlowSteps.Add(new GroupFlowStepViewModel(job, FlowSteps.Count + 1, OnFlowDraftChanged));
        RefreshAvailableJobs();
        OnFlowDraftChanged();
    }

    /// <summary>現在のグループ向けに工程エディタを生成する。</summary>
    /// <param name="job">編集対象の工程(新規作成ならnull)</param>
    public StepEditViewModel CreateStepEditor(ScheduledJob? job) =>
        _schedule.CreateStepEditor(job, _selectedGroup);

    /// <summary>工程編集ダイアログで新規作成した工程を保存し、現在のグループ末尾に追加する。</summary>
    /// <param name="newJob">新規作成した工程</param>
    public void AddNewStep(ScheduledJob newJob)
    {
        if (!CanEditFlow) return;
        _suppressTimelineRefresh = true;
        try { _schedule.AddOrUpdate(newJob); }
        finally { _suppressTimelineRefresh = false; }
        FlowSteps.Add(new GroupFlowStepViewModel(newJob, FlowSteps.Count + 1, OnFlowDraftChanged));
        RefreshAvailableJobs();
        OnFlowDraftChanged();
    }

    /// <summary>工程編集ダイアログで更新した工程を保存し、表示中の工程へ反映する。</summary>
    /// <param name="step">編集した工程行</param>
    /// <param name="updatedJob">更新後の工程データ</param>
    public void UpdateStep(GroupFlowStepViewModel step, ScheduledJob updatedJob)
    {
        if (!CanEditFlow) return;
        _suppressTimelineRefresh = true;
        try { _schedule.AddOrUpdate(updatedJob); }
        finally { _suppressTimelineRefresh = false; }
        foreach (var s in FlowSteps.Where(x => x.JobId == updatedJob.Id))
            s.UpdateJob(updatedJob);
        RefreshAvailableJobs();
        OnFlowDraftChanged();
    }

    private void LoadSelectedGroup()
    {
        var groupItems = _schedule.Items.Where(i => i.GroupDisplayName == _selectedGroup).ToList();
        var cfg = _schedule.GetGroupConfig(_selectedGroup);
        var byId = _schedule.Items.ToDictionary(i => i.Job.Id);

        FlowSteps.Clear();
        if (cfg.Steps is { Count: > 0 })
        {
            for (var i = 0; i < cfg.Steps.Count; i++)
            {
                var st = cfg.Steps[i];
                if (byId.TryGetValue(st.JobId, out var it))
                    FlowSteps.Add(new GroupFlowStepViewModel(it.Job, FlowSteps.Count + 1, OnFlowDraftChanged, st.DelayMinutes, st.RequireApproval, st.Enabled));
            }
        }
        else
        {
            var ordered = OrderByChain(groupItems);
            for (var i = 0; i < ordered.Count; i++)
                FlowSteps.Add(new GroupFlowStepViewModel(ordered[i].Job, i + 1, OnFlowDraftChanged));
        }

        // グループは常に輪(ループ)として扱う
        _isLoopCycle = true;
        Raise(nameof(IsLoopCycle));

        var stepJobIds = FlowSteps.Select(s => s.JobId).ToHashSet();
        var involved = _schedule.Items.Where(i => stepJobIds.Contains(i.Job.Id) || i.GroupDisplayName == _selectedGroup).ToList();
        var groupEnabled = _schedule.IsGroupEnabled(_selectedGroup);
        IsSelectedGroupAllEnabled = groupEnabled;
        IsGroupRunningOrWaiting = involved.Any(i => i.IsRunning || i.IsWaitingApproval || _schedule.GetPendingRun(i.Job.Id) is not null);
        IsGroupActive = IsGroupRunningOrWaiting;
        LoadGroupConfigUi();
        RefreshAvailableJobs();
        RebuildPreviewNodes();
        ValidateFlowDraft();
        SetUnsavedChanges(false);
        ((RelayCommand)AddJobToGroupCommand).RaiseCanExecuteChanged();
        ((RelayCommand)ToggleGroupCommand).RaiseCanExecuteChanged();
        ((RelayCommand)SaveGroupConfigCommand).RaiseCanExecuteChanged();
        ((RelayCommand)RunGroupCommand).RaiseCanExecuteChanged();
        ((RelayCommand)EmergencyStopCommand).RaiseCanExecuteChanged();
    }

    private void RefreshAvailableJobs()
    {
        // 同じタスクを何回でも輪の中に追加できるよう、すべてのタスクを選択肢に出す
        var prevId = _selectedJobToAdd?.Id;
        AvailableJobsToAdd.Clear();
        foreach (var item in _schedule.Items)
            AvailableJobsToAdd.Add(item.Job);
        SelectedJobToAdd = AvailableJobsToAdd.FirstOrDefault(j => j.Id == prevId) ?? AvailableJobsToAdd.FirstOrDefault();
    }

    private void RenumberSteps()
    {
        for (var i = 0; i < FlowSteps.Count; i++) FlowSteps[i].Order = i + 1;
    }

    private void OnFlowDraftChanged()
    {
        SetUnsavedChanges(true);
        RefreshStartStepOptions();
        RebuildPreviewNodes();
        ValidateFlowDraft();
    }

    private void RefreshStartStepOptions()
    {
        StartStepOptions.Clear();
        StartStepOptions.Add(new StartStepOption("", "（1番目から開始）"));
        foreach (var step in FlowSteps.DistinctBy(s => s.JobId))
            StartStepOptions.Add(new StartStepOption(step.JobId, step.Name));
        if (!string.IsNullOrEmpty(_groupStartJobId) && StartStepOptions.All(o => o.JobId != _groupStartJobId))
        {
            _groupStartJobId = "";
            Raise(nameof(GroupStartJobId));
        }
    }

    private void ValidateFlowDraft()
    {
        if (CanConfigureGroup && FlowSteps.Count > 0 && FlowSteps.All(s => !s.Enabled))
            FlowValidationError = "有効な工程が1つもありません。少なくとも1つは「実行する」をオンにしてください。";
        else if (CanConfigureGroup && FlowSteps.Any(s => s.Enabled) && FlowSteps.Where(s => s.Enabled).All(s => !s.RequireApproval))
            FlowValidationError = "有効な工程の中に、1か所以上「⏸ 人の確認(HITL)を待つ」を入れてください。";
        else
            FlowValidationError = "";
    }

    private bool CanSaveGroupFlow() =>
        CanEditFlow && string.IsNullOrEmpty(FlowValidationError);

    private void SaveGroupFlow()
    {
        if (!CanSaveGroupFlow()) return;
        var updated = new List<ScheduledJob>();
        var stepIds = FlowSteps.Select(s => s.JobId).ToHashSet();

        // 元々このグループにいて外された予約は、未分類へ戻す
        foreach (var item in _schedule.Items.Where(i => i.GroupName == _selectedGroup && !stepIds.Contains(i.Job.Id)))
        {
            updated.Add(item.Job with { Group = null, NextJobId = null });
        }

        // 工程レシピ(同じタスクが複数回登場しても順番通りすべて保持)
        var recipeSteps = FlowSteps
            .Select(s => new ScheduleGroupStep(s.JobId, s.DelayMinutes, s.RequireApproval, s.Enabled))
            .ToList();

        // 各タスク側にもグループ名と最初の連鎖情報を記録(同一IDは1回のみupdatedに入れる)
        var seen = new HashSet<string>();
        for (var i = 0; i < FlowSteps.Count; i++)
        {
            var step = FlowSteps[i];
            if (!seen.Add(step.JobId)) continue;
            string? nextId = i + 1 < FlowSteps.Count ? FlowSteps[i + 1].JobId : FlowSteps[0].JobId;
            updated.Add(step.Job with
            {
                Group = _selectedGroup,
                NextJobId = nextId,
                DelayMinutes = step.DelayMinutes,
                RequireApproval = step.RequireApproval,
            });
        }

        var startId = !string.IsNullOrEmpty(_groupStartJobId) && stepIds.Contains(_groupStartJobId)
            ? _groupStartJobId
            : null;

        var isDraft = _draftGroups.Remove(_selectedGroup);
        SetUnsavedChanges(false);
        var topic = string.IsNullOrWhiteSpace(_groupTopic) ? null : _groupTopic.Trim();
        var boardPath = string.IsNullOrWhiteSpace(_groupSharedBoardPath) ? null : _groupSharedBoardPath.Trim();
        _schedule.SaveGroupFlow(new ScheduleGroupConfig(_selectedGroup, "", startId, false, recipeSteps, topic, boardPath), updated);
    }

    private void RebuildPreviewNodes()
    {
        var prevId = _selectedNode?.JobId;
        var prevStepIdx = _selectedNode?.StepIndex ?? -1;
        var prevIsUser = _selectedNode?.IsUserTask ?? false;
        Nodes.Clear();
        if (FlowSteps.Count == 0)
        {
            _pendingApprovalJobId = null;
            CenterTitle = string.IsNullOrEmpty(_selectedGroup) ? "グループなし" : _selectedGroup;
            CenterDetail = CanConfigureGroup ? "右からタスクを追加してください" : "上の「＋」から\nグループを作ってください";
            UpdateApprovalUi();
        Raise(nameof(LastRewind));
            SelectedNode = null;
            return;
        }

        var now = _clock();
        var itemsById = _schedule.Items.ToDictionary(i => i.Job.Id);

        // スキップ(Enabled=false)の工程は右側の工程一覧にのみ残し、左側の円形サイクル図(ループ)からは除外する
        var enabledSteps = new List<(int StepIndex, GroupFlowStepViewModel Step)>();
        for (var i = 0; i < FlowSteps.Count; i++)
        {
            if (FlowSteps[i].Enabled) enabledSteps.Add((i, FlowSteps[i]));
        }
        if (enabledSteps.Count == 0)
        {
            _pendingApprovalJobId = null;
            CenterTitle = string.IsNullOrEmpty(_selectedGroup) ? "グループなし" : _selectedGroup;
            CenterDetail = "実行する工程がありません";
            UpdateApprovalUi();
        Raise(nameof(LastRewind));
            SelectedNode = null;
            return;
        }

        // 有効な各工程＋HITLありの場合は直後に「人の確認(ユーザータスク)」スロットを並べる
        var slots = new List<(int StepIndex, int EnabledOrder, GroupFlowStepViewModel Step, bool IsUserTask)>();
        for (var eIdx = 0; eIdx < enabledSteps.Count; eIdx++)
        {
            var (stepIndex, step) = enabledSteps[eIdx];
            slots.Add((stepIndex, eIdx + 1, step, false));
            if (step.RequireApproval) slots.Add((stepIndex, eIdx + 1, step, true));
        }

        var total = slots.Count;
        for (var slotIdx = 0; slotIdx < total; slotIdx++)
        {
            var (i, enabledOrder, step, isUserTask) = slots[slotIdx];
            var angleDeg = -90.0 + 360.0 * slotIdx / total;
            var angleRad = angleDeg * Math.PI / 180.0;
            var x = Center + Radius * Math.Cos(angleRad);
            var y = Center + Radius * Math.Sin(angleRad);
            var item = itemsById.TryGetValue(step.JobId, out var it) ? it : null;
            string? nextId = enabledOrder < enabledSteps.Count
                ? enabledSteps[enabledOrder].Step.JobId
                : (_isLoopCycle ? enabledSteps[0].Step.JobId : null);

            if (isUserTask)
            {
                var waiting = item?.IsWaitingApproval == true;
                var groupEnabled = _schedule.IsGroupEnabled(_selectedGroup);
                var userStatus = waiting ? CycleNodeStatus.WaitingApproval
                    : !groupEnabled ? CycleNodeStatus.Disabled
                    : CycleNodeStatus.Scheduled;
                var userStatusText = waiting ? "⏸ 確認待ち(HITL)" : "⏸ 人の確認ポイント";
                var userHint = nextId is null ? "確認後 終了" : $"承認後 {step.DelayMinutes}分";
                Nodes.Add(new CycleNodeViewModel
                {
                    JobId = step.JobId,
                    Name = "人の確認",
                    GroupName = _selectedGroup,
                    Order = enabledOrder,
                    AngleDeg = angleDeg,
                    X = x,
                    Y = y,
                    Status = userStatus,
                    StatusText = userStatusText,
                    RequireApproval = true,
                    IsUserTask = true,
                    StepIndex = i,
                    NextHint = userHint,
                    Job = step.Job with { NextJobId = nextId, DelayMinutes = step.DelayMinutes, RequireApproval = step.RequireApproval },
                });
            }
            else
            {
                var (status, text) = item is not null ? ResolveStatus(item, now) : (CycleNodeStatus.Scheduled, "");
                if (item?.IsWaitingApproval == true)
                {
                    // HITL確認待ちは直後の「人の確認」ノードで強調表示するため、タスク側は完了表示にする
                    status = CycleNodeStatus.Completed;
                    text = "✔ 完了(確認待ち)";
                }
                var hint = nextId is null ? ""
                    : step.RequireApproval ? $"→ ⏸ 人の確認 → {step.DelayMinutes}分後"
                    : $"→ {step.DelayMinutes}分後";
                Nodes.Add(new CycleNodeViewModel
                {
                    JobId = step.JobId,
                    Name = step.Name,
                    GroupName = _selectedGroup,
                    Order = enabledOrder,
                    AngleDeg = angleDeg,
                    X = x,
                    Y = y,
                    Status = status,
                    StatusText = text,
                    RequireApproval = step.RequireApproval,
                    IsUserTask = false,
                    StepIndex = i,
                    NextHint = hint,
                    Job = step.Job with { NextJobId = nextId, DelayMinutes = step.DelayMinutes, RequireApproval = step.RequireApproval },
                });
            }
        }

        UpdateCenterSummary(now);
        SelectedNode = Nodes.FirstOrDefault(n => n.StepIndex == prevStepIdx && n.JobId == prevId && n.IsUserTask == prevIsUser)
            ?? Nodes.FirstOrDefault(n => n.Status is CycleNodeStatus.WaitingApproval or CycleNodeStatus.Running or CycleNodeStatus.PendingNext)
            ?? Nodes[0];
    }

    private (CycleNodeStatus Status, string Text) ResolveStatus(ScheduleItemViewModel item, DateTime now)
    {
        if (item.IsRunning) return (CycleNodeStatus.Running, "▶ 実行中");
        if (item.IsWaitingApproval) return (CycleNodeStatus.WaitingApproval, "⏸ 確認待ち(HITL)");
        var pending = _schedule.GetPendingRun(item.Job.Id);
        if (pending is not null)
        {
            var diff = pending.Value - now;
            var mins = Math.Max(0, (int)Math.Ceiling(diff.TotalMinutes));
            return (CycleNodeStatus.PendingNext, mins <= 0 ? $"⏳ まもなく ({pending.Value:HH:mm})" : $"⏳ あと{mins}分 ({pending.Value:HH:mm})");
        }
        var last = _schedule.History.FirstOrDefault(h => h.JobId == item.Job.Id);
        var groupEnabled = _schedule.IsGroupEnabled(_selectedGroup);
        if (!groupEnabled)
        {
            if (last is not null && last.StartedAt.Date == now.Date)
            {
                if (last.Result == ScheduleRunRecord.Error) return (CycleNodeStatus.Disabled, $"停止中 (✖ エラー {last.StartedAt:HH:mm})");
                if (last.Result == ScheduleRunRecord.Ok) return (CycleNodeStatus.Disabled, $"停止中 (✔ 完了 {last.StartedAt:HH:mm})");
            }
            return (CycleNodeStatus.Disabled, "停止中");
        }
        if (last is not null && last.StartedAt.Date == now.Date)
        {
            if (last.Result == ScheduleRunRecord.Error) return (CycleNodeStatus.Error, $"✖ エラー ({last.StartedAt:HH:mm})");
            if (last.Result == ScheduleRunRecord.Ok) return (CycleNodeStatus.Completed, $"✔ 完了 ({last.StartedAt:HH:mm})");
        }
        return (CycleNodeStatus.Scheduled, item.NextRunText);
    }

    private void UpdateCenterSummary(DateTime now)
    {
        var waiting = Nodes.FirstOrDefault(n => n.Status == CycleNodeStatus.WaitingApproval);
        if (waiting is not null)
        {
            _pendingApprovalJobId = waiting.JobId;
            var taskName = FlowSteps.FirstOrDefault(s => s.JobId == waiting.JobId)?.Name ?? waiting.Name;
            CenterTitle = "⏸ 確認待ち (HITL)";
            CenterDetail = $"「{taskName}」が完了しました。\n確認して次へ進めますか？";
            UpdateApprovalUi();
        Raise(nameof(LastRewind));
            return;
        }
        _pendingApprovalJobId = null;
        UpdateApprovalUi();
        Raise(nameof(LastRewind));

        var running = Nodes.FirstOrDefault(n => n.Status == CycleNodeStatus.Running);
        if (running is not null)
        {
            CenterTitle = "▶ 実行中";
            CenterDetail = running.Name;
            return;
        }
        var next = Nodes.FirstOrDefault(n => n.Status == CycleNodeStatus.PendingNext);
        if (next is not null)
        {
            var pending = _schedule.GetPendingRun(next.JobId);
            CenterTitle = "⏳ 次工程セット済み";
            CenterDetail = pending is null ? next.Name : $"{next.Name}\n{pending.Value:HH:mm} 開始予定";
            return;
        }
        CenterTitle = _selectedGroup;
        var taskNodes = Nodes.Where(n => !n.IsUserTask).ToList();
        CenterDetail = taskNodes.Count == 0 ? "工程を追加してください" : $"待機中 ({taskNodes.Count} 工程)";
    }

    private void LoadGroupConfigUi()
    {
        Raise(nameof(CanConfigureGroup));
        Raise(nameof(CanEditFlow));
        if (!CanConfigureGroup)
        {
            _groupCron = "";
            _groupStartJobId = null;
            _groupConfigEnabled = false;
            _groupCronStatus = "";
            _groupCronPreview = "";
            _groupTopic = "";
            _groupSharedBoardPath = "";
            Raise(nameof(GroupCron));
            Raise(nameof(GroupStartJobId));
            Raise(nameof(GroupConfigEnabled));
            Raise(nameof(GroupCronStatus));
            Raise(nameof(GroupCronPreview));
            Raise(nameof(GroupTopic));
            Raise(nameof(GroupSharedBoardPath));
            ((RelayCommand)SaveGroupConfigCommand).RaiseCanExecuteChanged();
            ((RelayCommand)CreateOrOpenSharedBoardCommand).RaiseCanExecuteChanged();
            return;
        }
        var cfg = _schedule.GetGroupConfig(_selectedGroup);
        _groupCron = cfg.Cron;
        RefreshStartStepOptions();
        _groupStartJobId = string.IsNullOrWhiteSpace(cfg.StartJobId) ? "" : cfg.StartJobId;
        if (StartStepOptions.All(o => o.JobId != _groupStartJobId)) _groupStartJobId = "";
        _groupConfigEnabled = cfg.Enabled;
        _groupTopic = cfg.Topic ?? "";
        _groupSharedBoardPath = cfg.SharedBoardPath ?? "";
        Raise(nameof(GroupCron));
        Raise(nameof(GroupStartJobId));
        Raise(nameof(GroupConfigEnabled));
        Raise(nameof(GroupTopic));
        Raise(nameof(GroupSharedBoardPath));
        ValidateGroupCron();
        ((RelayCommand)SaveGroupConfigCommand).RaiseCanExecuteChanged();
        ((RelayCommand)CreateOrOpenSharedBoardCommand).RaiseCanExecuteChanged();
    }

    private void ValidateGroupCron()
    {
        if (string.IsNullOrWhiteSpace(_groupCron))
        {
            GroupCronStatus = "";
            GroupCronPreview = "(未入力: 自動実行せず「▶ 今すぐ1周実行」でのみ動きます)";
            return;
        }
        if (!CronExpression.TryParse(_groupCron, out var expr, out var err))
        {
            GroupCronStatus = err;
            GroupCronPreview = "⚠ " + err;
            return;
        }
        GroupCronStatus = "";
        var times = new List<string>();
        var t = _clock();
        for (var i = 0; i < CronPreviewCount; i++)
        {
            var next = expr!.Next(t);
            if (next is null) break;
            times.Add(next.Value.ToString("M/d(ddd) HH:mm"));
            t = next.Value;
        }
        GroupCronPreview = times.Count == 0 ? "(次の予定はありません)" : "次の" + times.Count + "回: " + string.Join(" / ", times);
    }

    private void UpdateApprovalUi()
    {
        Raise(nameof(HasPendingApproval));
        ((RelayCommand)ApproveCommand).RaiseCanExecuteChanged();
        ((RelayCommand)RejectCommand).RaiseCanExecuteChanged();
        ((RelayCommand)RetryStepCommand).RaiseCanExecuteChanged();
        ((RelayCommand)RewindPrevStepCommand).RaiseCanExecuteChanged();
        ((RelayCommand)OpenApprovalRoomCommand).RaiseCanExecuteChanged();
    }

    private bool CanOpenApprovalRoom() =>
        _pendingApprovalJobId is not null && !string.IsNullOrWhiteSpace(_schedule.GetPendingApprovalLogPath(_pendingApprovalJobId));

    private void OpenApprovalRoom()
    {
        if (_pendingApprovalJobId is null) return;
        if (_openApprovalDetail is not null)
        {
            _openApprovalDetail(_pendingApprovalJobId);
            return;
        }
        if (_schedule.OpenApprovalRoom(_pendingApprovalJobId))
        {
            _activateMainWindow?.Invoke();
            return;
        }
        var logPath = _schedule.GetPendingApprovalLogPath(_pendingApprovalJobId);
        if (!string.IsNullOrWhiteSpace(logPath) && System.IO.File.Exists(logPath))
        {
            try
            {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(logPath) { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                _schedule.ReportError($"ログファイルを開けませんでした: {ex.Message}");
            }
        }
    }

    private void ApprovePending()
    {
        if (_pendingApprovalJobId is null) return;
        var comment = _approvalComment;
        _approvalComment = "";
        Raise(nameof(ApprovalComment));
        _schedule.ApproveJob(_pendingApprovalJobId, comment);
    }

    private void RewindPending(int stepOffset)
    {
        if (_pendingApprovalJobId is null) return;
        var reason = _approvalComment;
        _approvalComment = "";
        Raise(nameof(ApprovalComment));
        _schedule.RewindJob(_pendingApprovalJobId, stepOffset, reason);
    }

    private void CreateOrOpenSharedBoard()
    {
        if (!CanConfigureGroup) return;
        var path = _schedule.EnsureSharedBoardFile(_selectedGroup, _groupSharedBoardPath, _groupTopic);
        if (string.IsNullOrWhiteSpace(path)) return;
        if (!string.Equals(_groupSharedBoardPath?.Trim(), path, StringComparison.Ordinal))
            GroupSharedBoardPath = path;
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            _schedule.ReportError($"共有ボードを開けませんでした: {ex.Message}");
        }
    }

    private void RejectPending()
    {
        if (_pendingApprovalJobId is null) return;
        _approvalComment = "";
        Raise(nameof(ApprovalComment));
        _schedule.RejectApproval(_pendingApprovalJobId);
    }

    private void ToggleSelectedGroup()
    {
        if (string.IsNullOrEmpty(_selectedGroup)) return;
        _schedule.SetGroupEnabled(_selectedGroup, !IsSelectedGroupAllEnabled);
        Refresh();
    }

    private void RunSelected()
    {
        if (_selectedNode is null) return;
        _ = _schedule.RunNowAsync(_selectedNode.Job);
    }

    private (ScheduleItemViewModel? Item, int StepIndex) ResolveGroupStartStep()
    {
        var idx = !string.IsNullOrEmpty(_groupStartJobId)
            ? FlowSteps.ToList().FindIndex(s => s.JobId == _groupStartJobId && s.Enabled)
            : -1;
        if (idx < 0)
            idx = FlowSteps.ToList().FindIndex(s => s.Enabled);
        if (idx < 0) return (null, -1);
        var id = FlowSteps[idx].JobId;
        return (_schedule.Items.FirstOrDefault(i => i.Job.Id == id), idx);
    }

    private bool CanRunGroupNow()
    {
        var (item, _) = ResolveGroupStartStep();
        return CanConfigureGroup
            && !_hasUnsavedChanges
            && item is not null
            && !item.IsRunning
            && !IsGroupRunningOrWaiting
            && FlowSteps.Any(s => s.Enabled)
            && FlowSteps.Where(s => s.Enabled).Any(s => s.RequireApproval);
    }

    private void RunGroupNow()
    {
        if (!CanRunGroupNow()) return;
        var (item, startIdx) = ResolveGroupStartStep();
        if (item is null || startIdx < 0) return;
        var enabledCount = FlowSteps.Count(s => s.Enabled);
        _ = _schedule.RunGroupAsync(item.Job, _selectedGroup, startIdx, enabledCount);
    }

    private void EmergencyStopGroup()
    {
        if (string.IsNullOrEmpty(_selectedGroup)) return;
        _schedule.StopGroupExecution(_selectedGroup);
        Refresh();
    }

    private static List<ScheduleItemViewModel> OrderByChain(List<ScheduleItemViewModel> items)
    {
        var byId = items.ToDictionary(i => i.Job.Id);
        var hasIncoming = items.Where(i => i.Job.NextJobId is not null && byId.ContainsKey(i.Job.NextJobId))
            .Select(i => i.Job.NextJobId!)
            .ToHashSet();
        var visited = new HashSet<string>();
        var result = new List<ScheduleItemViewModel>();

        foreach (var root in items.Where(i => !hasIncoming.Contains(i.Job.Id)).Concat(items))
        {
            var cur = root;
            while (cur is not null && visited.Add(cur.Job.Id))
            {
                result.Add(cur);
                cur = cur.Job.NextJobId is not null && byId.TryGetValue(cur.Job.NextJobId, out var next) ? next : null;
            }
        }
        return result;
    }
}

/// <summary>開始タスク選択欄の1項目(空IDなら1番目から自動開始)。</summary>
/// <param name="JobId">開始する予約ID(空文字なら先頭工程から開始)</param>
/// <param name="Label">画面表示名</param>
public sealed record StartStepOption(string JobId, string Label);
