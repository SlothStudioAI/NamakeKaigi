using System.IO;
using NamakeKaigi.Models;
using NamakeKaigi.Services;
using NamakeKaigi.ViewModels;

namespace NamakeKaigi.Tests;

/// <summary>予約の実行(新しい部屋を開いて送る・画面を奪わない・失敗をごまかさない・上限で見送る)の試験。</summary>
public class ScheduleViewModelTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), "namake_schedvm_" + Guid.NewGuid().ToString("N"));
    private readonly List<FakeSession> _sessions = new();
    private DateTime _now = DateTime.Parse("2026-11-05 23:59:40");

    public void Dispose()
    {
        if (Directory.Exists(_dir)) Directory.Delete(_dir, recursive: true);
    }

    private (ScheduleViewModel Vm, MeetingRooms Rooms) Create(int maxRooms, Func<string, ChatProgress[]>? script, params ScheduledJob[] jobs) =>
        Create(maxRooms, MeetingRooms.DefaultMaxScheduledRooms, script, jobs);

    private (ScheduleViewModel Vm, MeetingRooms Rooms) Create(int maxRooms, int maxScheduledRooms, Func<string, ChatProgress[]>? script, params ScheduledJob[] jobs)
    {
        var rooms = new MeetingRooms(() =>
        {
            var session = new FakeSession { Script = script };
            _sessions.Add(session);
            return new MainViewModel(() => session);
        }, maxRooms, maxScheduledRooms);
        var store = new ScheduleStore(Path.Combine(_dir, "schedule.json"));
        store.Save(new ScheduleFile(jobs, GraceMinutes: 5));
        return (new ScheduleViewModel(rooms, store, () => _now), rooms);
    }

    private static ScheduledJob Job(string id, string agent = Participants.ClaudeId, string level = PermissionLevelOption.PartialId,
        string cron = "0 0 * * *") => new(id, "台本 " + id, cron, agent, level, "手順書を開いて実行して");

    private static ChatProgress[] Reply(string text) =>
        new[] { new ChatProgress(Participants.ClaudeId, ChatProgressKind.Done, text) };

    [Fact]
    public async Task 時刻になると新しい部屋で実行し_いま見ている画面は切り替えない()
    {
        var (vm, rooms) = Create(3, _ => Reply("できました"), Job("write"));
        var viewed = rooms.Current;

        _now = DateTime.Parse("2026-11-06 00:00:10");
        await vm.TickAsync();

        Assert.Equal(2, rooms.Items.Count);
        Assert.Same(viewed, rooms.Current);
        var room = rooms.Items[1];
        Assert.True(room.IsScheduledRoom);
        Assert.Equal("自動 台本 write 0000", room.RoomTitle);
        Assert.Equal("手順書を開いて実行して", _sessions[1].Sent.Single().Text);
        Assert.Equal(new[] { Participants.ClaudeId }, _sessions[1].Sent.Single().Targets);
        var record = vm.History.Single();
        Assert.Equal(ScheduleRunRecord.Ok, record.Result);
        Assert.False(record.Manual);
        Assert.Equal(DateTime.Parse("2026-11-06 00:00"), record.ScheduledAt);
        Assert.Contains("✔ 返答あり", vm.Items.Single().LastResultText);
    }

    [Fact]
    public async Task 履歴はファイルにも残り_読み直しても見える()
    {
        var (vm, rooms) = Create(3, _ => Reply("ok"), Job("write"));
        _now = DateTime.Parse("2026-11-06 00:00:10");
        await vm.TickAsync();

        var again = new ScheduleViewModel(rooms, new ScheduleStore(Path.Combine(_dir, "schedule.json")), () => _now);
        Assert.Single(again.History);
        Assert.Equal("write", again.History[0].JobId);
    }

    [Fact]
    public async Task エラーの返答は失敗として記録する()
    {
        var (vm, _) = Create(3, _ => new[] { new ChatProgress(Participants.ClaudeId, ChatProgressKind.Error, "タイムアウトしました") },
            Job("write"));
        _now = DateTime.Parse("2026-11-06 00:00:10");
        await vm.TickAsync();

        var record = vm.History.Single();
        Assert.Equal(ScheduleRunRecord.Error, record.Result);
        Assert.Contains("タイムアウト", record.Note);
    }

    [Fact]
    public async Task 使えない段階は_別の段階で黙って動かさず失敗にする()
    {
        // テスト用の会議では、Claudeは「何でもできる」にできない
        var (vm, _) = Create(3, _ => Reply("ok"), Job("full", level: PermissionLevelOption.FullId));
        _now = DateTime.Parse("2026-11-06 00:00:10");
        await vm.TickAsync();

        var record = vm.History.Single();
        Assert.Equal(ScheduleRunRecord.Error, record.Result);
        Assert.Contains("full", record.Note);
        Assert.Empty(_sessions[1].Sent); // 何も送っていない
    }

    [Fact]
    public async Task 知らない相手は失敗にする()
    {
        var (vm, _) = Create(3, _ => Reply("ok"), Job("x", agent: "nobody"));
        _now = DateTime.Parse("2026-11-06 00:00:10");
        await vm.TickAsync();

        Assert.Equal(ScheduleRunRecord.Error, vm.History.Single().Result);
    }

    [Fact]
    public async Task 部屋が上限なら見送り_予約で開いた古い部屋があれば閉じて場所を空ける()
    {
        var (vm, rooms) = Create(maxRooms: 1, maxScheduledRooms: 1, _ => Reply("ok"), Job("a", cron: "0 0 * * *"), Job("b", cron: "0 1 * * *"));

        _now = DateTime.Parse("2026-11-06 00:00:10"); // 1つ目 → 手動1 + 自動1 で自動枠が上限
        await vm.TickAsync();
        Assert.Equal(2, rooms.Items.Count);

        _now = DateTime.Parse("2026-11-06 01:00:10"); // 2つ目 → 1つ目の予約の部屋を閉じて開く
        await vm.TickAsync();
        Assert.Equal(2, rooms.Items.Count);
        Assert.Equal("自動 台本 b 0100", rooms.Items[1].RoomTitle);
        Assert.Equal(1, _sessions[1].ShutdownCount); // 閉じた部屋の裏のCLIは終わらせている
        Assert.All(vm.History, r => Assert.Equal(ScheduleRunRecord.Ok, r.Result));
    }

    [Fact]
    public async Task 場所を空けられないときは見送りと記録する()
    {
        // 自動実行上限1部屋: すでに開いた自動実行部屋をいま画面に映しているため閉じられない
        var (vm, rooms) = Create(maxRooms: 1, maxScheduledRooms: 1, _ => Reply("ok"), Job("a", cron: "0 0 * * *"), Job("b", cron: "0 1 * * *"));
        _now = DateTime.Parse("2026-11-06 00:00:10");
        await vm.TickAsync();
        rooms.Select(rooms.Items[1]); // 自動実行部屋を表示中にする

        _now = DateTime.Parse("2026-11-06 01:00:10");
        await vm.TickAsync();

        Assert.Equal(2, rooms.Items.Count);
        var record = vm.History.First();
        Assert.Equal(ScheduleRunRecord.Skipped, record.Result);
        Assert.Contains("上限", record.Note);
    }

    [Fact]
    public async Task 遅れすぎは見送りと記録する()
    {
        var (vm, rooms) = Create(3, _ => Reply("ok"), Job("a"));
        _now = DateTime.Parse("2026-11-06 00:40:00"); // 0時から40分後に初めて気づいた(許す遅れは5分)
        await vm.TickAsync();

        Assert.Single(rooms.Items);
        Assert.Equal(ScheduleRunRecord.Skipped, vm.History.Single().Result);
        Assert.Contains("遅れ", vm.History.Single().Note);
    }

    [Fact]
    public async Task 前の実行が終わっていない予約は_重ねて動かさない()
    {
        var (vm, _) = Create(3, script: null, Job("slow")); // 返答が来るまで終わらない
        _now = DateTime.Parse("2026-11-06 00:00:10");
        var first = vm.TickAsync(); // 返答待ちで止まる
        Assert.True(vm.Items.Single().IsRunning);

        var second = vm.RunNowAsync(vm.Items.Single().Job); // 手動で重ねる
        await second;

        Assert.Equal(ScheduleRunRecord.Skipped, vm.History[0].Result);
        Assert.Contains("終わっていない", vm.History[0].Note);

        _sessions[1].Finish(new ChatProgress(Participants.ClaudeId, ChatProgressKind.Done, "遅れて完了"));
        await first;
        Assert.False(vm.Items.Single().IsRunning);
        Assert.Equal(ScheduleRunRecord.Ok, vm.History[0].Result);
    }

    [Fact]
    public async Task ONとOFFを切り替えると保存され_OFFは動かない()
    {
        var (vm, rooms) = Create(3, _ => Reply("ok"), Job("a"));
        vm.Items.Single().Enabled = false;

        Assert.False(new ScheduleStore(Path.Combine(_dir, "schedule.json")).Load().Jobs.Single().Enabled);
        Assert.Equal("止まっています", vm.Items.Single().NextRunText);

        _now = DateTime.Parse("2026-11-06 00:00:10");
        await vm.TickAsync();
        Assert.Single(rooms.Items);
        Assert.Empty(vm.History);

        vm.Items.Single().Enabled = true;
        Assert.StartsWith("11/", vm.Items.Single().NextRunText);
    }

    [Fact]
    public async Task 手動の今すぐ実行は_OFFの予約でも動く()
    {
        var (vm, rooms) = Create(3, _ => Reply("ok"), Job("a") with { Enabled = false });
        await vm.RunNowAsync(vm.Items.Single().Job);

        Assert.Equal(2, rooms.Items.Count);
        Assert.True(vm.History.Single().Manual);
    }

    [Fact]
    public void 保存ファイルが壊れていたら_止めて知らせる()
    {
        Directory.CreateDirectory(_dir);
        File.WriteAllText(Path.Combine(_dir, "schedule.json"), "{ 壊れている");
        var rooms = new MeetingRooms(() => new MainViewModel(() => new FakeSession()), 3);

        var vm = new ScheduleViewModel(rooms, new ScheduleStore(Path.Combine(_dir, "schedule.json")), () => _now);

        Assert.Contains("読めません", vm.ErrorText);
        Assert.Empty(vm.Items);
    }

    [Fact]
    public void 保存ファイルが壊れているあいだは_追加と削除で上書きしない_直して読み直せば保存できる()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "schedule.json");
        const string broken = "{ \"jobs\": [ 壊れている";
        File.WriteAllText(path, broken);
        var rooms = new MeetingRooms(() => new MainViewModel(() => new FakeSession()), 3);
        var vm = new ScheduleViewModel(rooms, new ScheduleStore(path), () => _now);

        vm.AddOrUpdate(Job("new"));
        vm.Delete("new");

        Assert.Equal(broken, File.ReadAllText(path)); // 壊れたファイルは、そのまま
        Assert.Contains("保存しませんでした", vm.ErrorText);

        File.WriteAllText(path, "{ \"jobs\": [] }");
        vm.Reload();
        vm.AddOrUpdate(Job("new"));

        Assert.Single(vm.Items);
        Assert.Contains("\"new\"", File.ReadAllText(path));
    }

    [Fact]
    public void 末尾のカンマやコメントがあっても_保存ファイルを読める()
    {
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, "schedule.json");
        File.WriteAllText(path, "{ // 手で書き足した\n \"graceMinutes\": 7, \"jobs\": [], }");

        var file = new ScheduleStore(path).Load();

        Assert.Equal(7, file.GraceMinutes);
    }

    [Fact]
    public void cron式が読めない予約は_理由を出して動かさない()
    {
        var (vm, _) = Create(3, _ => Reply("ok"), Job("bad", cron: "毎日"));
        Assert.StartsWith("⚠", vm.Items.Single().NextRunText);
    }

    [Fact]
    public void 簡易表示モードでは_予約一覧と編集画面の相手表示名もビジネス名になる()
    {
        var (vm, rooms) = Create(3, _ => Reply("ok"), Job("g") with { Agent = Participants.GeminiId });
        rooms.Current.IsBusinessMode = true;

        Assert.StartsWith("Gemini・", vm.Items.Single().AgentText);

        var editor = vm.CreateEditor(null);
        Assert.Equal(new[] { "Claude", "Gemini", "ChatGPT", "Claude (agy)" }, editor.AgentOptions.Select(o => o.Label));
    }

    [Fact]
    public void SetGroupEnabled_同じグループだけを有効_無効にでき_個別タスクのEnabledは書き換えない()
    {
        var a1 = Job("a1") with { Enabled = false, Group = "動画制作" };
        var a2 = Job("a2") with { Enabled = false, Group = "動画制作" };
        var other = Job("b1") with { Enabled = false, Group = "運用" };
        var (vm, _) = Create(3, _ => Reply("ok"), a1, a2, other);

        vm.SetGroupEnabled("動画制作", true);

        Assert.True(vm.IsGroupEnabled("動画制作"));
        Assert.False(vm.IsGroupEnabled("運用"));
        Assert.True(vm.IsJobEffectiveEnabled(vm.Items.First(i => i.Job.Id == "a1").Job));
        Assert.True(vm.IsJobEffectiveEnabled(vm.Items.First(i => i.Job.Id == "a2").Job));
        Assert.False(vm.IsJobEffectiveEnabled(vm.Items.First(i => i.Job.Id == "b1").Job));
        // 個別タスクの Enabled は false のまま保持される
        Assert.False(vm.Items.First(i => i.Job.Id == "a1").Enabled);
    }

    [Fact]
    public async Task 連鎖とHITL_完了後に確認待ちになり_承認すると数分後に次が動く()
    {
        var j1 = Job("j1", cron: "") with { Enabled = true, Group = "動画制作", NextJobId = "j2", DelayMinutes = 3, RequireApproval = true };
        var j2 = Job("j2", cron: "") with { Enabled = true, Group = "動画制作" };
        _now = DateTime.Parse("2026-11-06 09:59:00");
        var (vm, _) = Create(3, _ => Reply("ok"), j1, j2);
        vm.SaveGroupConfig(new ScheduleGroupConfig("動画制作", "", "j1", false));
        _now = DateTime.Parse("2026-11-06 10:00:00");

        await vm.RunGroupAsync(j1, "動画制作", 0, 2);

        Assert.Single(vm.WaitingApprovals);
        Assert.True(vm.Items.First(i => i.Job.Id == "j1").IsWaitingApproval);
        Assert.Null(vm.GetPendingRun("j2"));

        // 10:02 に承認すると、10:05 に j2 がセットされ、10:05 の Tick で動く
        _now = DateTime.Parse("2026-11-06 10:02:00");
        Assert.True(vm.ApproveJob("j1"));
        Assert.False(vm.Items.First(i => i.Job.Id == "j1").IsWaitingApproval);
        Assert.Equal(DateTime.Parse("2026-11-06 10:05:00"), vm.GetPendingRun("j2"));

        _now = DateTime.Parse("2026-11-06 10:05:00");
        await vm.TickAsync();
        Assert.Equal("j2", vm.History[0].JobId);
    }

    [Fact]
    public async Task グループ実行時の工程目次が次の工程プロンプトへ自動付与され_GroupNameとGroupRunIdが記録される()
    {
        var j1 = Job("j1", cron: "") with { Name = "台本作成", Prompt = "台本を書いて", Group = "動画制作", NextJobId = "j2", DelayMinutes = 0 };
        var j2 = Job("j2", cron: "") with { Name = "検収窓口", Prompt = "状況報告して", Group = "動画制作", RequireApproval = true };
        var prompts = new List<string>();
        var (vm, _) = Create(4, prompt =>
        {
            prompts.Add(prompt);
            return Reply(prompts.Count == 1 ? "第1工程の成果物を出力しました。" : "確認完了です。");
        }, j1, j2);

        await vm.RunGroupAsync(j1, "動画制作", 0, 2);

        Assert.Equal(2, prompts.Count);
        Assert.DoesNotContain("[この輪の実行記録", prompts[0]);
        Assert.Contains("[この輪の実行記録 | グループ: 動画制作 | RunId:", prompts[1]);
        Assert.Contains("1. 台本作成", prompts[1]);
        Assert.Contains("返答あり", prompts[1]);
        Assert.Contains("第1工程の成果物を出力しました。", prompts[1]);

        Assert.Equal(2, vm.History.Count);
        Assert.All(vm.History, r =>
        {
            Assert.Equal("動画制作", r.GroupName);
            Assert.False(string.IsNullOrWhiteSpace(r.GroupRunId));
        });
        Assert.Equal(vm.History[0].GroupRunId, vm.History[1].GroupRunId);
    }

    [Fact]
    public async Task HITL承認で一区切りリセットされ_次の区間のプロンプトには承認前の記録が載らない()
    {
        var j1 = Job("j1", cron: "") with { Name = "工程1", Prompt = "p1", Group = "制作", NextJobId = "j2", DelayMinutes = 0, RequireApproval = true };
        var j2 = Job("j2", cron: "") with { Name = "工程2", Prompt = "p2", Group = "制作", NextJobId = "j3", DelayMinutes = 0 };
        var j3 = Job("j3", cron: "") with { Name = "工程3", Prompt = "p3", Group = "制作", RequireApproval = true };
        var prompts = new List<string>();
        var (vm, _) = Create(5, prompt =>
        {
            prompts.Add(prompt);
            return Reply($"reply_{prompts.Count}");
        }, j1, j2, j3);

        await vm.RunGroupAsync(j1, "制作", 0, 3);
        Assert.Single(prompts);
        var firstRunId = vm.History[0].GroupRunId;

        Assert.True(vm.ApproveJob("j1"));
        await Task.Delay(50);

        // ApproveJob は同期的に RunAsync を開始するため、完了を待つ
        for (var i = 0; i < 40 && prompts.Count < 3; i++) await Task.Delay(25);

        Assert.Equal(3, prompts.Count);
        // 工程1の承認でリセットされるため、工程2には工程1の記録が載らず、工程3には工程2だけが載る
        Assert.DoesNotContain("1. 工程1", prompts[1]);
        Assert.Contains("1. 工程2", prompts[2]);
        Assert.DoesNotContain("工程1", prompts[2]);
        Assert.NotEqual(firstRunId, vm.History[0].GroupRunId);
    }

    [Fact]
    public void FormatReplyExcerptが空白正規化と150文字末尾切り詰めを行う()
    {
        Assert.Equal("", ScheduleViewModel.FormatReplyExcerpt("   \r\n  "));
        Assert.Equal("あいう えお", ScheduleViewModel.FormatReplyExcerpt("あいう\r\n  えお"));

        var longText = new string('A', 60) + new string('B', 150);
        var excerpt = ScheduleViewModel.FormatReplyExcerpt(longText);
        Assert.Equal("..." + new string('B', 150), excerpt);
    }

    [Fact]
    public async Task 今回のお題と共有ボードは1工程目からプロンプト先頭に注入され_承認コメントが次工程へ渡りボードへ追記される()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), "nk_test_" + Guid.NewGuid().ToString("N")[..6]);
        Directory.CreateDirectory(tempDir);
        try
        {
            var boardPath = Path.Combine(tempDir, "board.md");
            var j1 = Job("j1", cron: "") with { Name = "設計", Prompt = "p1", Group = "開発" };
            var j2 = Job("j2", cron: "") with { Name = "実装", Prompt = "p2", Group = "開発" };
            var prompts = new List<string>();
            var (vm, _) = Create(5, prompt =>
            {
                prompts.Add(prompt);
                return Reply("done");
            }, j1, j2);

            var createdPath = vm.EnsureSharedBoardFile("開発", boardPath, "モニター修正");
            Assert.Equal(boardPath, createdPath);
            Assert.True(File.Exists(boardPath));

            var steps = new[]
            {
                new ScheduleGroupStep("j1", 0, RequireApproval: true, Enabled: true),
                new ScheduleGroupStep("j2", 0, RequireApproval: true, Enabled: true),
            };
            Assert.True(vm.SaveGroupFlow(new ScheduleGroupConfig("開発", "", "j1", false, steps, "モニター修正", boardPath), new[] { j1, j2 }));

            await vm.RunGroupAsync(j1, "開発", 0, 2);
            Assert.Single(prompts);
            Assert.Contains("今回の目的: モニター修正", prompts[0]);
            Assert.Contains($"共有ボード: {boardPath}", prompts[0]);

            Assert.True(vm.ApproveJob("j1", "案Aで進めて"));
            for (var i = 0; i < 40 && prompts.Count < 2; i++) await Task.Delay(25);

            Assert.Equal(2, prompts.Count);
            Assert.Contains("案Aで進めて", prompts[1]);
            Assert.Contains("案Aで進めて", File.ReadAllText(boardPath));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public async Task HITL差し戻しでやり直しと1つ前の工程への差し戻しができる()
    {
        var j1 = Job("j1", cron: "") with { Name = "設計", Prompt = "p1", Group = "開発" };
        var j2 = Job("j2", cron: "") with { Name = "実装", Prompt = "p2", Group = "開発" };
        var prompts = new List<string>();
        var (vm, _) = Create(5, prompt =>
        {
            prompts.Add(prompt);
            return Reply("ok");
        }, j1, j2);

        var steps = new[]
        {
            new ScheduleGroupStep("j1", 0, RequireApproval: true, Enabled: true),
            new ScheduleGroupStep("j2", 0, RequireApproval: true, Enabled: true),
        };
        Assert.True(vm.SaveGroupFlow(new ScheduleGroupConfig("開発", "", "j1", false, steps), new[] { j1, j2 }));

        await vm.RunGroupAsync(j1, "開発", 0, 2);
        Assert.False(vm.CanRewindPrevious("j1")); // 1工程目なので前へは戻せない
        Assert.True(vm.RewindJob("j1", 0, "前提を見直して"));
        Assert.Equal("j1", vm.GetLastRewind("開発")?.FromJobId);
        Assert.Equal(0, vm.GetLastRewind("開発")?.StepOffset);
        for (var i = 0; i < 40 && prompts.Count < 2; i++) await Task.Delay(25);

        Assert.Equal(2, prompts.Count);
        Assert.Contains("前提を見直して", prompts[1]);

        Assert.True(vm.ApproveJob("j1"));
        Assert.Null(vm.GetLastRewind("開発"));
        for (var i = 0; i < 40 && prompts.Count < 3; i++) await Task.Delay(25);
        Assert.Equal(3, prompts.Count);
        Assert.True(vm.CanRewindPrevious("j2")); // 2工程目なので設計へ戻せる

        Assert.True(vm.RewindJob("j2", -1, "設計からやり直し"));
        Assert.Equal("j2", vm.GetLastRewind("開発")?.FromJobId);
        Assert.Equal("j1", vm.GetLastRewind("開発")?.ToJobId);
        Assert.Equal(-1, vm.GetLastRewind("開発")?.StepOffset);
        for (var i = 0; i < 40 && prompts.Count < 4; i++) await Task.Delay(25);
        Assert.Equal(4, prompts.Count);
        Assert.Contains("設計からやり直し", prompts[3]);
        Assert.Contains("p1", prompts[3]);
    }
}
