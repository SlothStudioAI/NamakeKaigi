using System.IO;
using NamakeKaigi.Models;
using NamakeKaigi.Services;
using NamakeKaigi.ViewModels;

namespace NamakeKaigi.Tests;

/// <summary>グループ別・円形自動実行ウィンドウ(HITL)の試験。</summary>
public class ScheduleCycleViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "namake_cycle_" + Guid.NewGuid().ToString("N"));
    private DateTime _now = DateTime.Parse("2026-11-22 09:59:00");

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
    public void グループ別に分類され_連鎖順で円周座標が並ぶ()
    {
        // あえて逆順で登録しても、NextJobId の連鎖順 (a -> b -> c) に並ぶこと
        var jc = new ScheduledJob("c", "初校", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true, Group: "動画制作");
        var jb = new ScheduledJob("b", "査読", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true, Group: "動画制作", NextJobId: "c", DelayMinutes: 3);
        var ja = new ScheduledJob("a", "台本", "0 10 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true, Group: "動画制作", NextJobId: "b", DelayMinutes: 2);
        var jOther = new ScheduledJob("kpi", "KPI", "0 6 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true);
        var schedule = CreateSchedule(jc, jb, ja, jOther);

        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        Assert.Single(cycle.Groups);
        Assert.Equal("動画制作", cycle.SelectedGroup);
        Assert.Equal(new[] { "a", "b", "c" }, cycle.Nodes.Select(n => n.JobId));
        // 先頭ノードは真上 (-90度) に配置される
        Assert.Equal(ScheduleCycleViewModel.Center, cycle.Nodes[0].X, 2);
        Assert.Equal(ScheduleCycleViewModel.Center - ScheduleCycleViewModel.Radius, cycle.Nodes[0].Y, 2);
    }

    [Fact]
    public async Task HITL承認待ちで中央ボタンが有効になり_承認すると数分後へセットされる()
    {
        var j1 = new ScheduledJob("j1", "台本作成", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true,
            Group: "動画制作", NextJobId: "j2", DelayMinutes: 4, RequireApproval: true);
        var j2 = new ScheduledJob("j2", "台本査読", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true,
            Group: "動画制作");
        var schedule = CreateSchedule(j1, j2);
        schedule.SaveGroupConfig(new ScheduleGroupConfig("動画制作", "", "j1", false));
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        _now = DateTime.Parse("2026-11-22 10:00:00");
        await schedule.RunGroupAsync(j1, "動画制作", 0, 2);

        Assert.True(cycle.HasPendingApproval);
        Assert.True(cycle.ApproveCommand.CanExecute(null));
        Assert.Equal(3, cycle.Nodes.Count);
        Assert.True(cycle.Nodes[1].IsUserTask);
        Assert.Equal(CycleNodeStatus.WaitingApproval, cycle.Nodes[1].Status);

        _now = DateTime.Parse("2026-11-22 10:01:00");
        cycle.ApproveCommand.Execute(null);

        Assert.False(cycle.HasPendingApproval);
        Assert.Equal(CycleNodeStatus.PendingNext, cycle.Nodes[2].Status);
        Assert.Equal(DateTime.Parse("2026-11-22 10:05:00"), schedule.GetPendingRun("j2"));
    }

    [Fact]
    public void ToggleGroupCommandで選択グループを一括ON_OFFできる()
    {
        var j1 = new ScheduledJob("j1", "1", "0 10 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false, Group: "動画制作");
        var j2 = new ScheduledJob("j2", "2", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false, Group: "動画制作");
        var schedule = CreateSchedule(j1, j2);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        Assert.False(cycle.IsSelectedGroupAllEnabled);
        cycle.ToggleGroupCommand.Execute(null);
        Assert.True(cycle.IsSelectedGroupAllEnabled);

        cycle.ToggleGroupCommand.Execute(null);
        Assert.False(cycle.IsSelectedGroupAllEnabled);
    }

    [Fact]
    public void グループ設定_開始タスクと流れを保存でき_cronは空で保存され自動実行されない()
    {
        var j1 = new ScheduledJob("j1", "台本", "0 1 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false, Group: "動画制作");
        var j2 = new ScheduledJob("j2", "査読", "0 2 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false, Group: "動画制作");
        var schedule = CreateSchedule(j1, j2);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        cycle.GroupStartJobId = "j1";
        cycle.FlowSteps[1].RequireApproval = true;
        cycle.SaveGroupConfigCommand.Execute(null);

        var saved = schedule.GetGroupConfig("動画制作");
        Assert.Equal("", saved.Cron);
        Assert.Equal("j1", saved.StartJobId);
        // 輪は手動1周実行専用のためタイムラインに自動実行予定は出ない
        var savedJ1 = schedule.Items.First(i => i.Job.Id == "j1").Job;
        var savedJ2 = schedule.Items.First(i => i.Job.Id == "j2").Job;
        Assert.Empty(schedule.GetScheduledTimesForDay(savedJ1, _now.Date));
        Assert.Empty(schedule.GetScheduledTimesForDay(savedJ2, _now.Date));
    }

    [Fact]
    public void 流れビルダー_新規グループ作成からタスク追加と並び替えとHITL輪設定を一括保存できる()
    {
        var j1 = new ScheduledJob("j1", "作成", "0 1 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true);
        var j2 = new ScheduledJob("j2", "査読", "0 2 * * *", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", true);
        var schedule = CreateSchedule(j1, j2);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        // 新規グループ作成
        cycle.NewGroupName = "制作フロー";
        cycle.CreateGroupCommand.Execute(null);
        Assert.Equal("制作フロー", cycle.SelectedGroup);

        // 2件追加して順番を j2 -> j1 に入れ替え、輪にする
        cycle.SelectedJobToAdd = j1;
        cycle.AddJobToGroupCommand.Execute(null);
        cycle.SelectedJobToAdd = j2;
        cycle.AddJobToGroupCommand.Execute(null);
        cycle.MoveStep(cycle.FlowSteps[1], -1);
        Assert.Equal(new[] { "j2", "j1" }, cycle.FlowSteps.Select(s => s.JobId));

        // 輪にするが HITL なしなのでエラーになる
        cycle.IsLoopCycle = true;
        Assert.Contains("HITL", cycle.FlowValidationError);
        Assert.False(cycle.SaveGroupConfigCommand.CanExecute(null));

        // HITL を1つ入れて保存
        cycle.FlowSteps[1].RequireApproval = true;
        cycle.FlowSteps[0].DelayMinutes = 3;
        cycle.GroupCron = "0 4 * * *";
        Assert.Equal("", cycle.FlowValidationError);
        cycle.SaveGroupConfigCommand.Execute(null);

        var savedJ2 = schedule.Items.First(i => i.Job.Id == "j2").Job;
        var savedJ1 = schedule.Items.First(i => i.Job.Id == "j1").Job;
        Assert.Equal("制作フロー", savedJ2.Group);
        Assert.Equal("j1", savedJ2.NextJobId);
        Assert.Equal(3, savedJ2.DelayMinutes);
        Assert.Equal("j2", savedJ1.NextJobId);
        Assert.True(savedJ1.RequireApproval);
    }

    [Fact]
    public void 停止中はRefreshIfRunningで編集内容が消えず_承認待ち中は編集不可になる()
    {
        var j1 = new ScheduledJob("j1", "台本", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false, Group: "動画制作", NextJobId: "j2");
        var j2 = new ScheduledJob("j2", "査読", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false, Group: "動画制作");
        var schedule = CreateSchedule(j1, j2);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        Assert.False(cycle.IsGroupActive);
        Assert.True(cycle.CanEditFlow);

        // 停止中に編集しても RefreshIfRunning() で消えない
        cycle.MoveStep(cycle.FlowSteps[1], -1);
        cycle.RefreshIfRunning();
        Assert.Equal(new[] { "j2", "j1" }, cycle.FlowSteps.Select(s => s.JobId));
    }

    [Fact]
    public void MoveStepとユーザータスク展開で輪のノード構成が正しく更新される()
    {
        var j1 = new ScheduledJob("j1", "初校", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false, Group: "動画制作", NextJobId: "j2", RequireApproval: true);
        var j2 = new ScheduledJob("j2", "修正", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false, Group: "動画制作", NextJobId: "j3");
        var j3 = new ScheduledJob("j3", "査読", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false, Group: "動画制作");
        var schedule = CreateSchedule(j1, j2, j3);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        // 初期状態: j1, 人の確認, j2, j3 の4ノード
        Assert.Equal(4, cycle.Nodes.Count);
        Assert.False(cycle.Nodes[0].IsUserTask);
        Assert.True(cycle.Nodes[1].IsUserTask);
        Assert.Equal("人の確認", cycle.Nodes[1].Name);

        // 3番目のタスク(j3)を先頭へ移動
        cycle.MoveStep(cycle.FlowSteps[2], -1);
        cycle.MoveStep(cycle.FlowSteps[1], -1);
        Assert.Equal(new[] { "j3", "j1", "j2" }, cycle.FlowSteps.Select(s => s.JobId));
        // ノード並びも j3, j1, 人の確認, j2 の4ノードに更新される
        Assert.Equal(new[] { "j3", "j1", "j1", "j2" }, cycle.Nodes.Select(n => n.JobId));
        Assert.True(cycle.Nodes[2].IsUserTask);
    }

    [Fact]
    public void グループ名を変更でき_タブと所属予約と設定に反映される()
    {
        var j1 = new ScheduledJob("j1", "台本", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false, Group: "動画制作");
        var schedule = CreateSchedule(j1);
        schedule.SaveGroupConfig(new ScheduleGroupConfig("動画制作", "0 4 * * *", "j1", true));
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        var tab = cycle.Groups.Single();
        tab.BeginRename();
        tab.EditingName = "YouTube制作";
        cycle.CommitRenameGroup(tab);

        Assert.Equal("YouTube制作", cycle.SelectedGroup);
        Assert.Equal("YouTube制作", cycle.Groups.Single().Name);
        Assert.Equal("YouTube制作", schedule.Items.Single().Job.Group);
        Assert.Equal("0 4 * * *", schedule.GetGroupConfig("YouTube制作").Cron);
    }

    [Fact]
    public void HITLが0個だとグループ1周実行ができず_HITLを1つ入れると実行できる()
    {
        var j1 = new ScheduledJob("j1", "台本", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false, Group: "動画制作");
        var schedule = CreateSchedule(j1);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        Assert.False(cycle.RunGroupCommand.CanExecute(null));
        cycle.FlowSteps[0].RequireApproval = true;
        cycle.SaveGroupConfigCommand.Execute(null);
        Assert.True(cycle.RunGroupCommand.CanExecute(null));
    }

    [Fact]
    public async Task 停止中グループでもRunGroupAsyncで1から2へ即座に連鎖実行される()
    {
        var j1 = new ScheduledJob("j1", "台本作成", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false,
            Group: "台本制作", NextJobId: "j2", DelayMinutes: 0);
        var j2 = new ScheduledJob("j2", "台本査読", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false,
            Group: "台本制作", RequireApproval: true);
        var schedule = CreateSchedule(j1, j2);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        await schedule.RunGroupAsync(j1);

        Assert.Equal(2, schedule.History.Count);
        Assert.Contains(schedule.History, h => h.JobId == "j1" && h.Result == ScheduleRunRecord.Ok);
        Assert.Contains(schedule.History, h => h.JobId == "j2" && h.Result == ScheduleRunRecord.Ok);
        Assert.Contains("✔ 完了", cycle.Nodes[0].StatusText);
    }

    [Fact]
    public async Task 個別タスクが無効でもグループCronでは自動起動せず_手動1周実行でのみ連鎖する()
    {
        // j1, j2 とも個別タスクとしては Enabled: false (無効)
        var j1 = new ScheduledJob("j1", "台本作成", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false,
            Group: "台本制作", NextJobId: "j2", DelayMinutes: 0);
        var j2 = new ScheduledJob("j2", "台本査読", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false,
            Group: "台本制作");
        var schedule = CreateSchedule(j1, j2);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        cycle.GroupStartJobId = "j1";
        cycle.FlowSteps[1].RequireApproval = true;
        cycle.SaveGroupConfigCommand.Execute(null);

        // 10:00 の Tick では自動起動しない
        _now = DateTime.Parse("2026-11-22 10:00:00");
        await schedule.TickAsync();
        Assert.Empty(schedule.History);

        // 手動1周実行では j1 -> j2 が連鎖実行されること
        await schedule.RunGroupAsync(j1, "台本制作", 0, 2);
        Assert.Equal(2, schedule.History.Count);
        Assert.Contains(schedule.History, h => h.JobId == "j1" && h.Result == ScheduleRunRecord.Ok);
        Assert.Contains(schedule.History, h => h.JobId == "j2" && h.Result == ScheduleRunRecord.Ok);
    }

    [Fact]
    public async Task 同じタスクを複数回輪に追加でき_1周実行で1周だけ回り最後のHITL承認で完了する()
    {
        var j1 = new ScheduledJob("j1", "台本作成", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false);
        var j2 = new ScheduledJob("j2", "台本査読", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false);
        var schedule = CreateSchedule(j1, j2);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        cycle.NewGroupName = "反復フロー";
        cycle.CreateGroupCommand.Execute(null);

        // j1 -> j2 -> j1 (同じタスクj1を2回追加) + 最後にHITL
        cycle.SelectedJobToAdd = j1;
        cycle.AddJobToGroupCommand.Execute(null);
        cycle.SelectedJobToAdd = j2;
        cycle.AddJobToGroupCommand.Execute(null);
        cycle.SelectedJobToAdd = j1;
        cycle.AddJobToGroupCommand.Execute(null);

        Assert.Equal(new[] { "j1", "j2", "j1" }, cycle.FlowSteps.Select(s => s.JobId));
        cycle.FlowSteps[2].RequireApproval = true;
        cycle.SaveGroupConfigCommand.Execute(null);

        var savedCfg = schedule.GetGroupConfig("反復フロー");
        Assert.NotNull(savedCfg.Steps);
        Assert.Equal(new[] { "j1", "j2", "j1" }, savedCfg.Steps!.Select(s => s.JobId));

        // 今すぐ1周実行: j1 -> j2 -> j1 の3回実行されたあと、末尾のHITL確認待ちになる
        await schedule.RunGroupAsync(j1, "反復フロー", 0, 3);
        Assert.Equal(3, schedule.History.Count);
        Assert.True(cycle.HasPendingApproval);

        // 末尾のHITLを承認すると、先頭に戻らず1周で完了する(4回目は走らない)
        cycle.ApproveCommand.Execute(null);
        Assert.False(cycle.HasPendingApproval);
        Assert.Null(schedule.GetPendingRun("j1"));
        Assert.Equal(3, schedule.History.Count);
    }

    [Fact]
    public async Task EmergencyStopCommandで進行中の確認待ちと次工程待機を緊急停止できる()
    {
        var j1 = new ScheduledJob("j1", "台本作成", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false,
            Group: "台本制作", NextJobId: "j2", DelayMinutes: 0, RequireApproval: true);
        var j2 = new ScheduledJob("j2", "台本査読", "", Participants.ClaudeId, PermissionLevelOption.PartialId, "実行", false,
            Group: "台本制作");
        var schedule = CreateSchedule(j1, j2);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        await schedule.RunGroupAsync(j1);
        Assert.True(cycle.HasPendingApproval);
        Assert.True(cycle.IsGroupRunningOrWaiting);
        Assert.True(cycle.EmergencyStopCommand.CanExecute(null));

        // 緊急停止で承認待ちも待機も即クリアされ、編集可能に戻る
        cycle.EmergencyStopCommand.Execute(null);
        Assert.False(cycle.HasPendingApproval);
        Assert.False(cycle.IsGroupRunningOrWaiting);
        Assert.True(cycle.CanEditFlow);
    }

    [Fact]
    public async Task OpenApprovalRoomCommandで確認待ち対象の会議室を選択してメイン画面を活性化できる()
    {
        var j1 = new ScheduledJob("j1", "検収窓口", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "実行", false,
            Group: "動画制作", NextJobId: "j2", DelayMinutes: 0, RequireApproval: true);
        var j2 = new ScheduledJob("j2", "公開", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "実行", false,
            Group: "動画制作");
        var schedule = CreateSchedule(j1, j2);
        var activated = false;
        var cycle = new ScheduleCycleViewModel(schedule, () => _now, () => activated = true);

        Assert.False(cycle.OpenApprovalRoomCommand.CanExecute(null));
        await schedule.RunGroupAsync(j1);

        Assert.True(cycle.HasPendingApproval);
        Assert.True(cycle.OpenApprovalRoomCommand.CanExecute(null));
        cycle.OpenApprovalRoomCommand.Execute(null);
        Assert.True(activated);
    }

    [Fact]
    public async Task 開始タスクが既定の先頭指定なら_工程を入れ替えて保存しても新しい1番目から実行される()
    {
        var j1 = new ScheduledJob("j1", "工程A", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "a", false, Group: "順番テスト", RequireApproval: true);
        var j2 = new ScheduledJob("j2", "工程B", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "b", false, Group: "順番テスト", RequireApproval: true);
        var schedule = CreateSchedule(j1, j2);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        // 既定は「（1番目から開始）」(空文字)
        Assert.Equal("", cycle.GroupStartJobId);
        Assert.Equal("（1番目から開始）", cycle.StartStepOptions[0].Label);

        // 工程Bを1番目に移動して保存
        cycle.MoveStep(cycle.FlowSteps[1], -1);
        cycle.SaveGroupConfigCommand.Execute(null);

        var saved = schedule.GetGroupConfig("順番テスト");
        Assert.Null(saved.StartJobId);

        // 今すぐ1周実行すると、新しい1番目の j2 から動き始める
        cycle.RunGroupCommand.Execute(null);
        await Task.Delay(50);
        Assert.Equal("j2", schedule.History.Last().JobId);
    }

    [Fact]
    public void 未保存の変更がある間は今すぐ1周実行を押せず保存すると押せるようになる()
    {
        var j1 = new ScheduledJob("j1", "工程A", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "a", false, Group: "未保存テスト", RequireApproval: true);
        var j2 = new ScheduledJob("j2", "工程B", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "b", false, Group: "未保存テスト", RequireApproval: false);
        var schedule = CreateSchedule(j1, j2);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        Assert.False(cycle.HasUnsavedChanges);
        Assert.True(cycle.RunGroupCommand.CanExecute(null));

        // 工程を入れ替えると未保存状態になり、1周実行が無効になる
        cycle.MoveStep(cycle.FlowSteps[1], -1);
        Assert.True(cycle.HasUnsavedChanges);
        Assert.False(cycle.RunGroupCommand.CanExecute(null));

        // 保存すると再び1周実行できるようになる
        cycle.SaveGroupConfigCommand.Execute(null);
        Assert.False(cycle.HasUnsavedChanges);
        Assert.True(cycle.RunGroupCommand.CanExecute(null));
    }

    [Fact]
    public void NewGroupNameが空のままCreateGroupCommandを実行すると自動採番で作成し名前変更モードに入る()
    {
        var j1 = new ScheduledJob("j1", "工程A", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "a", false, Group: "既存グループ");
        var schedule = CreateSchedule(j1);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        cycle.NewGroupName = "";
        Assert.True(cycle.CreateGroupCommand.CanExecute(null));
        cycle.CreateGroupCommand.Execute(null);

        Assert.Equal("新しいグループ", cycle.SelectedGroup);
        var tab = Assert.Single(cycle.Groups, g => g.Name == "新しいグループ");
        Assert.True(tab.IsRenaming);
    }

    [Fact]
    public void DeleteGroupで確認が承認されればグループを削除し所属していた予約を未分類へ戻す()
    {
        var j1 = new ScheduledJob("j1", "工程A", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "a", false, Group: "削除テスト", RequireApproval: true);
        var j2 = new ScheduledJob("j2", "工程B", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "b", false, Group: "残すグループ", RequireApproval: true);
        var schedule = CreateSchedule(j1, j2);

        // 一度キャンセルされた場合は削除しない
        var cancelCycle = new ScheduleCycleViewModel(schedule, () => _now, confirmDeleteGroup: (_, _) => false);
        var tabToCancel = Assert.Single(cancelCycle.Groups, g => g.Name == "削除テスト");
        Assert.False(cancelCycle.DeleteGroup(tabToCancel));
        Assert.Contains(cancelCycle.Groups, g => g.Name == "削除テスト");

        // 承認されればグループが消え、予約は未分類(Group == null)に戻る
        var confirmCycle = new ScheduleCycleViewModel(schedule, () => _now, confirmDeleteGroup: (name, count) => name == "削除テスト" && count == 1);
        var tabToDelete = Assert.Single(confirmCycle.Groups, g => g.Name == "削除テスト");
        Assert.True(confirmCycle.DeleteGroup(tabToDelete));
        Assert.DoesNotContain(confirmCycle.Groups, g => g.Name == "削除テスト");
        var item1 = Assert.Single(schedule.Items, i => i.Job.Id == "j1");
        Assert.Null(item1.Job.Group);
    }

    [Fact]
    public void ScheduleCycleWindowがXAMLリソース不足なく生成できる()
    {
        var j1 = new ScheduledJob("j1", "工程A", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "a", false, Group: "描画テスト", RequireApproval: true);
        var schedule = CreateSchedule(j1);

        UiThread.Run(() =>
        {
            var win = new NamakeKaigi.Views.ScheduleCycleWindow(schedule, () => { });
            var root = (System.Windows.FrameworkElement)win.Content;
            root.Measure(new System.Windows.Size(980, 680));
            root.Arrange(new System.Windows.Rect(0, 0, 980, 680));
            root.UpdateLayout();
            win.Content = null;
        });
    }

    [Fact]
    public void MoveStepTo_指定した位置へ工程を移動し連番を更新できる()
    {
        var j1 = new ScheduledJob("j1", "工程A", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "a", false, Group: "並び替え");
        var j2 = new ScheduledJob("j2", "工程B", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "b", false, Group: "並び替え");
        var j3 = new ScheduledJob("j3", "工程C", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "c", false, Group: "並び替え");
        var schedule = CreateSchedule(j1, j2, j3);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        cycle.MoveStepTo(cycle.FlowSteps[2], 0);

        Assert.Equal(new[] { "j3", "j1", "j2" }, cycle.FlowSteps.Select(s => s.JobId));
        Assert.Equal(new[] { 1, 2, 3 }, cycle.FlowSteps.Select(s => s.Order));
        Assert.True(cycle.HasUnsavedChanges);
    }

    [Fact]
    public void IsInteractiveControl_Runなどの非Visual要素を渡しても例外にならず判定できる()
    {
        UiThread.Run(() =>
        {
            var run = new System.Windows.Documents.Run("1. 工程");
            var tb = new System.Windows.Controls.TextBlock(run);
            var btn = new System.Windows.Controls.Button { Content = tb };

            Assert.False(NamakeKaigi.Views.ScheduleCycleWindow.IsInteractiveControl(new System.Windows.Documents.Run("単体")));
            Assert.True(NamakeKaigi.Views.ScheduleCycleWindow.IsInteractiveControl(run));
        });
    }

    [Fact]
    public void FlowStepのEnabledをfalseにすると保存後も保持され円形サイクル図からは除外される()
    {
        var j1 = new ScheduledJob("j1", "工程A", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "a", false, Group: "スキップ検証", RequireApproval: true);
        var j2 = new ScheduledJob("j2", "工程B", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "b", false, Group: "スキップ検証", RequireApproval: false);
        var schedule = CreateSchedule(j1, j2);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        cycle.FlowSteps[1].Enabled = false;
        cycle.SaveGroupConfigCommand.Execute(null);

        // 再読込しても Enabled = false が保たれ、工程一覧には残るが円形サイクル図(Nodes)からは除外される
        var reloaded = new ScheduleCycleViewModel(schedule, () => _now);
        Assert.True(reloaded.FlowSteps[0].Enabled);
        Assert.False(reloaded.FlowSteps[1].Enabled);
        Assert.DoesNotContain(reloaded.Nodes, n => n.JobId == "j2");
        Assert.Equal(2, reloaded.Nodes.Count); // j1 と j1 の人の確認のみ
    }

    [Fact]
    public void ScheduleRunner_スキップされた工程を飛ばして次の有効な工程へ進む()
    {
        var j1 = new ScheduledJob("j1", "工程A", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "a", false, Group: "スキップ輪");
        var j2 = new ScheduledJob("j2", "工程B", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "b", false, Group: "スキップ輪");
        var j3 = new ScheduledJob("j3", "工程C", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "c", false, Group: "スキップ輪");
        var groupCfg = new ScheduleGroupConfig("スキップ輪", "", "j1", true, new[]
        {
            new ScheduleGroupStep("j1", 0, RequireApproval: false, Enabled: true),
            new ScheduleGroupStep("j2", 0, RequireApproval: false, Enabled: false),
            new ScheduleGroupStep("j3", 0, RequireApproval: true, Enabled: true),
        });
        var runner = new ScheduleRunner(_now, 5);
        runner.SetJobs(new[] { j1, j2, j3 }, 5, new[] { groupCfg });

        runner.CompleteJob(j1, ok: true, _now, manualChain: true, groupName: "スキップ輪", stepIndex: 0, remainingSteps: 2);

        // j2(スキップ)を飛ばして j3 が次回実行予定に入る
        Assert.Null(runner.GetPendingRun("j2"));
        Assert.NotNull(runner.GetPendingRun("j3"));
    }

    [Fact]
    public async Task OpenApprovalRoomCommand_詳細コールバックが渡されていれば別窓側を呼ぶ()
    {
        var j1 = new ScheduledJob("j1", "工程A", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "a", true,
            Group: "詳細窓連携", NextJobId: "j2", RequireApproval: true);
        var j2 = new ScheduledJob("j2", "工程B", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "b", true,
            Group: "詳細窓連携");
        var schedule = CreateSchedule(j1, j2);
        schedule.SaveGroupConfig(new ScheduleGroupConfig("詳細窓連携", "", "j1", false));

        string? openedJobId = null;
        var cycle = new ScheduleCycleViewModel(schedule, () => _now, openApprovalDetail: id => openedJobId = id);

        await schedule.RunGroupAsync(j1, "詳細窓連携", 0, 2);
        Assert.True(cycle.OpenApprovalRoomCommand.CanExecute(null));
        cycle.OpenApprovalRoomCommand.Execute(null);

        Assert.Equal("j1", openedJobId);
    }

    [Fact]
    public void スキップにした工程は円形サイクル図から消え_戻すと再び表示される()
    {
        var j1 = new ScheduledJob("j1", "工程A", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "a", true, Group: "スキップ表示");
        var j2 = new ScheduledJob("j2", "工程B", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "b", true, Group: "スキップ表示", RequireApproval: true);
        var j3 = new ScheduledJob("j3", "工程C", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "c", true, Group: "スキップ表示");
        var schedule = CreateSchedule(j1, j2, j3);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        Assert.Equal(4, cycle.Nodes.Count); // j1, j2, j2の人の確認, j3

        // j2 の「実行する」を外すと、j2 とその人の確認ノードがループ図から消える
        cycle.FlowSteps[1].Enabled = false;
        Assert.Equal(2, cycle.Nodes.Count);
        Assert.DoesNotContain(cycle.Nodes, n => n.JobId == "j2");
        Assert.Equal("j3", cycle.Nodes[0].Job.NextJobId);
        Assert.Equal(1, cycle.Nodes[0].Order);
        Assert.Equal(2, cycle.Nodes[1].Order);

        // 全工程を外しても例外にならず Nodes が空になる
        cycle.FlowSteps[0].Enabled = false;
        cycle.FlowSteps[2].Enabled = false;
        Assert.Empty(cycle.Nodes);
        Assert.Null(cycle.SelectedNode);

        // 戻すと再びループ図に表示される
        cycle.FlowSteps[0].Enabled = true;
        cycle.FlowSteps[1].Enabled = true;
        Assert.Equal(3, cycle.Nodes.Count);
    }

    [Fact]
    public void ループ設定から直接新しい工程を追加し編集で更新できる()
    {
        var j1 = new ScheduledJob("j1", "工程A", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "a", true, Group: "開発");
        var schedule = CreateSchedule(j1);
        var cycle = new ScheduleCycleViewModel(schedule, () => _now);

        var newStep = new ScheduledJob(
            "step_001", "レビュー", "", Participants.ClaudeId, PermissionLevelOption.ReadId, "", false,
            Group: "開発", DelayMinutes: 5, RequireApproval: true,
            SubAgentName: "careful-eye", InstructionPath: ".namake/instructions/review.md");

        cycle.AddNewStep(newStep);
        Assert.Equal(2, cycle.FlowSteps.Count);
        Assert.Contains("🎭 careful-eye", cycle.FlowSteps[1].StepTagText);
        Assert.Contains("📄 review.md", cycle.FlowSteps[1].StepTagText);
        Assert.Equal(3, cycle.Nodes.Count); // j1, レビュー, レビュー(人の確認)

        var edited = newStep with { Name = "厳格レビュー", SubAgentName = "strict-eye" };
        cycle.UpdateStep(cycle.FlowSteps[1], edited);
        Assert.Equal("厳格レビュー", cycle.FlowSteps[1].Name);
        Assert.Contains("🎭 strict-eye", cycle.FlowSteps[1].StepTagText);
        Assert.Contains(cycle.Nodes, n => n.Name == "厳格レビュー");
    }
}
