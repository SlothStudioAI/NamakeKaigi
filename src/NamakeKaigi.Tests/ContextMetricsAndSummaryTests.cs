using System.IO;
using NamakeKaigi.Models;
using NamakeKaigi.Services;
using NamakeKaigi.ViewModels;
using Xunit;

namespace NamakeKaigi.Tests;

public sealed class ContextMetricsAndSummaryTests
{
    [Fact]
    public void transcriptから最新のinput_tokensとcache_read_tokensを合算できる()
    {
        using var dir = new TempDir();
        var convId = "conv-123";
        var logsDir = Path.Combine(dir.Path, convId, ".system_generated", "logs");
        Directory.CreateDirectory(logsDir);
        File.WriteAllLines(Path.Combine(logsDir, "transcript.jsonl"), new[]
        {
            """{"step_index":1,"type":"USER_INPUT","content":"hello"}""",
            """{"step_index":2,"type":"PLANNER_RESPONSE","input_tokens":1000,"cache_read_tokens":5000}""",
            """{"step_index":3,"type":"PLANNER_RESPONSE","input_tokens":2500,"cache_read_tokens":12000}""",
        });

        var (inp, cache) = ContextMetricsService.ReadGeminiTokens(convId, dir.Path);
        Assert.Equal(2500, inp);
        Assert.Equal(12000, cache);

        var metrics = ContextMetricsService.Measure(
            new[]
            {
                new ChatEntry(Participants.UserId, "12345", DateTime.Now),
                new ChatEntry(Participants.GeminiId, "abcdef", DateTime.Now),
            },
            convId,
            dir.Path);

        Assert.Equal(2, metrics.MessageCount);
        Assert.Equal(11, metrics.TotalChars);
        Assert.Equal(14500, metrics.GeminiTotalTokens);
        Assert.Equal("2発言 · 11字 · 14,500 tok", ContextMetricsService.FormatLine(metrics));
    }

    [Fact]
    public void 不正な会話IDやファイルなしはnullになりアラート判定も各しきい値で動く()
    {
        using var dir = new TempDir();
        Assert.Equal((null, null), ContextMetricsService.ReadGeminiTokens(null, dir.Path));
        Assert.Equal((null, null), ContextMetricsService.ReadGeminiTokens("../escape", dir.Path));
        Assert.Equal((null, null), ContextMetricsService.ReadGeminiTokens("missing-id", dir.Path));

        var th = new SummarySettings(WarnMessages: 10, WarnChars: 100, WarnTokens: 1000);
        var stats = new Dictionary<string, (int, int)>();
        Assert.False(ContextMetricsService.IsOverThreshold(new ContextMetrics(9, 99, 500, 499, stats), th));
        Assert.True(ContextMetricsService.IsOverThreshold(new ContextMetrics(10, 50, null, null, stats), th));
        Assert.True(ContextMetricsService.IsOverThreshold(new ContextMetrics(2, 100, null, null, stats), th));
        Assert.True(ContextMetricsService.IsOverThreshold(new ContextMetrics(2, 10, 400, 600, stats), th));
    }

    [Fact]
    public async Task 新セッションの引き継ぎ要約は各AIの初回発言時だけ裏で添えられる()
    {
        using var dir = new TempDir();
        var claude = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, n) => new AgentReply($"c{n}", $"c-conv-{n}"));
        var gemini = new FakeAgent(Participants.GeminiId, "Gemini", (_, _, n) => new AgentReply($"g{n}", $"g-conv-{n}"));
        var log = new MarkdownLogWriter(dir.Path, DateTime.Now);

        var session = new ChatSession(
            new IChatAgent[] { claude, gemini },
            log,
            maxInjectChars: 4000,
            initialSummary: "## 決定事項\n- A案を採用");

        // 1回目: Claude と Gemini の両方に聞く -> 両方のプロンプトに引き継ぎ要約が入る
        await session.SendAsync("続きを相談", new[] { Participants.ClaudeId, Participants.GeminiId }, _ => { });
        Assert.Contains("【前の会議からの引き継ぎ要約】", claude.Calls[0].Prompt);
        Assert.Contains("A案を採用", claude.Calls[0].Prompt);
        Assert.Contains("【前の会議からの引き継ぎ要約】", gemini.Calls[0].Prompt);

        // 2回目: 会話IDがあるので引き継ぎ要約は添えない
        await session.SendAsync("2回目", new[] { Participants.ClaudeId }, _ => { });
        Assert.DoesNotContain("【前の会議からの引き継ぎ要約】", claude.Calls[1].Prompt);
    }

    [Fact]
    public async Task 要約して新しい会議へを実行すると要約を生成して新セッションへ切り替わる()
    {
        using var dir = new TempDir();
        var claude1 = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("了解です", "c1"));
        var claude2 = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("引き継ぎOK", "c2"));
        var summaryAgent = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("## 決定事項\n- テスト完了", "s1"));

        var count = 0;
        IChatSession CreateSession(string? summary)
        {
            count++;
            var agent = count == 1 ? claude1 : claude2;
            var gemini = new FakeAgent(Participants.GeminiId, "Gemini", (_, _, _) => new AgentReply("g", "g1"));
            var chappy = new FakeAgent(Participants.ChappyId, "Chappy", (_, _, _) => new AgentReply("p", "p1"));
            var log = new MarkdownLogWriter(Path.Combine(dir.Path, $"m{count}"), DateTime.Now);
            return new ChatSession(new IChatAgent[] { agent, gemini, chappy }, log, 4000, workDir: dir.Path, initialSummary: summary);
        }

        var summaryService = new MeetingSummaryService(_ => summaryAgent);
        var settings = new SummarySettings(Enabled: true, WarnMessages: 2, WarnChars: 10000, WarnTokens: 100000);
        var vm = new MainViewModel(
            () => CreateSession(null),
            summarySessionFactory: CreateSession,
            summaryService: summaryService,
            summarySettings: settings);

        vm.Target = ChatTarget.Claude;
        vm.InputText = "テスト発言";
        await vm.SendAsync();

        // ユーザー発言 + Claude返答 = 2発言 >= WarnMessages(2) なのでアラートON
        Assert.True(vm.IsContextAlert);
        Assert.True(vm.ShowSummarizeButton);
        Assert.True(vm.CanSummarize);

        await vm.SummarizeAndNewMeetingAsync();

        Assert.Single(summaryAgent.Calls);
        // 新セッションに切り替わり、引き継ぎ要約＋最後の1往復(ユーザー発言＋Claude返答)が見返し用として表示される
        Assert.Equal(3, vm.Messages.Count);
        Assert.All(vm.Messages, m => Assert.True(m.IsHandoverPreview));
        Assert.Contains("テスト完了", vm.Messages[0].Text);
        Assert.Equal("テスト発言", vm.Messages[1].Text);
        Assert.Equal("了解です", vm.Messages[2].Text);
        Assert.True(vm.ClaudeMember.CanChangePresence); // 見返し用プレビューだけでは参加者ロックされない
        vm.ClaudeMember.IsPresent = false;
        Assert.False(vm.ClaudeMember.IsPresent); // 実際にチェックを外せる
        vm.ClaudeMember.IsPresent = true;
        vm.Target = ChatTarget.Claude;
        Assert.False(vm.IsContextAlert);

        // 新セッションで発言すると裏で引き継ぎ要約が渡される
        vm.InputText = "新しい会議です";
        await vm.SendAsync();
        Assert.Contains("テスト完了", claude2.Calls[0].Prompt);
    }

    [Fact]
    public async Task バックフィルは4発言未満と自動実行を除いてsummary_mdを生成する()
    {
        using var dir = new TempDir();
        var t = new DateTime(2026, 11, 10, 12, 0, 0);

        // 1) 対象: 通常会議・4発言
        var normalDir = Path.Combine(dir.Path, "20261110_120000", "通常会議");
        MeetingStore.SaveState(Path.Combine(normalDir, MeetingStore.StateFileName), new MeetingState
        {
            StartedAt = t,
            Entries = new List<ChatEntry>
            {
                new(Participants.UserId, "1", t),
                new(Participants.ClaudeId, "2", t),
                new(Participants.UserId, "3", t),
                new(Participants.GeminiId, "4", t),
            },
        });

        // 2) 対象外: 3発言
        var shortDir = Path.Combine(dir.Path, "20261110_120000", "短い会議");
        MeetingStore.SaveState(Path.Combine(shortDir, MeetingStore.StateFileName), new MeetingState
        {
            StartedAt = t,
            Entries = new List<ChatEntry>
            {
                new(Participants.UserId, "1", t),
                new(Participants.ClaudeId, "2", t),
                new(Participants.UserId, "3", t),
            },
        });

        // 3) 対象外: 自動実行・4発言
        var autoDir = Path.Combine(dir.Path, "20261110_120000", "自動 夜の制作 0100");
        MeetingStore.SaveState(Path.Combine(autoDir, MeetingStore.StateFileName), new MeetingState
        {
            StartedAt = t,
            IsScheduled = true,
            Entries = new List<ChatEntry>
            {
                new(Participants.UserId, "1", t),
                new(Participants.ClaudeId, "2", t),
                new(Participants.UserId, "3", t),
                new(Participants.GeminiId, "4", t),
            },
        });

        var summaryAgent = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("## 要約\n完了", "s"));
        var backfill = new MeetingSummaryBackfillService(new MeetingSummaryService(_ => summaryAgent));

        var count = await backfill.BackfillAllAsync(dir.Path, new SummarySettings(Enabled: true));
        Assert.Equal(1, count);
        Assert.True(File.Exists(Path.Combine(normalDir, MeetingStore.SummaryFileName)));
        Assert.False(File.Exists(Path.Combine(shortDir, MeetingStore.SummaryFileName)));
        Assert.False(File.Exists(Path.Combine(autoDir, MeetingStore.SummaryFileName)));
    }

    [Fact]
    public void 古い会議は30日以上でarchiveに移動され一覧から除外される()
    {
        using var dir = new TempDir();
        var now = new DateTime(2026, 11, 13, 12, 0, 0);
        var oldTime = new DateTime(2026, 10, 1, 10, 0, 0); // 43日前
        var recentTime = new DateTime(2026, 11, 1, 10, 0, 0); // 12日前

        var oldDir = Path.Combine(dir.Path, "20261001_100000", "古い会議");
        var oldStatePath = Path.Combine(oldDir, MeetingStore.StateFileName);
        MeetingStore.SaveState(oldStatePath, new MeetingState
        {
            StartedAt = oldTime,
            Entries = new List<ChatEntry> { new(Participants.UserId, "old", oldTime) },
        });
        // 最終更新日時も古くする
        File.SetLastWriteTime(oldStatePath, oldTime);
        Directory.SetLastWriteTime(oldDir, oldTime);

        var recentDir = Path.Combine(dir.Path, "20261101_100000", "最近の会議");
        MeetingStore.SaveState(Path.Combine(recentDir, MeetingStore.StateFileName), new MeetingState
        {
            StartedAt = recentTime,
            Entries = new List<ChatEntry> { new(Participants.UserId, "recent", recentTime) },
        });

        var moved = MeetingArchiveService.ArchiveOldMeetings(dir.Path, archiveDays: 30, now);
        Assert.Equal(1, moved);
        Assert.False(Directory.Exists(oldDir));
        Assert.True(Directory.Exists(Path.Combine(dir.Path, MeetingStore.ArchiveDirName, "2026-10", "20261001_100000", "古い会議")));
        Assert.True(Directory.Exists(recentDir));

        var listed = MeetingStore.ListMeetings(dir.Path);
        Assert.Single(listed);
        Assert.Equal("最近の会議", listed[0].MeetingName);
    }

    [Fact]
    public void 簡易表示モード切替でSummaryAgentOptionsの表示名が更新され選択AIが維持される()
    {
        using var dir = new TempDir();
        IChatSession CreateSession()
        {
            var claude = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("ok", "c1"));
            var gemini = new FakeAgent(Participants.GeminiId, "Gemini", (_, _, _) => new AgentReply("ok", "g1"));
            var chappy = new FakeAgent(Participants.ChappyId, "Chappy", (_, _, _) => new AgentReply("ok", "p1"));
            var agyClaude = new FakeAgent(Participants.AgyClaudeId, "AgyClaude", (_, _, _) => new AgentReply("ok", "p1"));
            var log = new MarkdownLogWriter(Path.Combine(dir.Path, "m"), DateTime.Now);
            return new ChatSession(new IChatAgent[] { claude, gemini, chappy, agyClaude }, log, 4000);
        }

        var vm = new MainViewModel(
            CreateSession,
            summarySettings: new SummarySettings(Enabled: true, AgentId: Participants.GeminiId));

        var raised = new List<string>();
        vm.PropertyChanged += (_, e) => { if (e.PropertyName is not null) raised.Add(e.PropertyName); };

        Assert.Contains(vm.SummaryAgentOptions, o => o.Id == Participants.GeminiId && o.Label == "Gemini");
        Assert.Contains(vm.SummaryAgentOptions, o => o.Id == Participants.AgyClaudeId && o.Label == "Claude(agy)");

        vm.IsBusinessMode = true;

        Assert.DoesNotContain(nameof(MainViewModel.SummaryAgentOptions), raised);
        Assert.Contains(nameof(MainViewModel.SelectedSummaryAgentId), raised);
        Assert.Contains(vm.SummaryAgentOptions, o => o.Id == Participants.GeminiId && o.Label == "Gemini");
        Assert.Equal(Participants.GeminiId, vm.SelectedSummaryAgentId);

        // WPF ComboBox が ItemsSource 差し替え時に一時的に null を書き戻しても、選択AIがリセットされない
        vm.SelectedSummaryAgentId = null!;
        Assert.Equal(Participants.GeminiId, vm.SelectedSummaryAgentId);
    }

    [Fact]
    public void 引き継ぎ時の部屋名に日付が付き同日重複があれば連番が付く()
    {
        var today = new DateTime(2026, 11, 14);

        // 基本: 部屋名_yyyyMMdd
        Assert.Equal(
            "なまけ会議室_20261114",
            MainViewModel.BuildHandoverRoomTitle("なまけ会議室", today, Array.Empty<string>(), 30));

        // 同日重複あり: _2, _3
        Assert.Equal(
            "なまけ会議室_20261114_2",
            MainViewModel.BuildHandoverRoomTitle("なまけ会議室", today, new[] { "なまけ会議室_20261114" }, 30));
        Assert.Equal(
            "なまけ会議室_20261114_3",
            MainViewModel.BuildHandoverRoomTitle("なまけ会議室", today, new[] { "なまけ会議室_20261114", "なまけ会議室_20261114_2" }, 30));

        // すでに _yyyyMMdd や _yyyyMMdd_2 が付いていれば、二重にせず置き換える
        Assert.Equal(
            "なまけ会議室_20261114_2",
            MainViewModel.BuildHandoverRoomTitle("なまけ会議室_20261113_2", today, new[] { "なまけ会議室_20261114" }, 30));

        // 最大文字数を超える場合はベース名側を切り詰めて日付サフィックスを残す
        var trimmed = MainViewModel.BuildHandoverRoomTitle("とても長い会議室の名前テスト用文字列", today, Array.Empty<string>(), 15);
        Assert.Equal(15, trimmed.Length);
        Assert.EndsWith("_20261114", trimmed);
    }

    [Fact]
    public async Task 要約AIが自動設定のとき先頭AIがエラーなら次の利用可能なAIへフォールバックする()
    {
        var entries = new[] { new ChatEntry(Participants.UserId, "議題", DateTime.Now) };
        var claude = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => throw new InvalidOperationException("Claude error"));
        var gemini = new FakeAgent(Participants.GeminiId, "Gemini", (_, _, _) => new AgentReply("## 決定事項\n- Geminiで要約成功", "g1"));
        var chappy = new FakeAgent(Participants.ChappyId, "Chappy", (_, _, _) => new AgentReply("unused", "p1"));

        var service = new MeetingSummaryService(s => s.AgentId switch
        {
            Participants.ClaudeId => claude,
            Participants.GeminiId => gemini,
            Participants.ChappyId => chappy,
            _ => null,
        });

        var result = await service.SummarizeAsync(entries, new SummarySettings(Enabled: true, AgentId: ""));

        Assert.Contains("Geminiで要約成功", result);
        Assert.Single(claude.Calls);
        Assert.Single(gemini.Calls);
        Assert.Empty(chappy.Calls);
    }

    [Fact]
    public async Task 要約AIが明示指定のときはエラーでも別AIへフォールバックしない()
    {
        var entries = new[] { new ChatEntry(Participants.UserId, "議題", DateTime.Now) };
        var claude = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => throw new InvalidOperationException("Claude error"));
        var gemini = new FakeAgent(Participants.GeminiId, "Gemini", (_, _, _) => new AgentReply("unused", "g1"));

        var service = new MeetingSummaryService(s => s.AgentId == Participants.ClaudeId ? claude : gemini);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SummarizeAsync(entries, new SummarySettings(Enabled: true, AgentId: Participants.ClaudeId)));
        Assert.Single(claude.Calls);
        Assert.Empty(gemini.Calls);
    }

    [Fact]
    public async Task 要約して新しい会議へを実行すると各AIの権限も新会議へ引き継がれる()
    {
        using var dir = new TempDir();
        var count = 0;
        IChatSession CreateSession(string? summary)
        {
            count++;
            var claude = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("c", "c1"))
            {
                CanWrite = true,
                CanFull = true,
            };
            var gemini = new FakeAgent(Participants.GeminiId, "Gemini", (_, _, _) => new AgentReply("g", "g1"))
            {
                CanWrite = true,
                CanFull = true,
            };
            var chappy = new FakeAgent(Participants.ChappyId, "Chappy", (_, _, _) => new AgentReply("p", "p1"))
            {
                CanWrite = true,
                CanFull = true,
            };
            var log = new MarkdownLogWriter(Path.Combine(dir.Path, $"m{count}"), DateTime.Now);
            return new ChatSession(new IChatAgent[] { claude, gemini, chappy }, log, 4000, initialSummary: summary);
        }

        var summaryAgent = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("## 決定事項\n- OK", "s1"));
        var vm = new MainViewModel(
            () => CreateSession(null),
            summarySessionFactory: CreateSession,
            summaryService: new MeetingSummaryService(_ => summaryAgent),
            summarySettings: new SummarySettings(Enabled: true));

        vm.ClaudeMember.SelectedLevelId = PermissionLevelOption.PartialId;
        vm.GeminiMember.SelectedLevelId = PermissionLevelOption.FullId;
        vm.Target = ChatTarget.Claude;
        vm.InputText = "テスト";
        await vm.SendAsync();

        await vm.SummarizeAndNewMeetingAsync();

        Assert.Equal(PermissionLevelOption.PartialId, vm.ClaudeMember.SelectedLevelId);
        Assert.Equal(PermissionLevelOption.FullId, vm.GeminiMember.SelectedLevelId);
        Assert.Equal(PermissionLevelOption.ReadId, vm.ChappyMember.SelectedLevelId);
    }

    [Fact]
    public void コンテキスト目安は既定で20万トークン以上になるとアラートになる()
    {
        var th = new SummarySettings();
        var stats = new Dictionary<string, (int, int)>();

        Assert.Equal(200000, th.WarnTokens);

        Assert.False(ContextMetricsService.IsOverThreshold(new ContextMetrics(10, 5000, 100000, 99999, stats), th));
        Assert.True(ContextMetricsService.IsOverThreshold(new ContextMetrics(10, 5000, 100000, 100000, stats), th));
        Assert.True(ContextMetricsService.IsOverThreshold(new ContextMetrics(10, 5000, 100000, 150000, stats), th));
    }

    [Fact]
    public void ClaudeとCodexのセッションjsonlからトークン数を取得しツールチップに表示できる()
    {
        using var claudeDir = new TempDir();
        using var codexDir = new TempDir();

        var claudeSub = Directory.CreateDirectory(Path.Combine(claudeDir.Path, "C--Work"));
        File.WriteAllLines(Path.Combine(claudeSub.FullName, "claude-123.jsonl"), new[]
        {
            """{"type":"assistant","message":{"usage":{"input_tokens":0,"cache_read_input_tokens":0}}}""",
            """{"type":"assistant","message":{"usage":{"input_tokens":1200,"cache_creation_input_tokens":300,"cache_read_input_tokens":4500}}}"""
        });

        var codexSub = Directory.CreateDirectory(Path.Combine(codexDir.Path, "2026", "11", "18"));
        File.WriteAllLines(Path.Combine(codexSub.FullName, "rollout-2026-11-18-codex-456.jsonl"), new[]
        {
            """{"type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":12000}}}}""",
            """{"type":"event_msg","payload":{"type":"token_count","info":{"last_token_usage":{"input_tokens":25662}}}}"""
        });

        var entries = new List<ChatEntry>
        {
            new(Participants.ClaudeId, "hello", DateTime.Now),
            new(Participants.ChappyId, "world", DateTime.Now),
        };
        var ids = new Dictionary<string, string>
        {
            [Participants.ClaudeId] = "claude-123",
            [Participants.ChappyId] = "codex-456",
        };

        var metrics = ContextMetricsService.Measure(entries, ids, claudeProjectsDir: claudeDir.Path, codexSessionsDir: codexDir.Path);
        Assert.Equal(6000, metrics.AgentTokens![Participants.ClaudeId]);
        Assert.Equal(25662, metrics.AgentTokens![Participants.ChappyId]);
        Assert.Equal("2発言 · 10字 · 25,662 tok", ContextMetricsService.FormatLine(metrics));

        var tip = ContextMetricsService.FormatTooltip(metrics, new SummarySettings());
        Assert.Contains("約6,000 tok", tip);
        Assert.Contains("約25,662 tok", tip);
    }

    [Fact]
    public void 過去の会議をそのまま開くと保存されていた権限が全部も含めて復元される()
    {
        using var dir = new TempDir();
        var t = new DateTime(2026, 11, 10, 12, 0, 0);
        var pastDir = Path.Combine(dir.Path, "20261110_120000", "権限あり会議");
        MeetingStore.SaveState(Path.Combine(pastDir, MeetingStore.StateFileName), new MeetingState
        {
            StartedAt = t,
            Entries = new List<ChatEntry>
            {
                new(Participants.UserId, "議題A", t, TargetIds: new[] { Participants.ClaudeId, Participants.GeminiId }),
                new(Participants.ClaudeId, "c-ok", t),
                new(Participants.GeminiId, "g-ok", t),
            },
            Levels = new Dictionary<string, string>
            {
                [Participants.ClaudeId] = PermissionLevelOption.PartialId,
                [Participants.GeminiId] = PermissionLevelOption.FullId,
            },
        });

        IChatSession CreateSession(MeetingState? restored = null)
        {
            var claude = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("c", "c1"))
            {
                CanWrite = true,
                CanFull = true,
            };
            var gemini = new FakeAgent(Participants.GeminiId, "Gemini", (_, _, _) => new AgentReply("g", "g1"))
            {
                CanWrite = true,
                CanFull = true,
            };
            var chappy = new FakeAgent(Participants.ChappyId, "Chappy", (_, _, _) => new AgentReply("p", "p1"))
            {
                CanWrite = true,
                CanFull = true,
            };
            var log = new MarkdownLogWriter(Path.Combine(dir.Path, "current"), DateTime.Now);
            return new ChatSession(
                new IChatAgent[] { claude, gemini, chappy },
                log,
                4000,
                restoredState: restored,
                openPastMeeting: path => CreateSession(MeetingStore.LoadState(path)));
        }

        var vm = new MainViewModel(() => CreateSession());
        vm.OpenPastMeeting(pastDir);

        Assert.Equal(PermissionLevelOption.PartialId, vm.ClaudeMember.SelectedLevelId);
        Assert.Equal(PermissionLevelOption.FullId, vm.GeminiMember.SelectedLevelId);
        Assert.Equal(PermissionLevelOption.ReadId, vm.ChappyMember.SelectedLevelId);
    }

    [Fact]
    public void 先頭タグを付けて引き継いだ場合も旧世代の同名会議が引き継ぎ済み扱いになる()
    {
        using var dir = new TempDir();
        var t1 = new DateTime(2026, 12, 1, 10, 0, 0);
        var t2 = new DateTime(2026, 12, 5, 10, 0, 0);

        // 旧世代: タグなし「なまけ会議」
        var oldDir = Path.Combine(dir.Path, "20261201_100000", "なまけ会議");
        MeetingStore.SaveState(Path.Combine(oldDir, MeetingStore.StateFileName), new MeetingState
        {
            StartedAt = t1,
            Entries = new List<ChatEntry> { new(Participants.UserId, "旧会議", t1) },
        });

        // 新世代: タグ付き「【開発】なまけ会議_20261205」(InitialSummaryあり)
        var newDir = Path.Combine(dir.Path, "20261205_100000", "【開発】なまけ会議_20261205");
        MeetingStore.SaveState(Path.Combine(newDir, MeetingStore.StateFileName), new MeetingState
        {
            StartedAt = t2,
            InitialSummary = "引き継ぎ要約",
            Entries = new List<ChatEntry> { new(Participants.UserId, "新会議", t2) },
        });

        // 別カテゴリの同名会議: 「【仕事】なまけ会議」は巻き込まれて隠れない
        var otherDir = Path.Combine(dir.Path, "20261202_100000", "【仕事】なまけ会議");
        MeetingStore.SaveState(Path.Combine(otherDir, MeetingStore.StateFileName), new MeetingState
        {
            StartedAt = t1.AddDays(1),
            Entries = new List<ChatEntry> { new(Participants.UserId, "仕事会議", t1.AddDays(1)) },
        });

        var list = MeetingStore.ListMeetings(dir.Path);
        Assert.True(list.Single(m => m.FolderPath == oldDir).IsHandedOver);
        Assert.False(list.Single(m => m.FolderPath == newDir).IsHandedOver);
        Assert.False(list.Single(m => m.FolderPath == otherDir).IsHandedOver);

        // 手動での非表示(引き継ぎ済み設定)と解除も動作する
        MeetingStore.SetHandedOver(otherDir, true);
        Assert.True(MeetingStore.LoadState(otherDir).IsHandedOver);
        MeetingStore.SetHandedOver(otherDir, false);
        Assert.False(MeetingStore.LoadState(otherDir).IsHandedOver);

        // 自動判定で隠れていた旧世代を手動で「一覧に戻す」と、再読込後も一覧に残り、再度隠すとまた隠れる
        MeetingStore.SetHandedOver(oldDir, false);
        var afterUnhide = MeetingStore.ListMeetings(dir.Path);
        Assert.False(afterUnhide.Single(m => m.FolderPath == oldDir).IsHandedOver);

        MeetingStore.SetHandedOver(oldDir, true);
        var afterRehide = MeetingStore.ListMeetings(dir.Path);
        Assert.True(afterRehide.Single(m => m.FolderPath == oldDir).IsHandedOver);
    }

    [Fact]
    public async Task 引き継ぎ要約の吹き出しは指定された要約担当AIの発言として表示される()
    {
        using var dir = new TempDir();
        var count = 0;
        IChatSession CreateSession(string? summary)
        {
            count++;
            var claude = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("c", "c1"));
            var gemini = new FakeAgent(Participants.GeminiId, "Gemini", (_, _, _) => new AgentReply("g", "g1"));
            var chappy = new FakeAgent(Participants.ChappyId, "Chappy", (_, _, _) => new AgentReply("p", "p1"));
            var log = new MarkdownLogWriter(Path.Combine(dir.Path, $"m{count}"), DateTime.Now);
            return new ChatSession(new IChatAgent[] { claude, gemini, chappy }, log, 4000, workDir: dir.Path, initialSummary: summary);
        }

        var geminiSummaryAgent = new FakeAgent(Participants.GeminiId, "Gemini", (_, _, _) => new AgentReply("## 決定事項\n- Geminiで要約", "s1"));
        var summaryService = new MeetingSummaryService(s => s.AgentId == Participants.GeminiId ? geminiSummaryAgent : null);
        var settings = new SummarySettings(Enabled: true, AgentId: Participants.GeminiId);
        var vm = new MainViewModel(
            () => CreateSession(null),
            summarySessionFactory: CreateSession,
            summaryService: summaryService,
            summarySettings: settings);

        vm.Target = ChatTarget.Claude;
        vm.InputText = "テスト";
        await vm.SendAsync();

        await vm.SummarizeAndNewMeetingAsync();

        Assert.Equal(Participants.GeminiId, vm.Messages[0].Speaker.Id);
        Assert.Contains("Geminiで要約", vm.Messages[0].Text);
    }

    [Fact]
    public async Task 要約AIが自動のとき実際に成功した候補AIが引き継ぎ要約の吹き出し発言者になる()
    {
        using var dir = new TempDir();
        var count = 0;
        IChatSession CreateSession(string? summary)
        {
            count++;
            var claude = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("c", "c1"));
            var gemini = new FakeAgent(Participants.GeminiId, "Gemini", (_, _, _) => new AgentReply("g", "g1"));
            var chappy = new FakeAgent(Participants.ChappyId, "Chappy", (_, _, _) => new AgentReply("p", "p1"));
            var log = new MarkdownLogWriter(Path.Combine(dir.Path, $"m{count}"), DateTime.Now);
            return new ChatSession(new IChatAgent[] { claude, gemini, chappy }, log, 4000, workDir: dir.Path, initialSummary: summary);
        }

        var geminiSummaryAgent = new FakeAgent(Participants.GeminiId, "Gemini", (_, _, _) => new AgentReply("## 決定事項\n- フォールバックでGemini要約", "s1"));
        // 自動選択の1番目(Claude)は使えず、2番目(Gemini)で成功するケース
        var summaryService = new MeetingSummaryService(s => s.AgentId == Participants.GeminiId ? geminiSummaryAgent : null);
        var settings = new SummarySettings(Enabled: true, AgentId: "");
        var vm = new MainViewModel(
            () => CreateSession(null),
            summarySessionFactory: CreateSession,
            summaryService: summaryService,
            summarySettings: settings);

        vm.Target = ChatTarget.Claude;
        vm.InputText = "テスト";
        await vm.SendAsync();

        await vm.SummarizeAndNewMeetingAsync();

        Assert.Equal(Participants.GeminiId, vm.Messages[0].Speaker.Id);
        Assert.Contains("フォールバックでGemini要約", vm.Messages[0].Text);
    }

    [Fact]
    public async Task 引き継ぎ後の会議で最初の発言をするとCanAddMemberと参加ロックの変更通知が発火する()
    {
        using var dir = new TempDir();
        var count = 0;
        IChatSession CreateSession(string? summary)
        {
            count++;
            var claude = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("c", "c1"));
            var gemini = new FakeAgent(Participants.GeminiId, "Gemini", (_, _, _) => new AgentReply("g", "g1"));
            var chappy = new FakeAgent(Participants.ChappyId, "Chappy", (_, _, _) => new AgentReply("p", "p1"));
            var agyClaude = new FakeAgent(Participants.AgyClaudeId, "Claude(agy)", (_, _, _) => new AgentReply("ac", "ac1"));
            var log = new MarkdownLogWriter(Path.Combine(dir.Path, $"m{count}"), DateTime.Now);
            return new ChatSession(new IChatAgent[] { claude, gemini, chappy, agyClaude }, log, 4000, workDir: dir.Path, initialSummary: summary);
        }

        var summaryAgent = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("## 決定事項\n- 要約", "s1"));
        var summaryService = new MeetingSummaryService(_ => summaryAgent);
        var vm = new MainViewModel(
            () => CreateSession(null),
            summarySessionFactory: CreateSession,
            summaryService: summaryService,
            summarySettings: new SummarySettings(Enabled: true));

        vm.Target = ChatTarget.Claude;
        vm.InputText = "旧会議";
        await vm.SendAsync();
        await vm.SummarizeAndNewMeetingAsync();

        // 引き継ぎ直後はプレビューのみで未開始なのでメンバー追加・変更可能
        Assert.True(vm.CanAddMember);
        Assert.True(vm.ClaudeMember.CanChangePresence);

        var changedProps = new List<string?>();
        vm.PropertyChanged += (_, e) => changedProps.Add(e.PropertyName);

        vm.Target = ChatTarget.Claude;
        vm.InputText = "新会議の最初の発言";
        await vm.SendAsync();

        Assert.False(vm.CanAddMember);
        Assert.False(vm.ClaudeMember.CanChangePresence);
        Assert.Contains(nameof(MainViewModel.CanAddMember), changedProps);
    }

    [Fact]
    public void 会議のスターを保存しListMeetingsで読み込める()
    {
        using var dir = new TempDir();
        var t = new DateTime(2026, 12, 19, 10, 0, 0);
        var folder = Path.Combine(dir.Path, "20261219_100000", "スター検証");
        MeetingStore.SaveState(Path.Combine(folder, MeetingStore.StateFileName), new MeetingState
        {
            StartedAt = t,
            Entries = new List<ChatEntry> { new(Participants.UserId, "テスト", t) },
        });

        Assert.False(MeetingStore.ListMeetings(dir.Path).Single().IsStarred);

        MeetingStore.SetStarred(folder, true);
        var starred = MeetingStore.ListMeetings(dir.Path).Single();
        Assert.True(starred.IsStarred);
        Assert.Equal("★", starred.StarGlyph);

        MeetingStore.SetStarred(folder, false);
        var unstarred = MeetingStore.ListMeetings(dir.Path).Single();
        Assert.False(unstarred.IsStarred);
        Assert.Equal("☆", unstarred.StarGlyph);
    }

    [Fact]
    public void FilterForDisplayでスター付きが先頭になりstarredOnlyで絞り込める()
    {
        var t = new DateTime(2026, 12, 19, 10, 0, 0);
        var newest = new SavedMeetingSummary("d/最新", "p1", "p1/log.md", t.AddHours(3), "最新", 1, true, IsStarred: false);
        var middle = new SavedMeetingSummary("d/中間", "p2", "p2/log.md", t.AddHours(2), "中間", 1, true, IsStarred: false);
        var oldStar = new SavedMeetingSummary("d/旧スター", "p3", "p3/log.md", t.AddHours(1), "旧スター", 1, true, IsStarred: true);
        var handedOverStar = new SavedMeetingSummary("d/引継済スター", "p4", "p4/log.md", t, "引継済スター", 1, true, IsHandedOver: true, IsStarred: true);
        var all = new[] { newest, middle, oldStar, handedOverStar };

        // 通常表示(件数上限3): スター付き2件が先頭に入り、最新の未スター1件が続く
        var (visible, hidden) = Views.PastMeetingsWindow.FilterForDisplay(all, hideScheduled: true, showAll: false, limit: 3);
        Assert.Equal(new[] { "p3", "p4", "p1" }, visible.Select(m => m.FolderPath));
        Assert.Equal(1, hidden);

        // ★のみ表示: 引き継ぎ済みでも★なら表示され、未スターは出ない
        var (onlyStars, starHidden) = Views.PastMeetingsWindow.FilterForDisplay(all, hideScheduled: true, showAll: false, limit: 3, starredOnly: true);
        Assert.Equal(new[] { "p3", "p4" }, onlyStars.Select(m => m.FolderPath));
        Assert.Equal(0, starHidden);

        // 検索時もスター付きが先頭
        var (searched, _) = Views.PastMeetingsWindow.FilterForDisplay(all, hideScheduled: true, showAll: false, query: "会議", textProvider: _ => "会議");
        Assert.Equal(new[] { "p3", "p4", "p1", "p2" }, searched.Select(m => m.FolderPath));

        // showAll 時もスター付きが先頭
        var (shownAll, allHidden) = Views.PastMeetingsWindow.FilterForDisplay(all, hideScheduled: true, showAll: true);
        Assert.Equal(new[] { "p3", "p4", "p1", "p2" }, shownAll.Select(m => m.FolderPath));
        Assert.Equal(0, allHidden);

        // starredOnly + query でもスター付きのみ絞り込まれる
        var (starSearched, _) = Views.PastMeetingsWindow.FilterForDisplay(all, hideScheduled: true, showAll: false, query: "会議", textProvider: _ => "会議", starredOnly: true);
        Assert.Equal(new[] { "p3", "p4" }, starSearched.Select(m => m.FolderPath));
    }

    [Fact]
    public void TransferStarは同一フォルダや未スター元では何もしない()
    {
        using var dir = new TempDir();
        var t = new DateTime(2026, 12, 19, 10, 0, 0);
        var starredDir = Path.Combine(dir.Path, "20261219_100000", "スターあり");
        MeetingStore.SaveState(Path.Combine(starredDir, MeetingStore.StateFileName), new MeetingState
        {
            StartedAt = t,
            IsStarred = true,
            Entries = new List<ChatEntry> { new(Participants.UserId, "a", t) },
        });
        var plainDir = Path.Combine(dir.Path, "20261219_100500", "スターなし");
        MeetingStore.SaveState(Path.Combine(plainDir, MeetingStore.StateFileName), new MeetingState
        {
            StartedAt = t.AddMinutes(5),
            IsStarred = false,
            Entries = new List<ChatEntry> { new(Participants.UserId, "b", t.AddMinutes(5)) },
        });

        // 同一フォルダ(末尾区切り違い含む)では消さずにfalse
        Assert.False(MeetingStore.TransferStar(starredDir, starredDir + Path.DirectorySeparatorChar));
        Assert.True(MeetingStore.LoadState(starredDir).IsStarred);

        // 元が未スターなら先を変更せずfalse
        Assert.False(MeetingStore.TransferStar(plainDir, starredDir));
        Assert.False(MeetingStore.LoadState(plainDir).IsStarred);
        Assert.True(MeetingStore.LoadState(starredDir).IsStarred);
    }

    [Fact]
    public async Task 要約引き継ぎで今の会議のスターが新会議へ移り旧会議から消える()
    {
        using var dir = new TempDir();
        var count = 0;
        IChatSession CreateSession(string? summary)
        {
            count++;
            var claude = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("c", "c1"));
            var gemini = new FakeAgent(Participants.GeminiId, "Gemini", (_, _, _) => new AgentReply("g", "g1"));
            var chappy = new FakeAgent(Participants.ChappyId, "Chappy", (_, _, _) => new AgentReply("p", "p1"));
            var log = new MarkdownLogWriter(Path.Combine(dir.Path, $"m{count}"), DateTime.Now);
            return new ChatSession(new IChatAgent[] { claude, gemini, chappy }, log, 4000, workDir: dir.Path, initialSummary: summary);
        }

        var summaryAgent = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("## 決定事項\n- 要約", "s1"));
        var summaryService = new MeetingSummaryService(_ => summaryAgent);
        var vm = new MainViewModel(
            () => CreateSession(null),
            summarySessionFactory: CreateSession,
            summaryService: summaryService,
            summarySettings: new SummarySettings(Enabled: true));

        vm.Target = ChatTarget.Claude;
        vm.InputText = "旧会議";
        await vm.SendAsync();

        var oldFolder = Path.GetDirectoryName(vm.LogPath)!;
        MeetingStore.SetStarred(oldFolder, true);
        Assert.True(MeetingStore.LoadState(oldFolder).IsStarred);

        await vm.SummarizeAndNewMeetingAsync();

        var newFolder = Path.GetDirectoryName(vm.LogPath)!;
        Assert.NotEqual(oldFolder, newFolder);
        Assert.False(MeetingStore.LoadState(oldFolder).IsStarred);
        Assert.True(MeetingStore.LoadState(newFolder).IsStarred);

        // 引き継ぎ後の新会議で発言して SaveState() が走ってもスターが消えないことを確認
        vm.Target = ChatTarget.Claude;
        vm.InputText = "新会議の発言";
        await vm.SendAsync();
        Assert.True(MeetingStore.LoadState(newFolder).IsStarred);
    }

    [Fact]
    public void 引き継ぎ要約がある未発言の会議もスター付きでListMeetingsに表示される()
    {
        using var dir = new TempDir();
        var t = new DateTime(2026, 12, 19, 22, 0, 0);
        var handoverDir = Path.Combine(dir.Path, "20261219_220000", "引継未発言");
        MeetingStore.SaveState(Path.Combine(handoverDir, MeetingStore.StateFileName), new MeetingState
        {
            StartedAt = t,
            InitialSummary = "## 決定事項\n- 要約テキスト",
            IsStarred = true,
            Entries = new List<ChatEntry>(),
        });
        var emptyDir = Path.Combine(dir.Path, "20261219_220100", "普通の空会議");
        MeetingStore.SaveState(Path.Combine(emptyDir, MeetingStore.StateFileName), new MeetingState
        {
            StartedAt = t.AddMinutes(1),
            IsStarred = false,
            Entries = new List<ChatEntry>(),
        });

        var list = MeetingStore.ListMeetings(dir.Path);
        Assert.Single(list);
        Assert.Equal(handoverDir, list[0].FolderPath);
        Assert.True(list[0].IsStarred);
        Assert.Equal("（引き継ぎ済み・未発言）", list[0].Title);
    }

    [Fact]
    public async Task 要約引き継ぎ時に仮名の会議フォルダがゴーストとして残らない()
    {
        using var dir = new TempDir();
        var sessionDir = Path.Combine(dir.Path, "20261222_130000");
        IChatSession CreateSession(string? summary)
        {
            var claude = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("c", "c1"));
            var gemini = new FakeAgent(Participants.GeminiId, "Gemini", (_, _, _) => new AgentReply("g", "g1"));
            var chappy = new FakeAgent(Participants.ChappyId, "Chappy", (_, _, _) => new AgentReply("p", "p1"));
            var log = new MarkdownLogWriter(sessionDir, new DateTime(2026, 12, 22, 13, 0, 0));
            return new ChatSession(new IChatAgent[] { claude, gemini, chappy }, log, 4000, workDir: dir.Path, initialSummary: summary);
        }

        var summaryAgent = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("## 決定事項\n- 要約", "s1"));
        var summaryService = new MeetingSummaryService(_ => summaryAgent);
        var vm = new MainViewModel(
            () => CreateSession(null),
            summarySessionFactory: CreateSession,
            summaryService: summaryService,
            summarySettings: new SummarySettings(Enabled: true));
        vm.RenameRoom("開発部屋");

        // 権限引き継ぎが走るように書き込み可能・権限段階を上げた状態で引き継ぐ
        var claudeMember = vm.Members.First(m => m.Participant.Id == Participants.ClaudeId);
        claudeMember.SelectedLevelId = PermissionLevelOption.PartialId;

        vm.Target = ChatTarget.Claude;
        vm.InputText = "旧会議の発言";
        await vm.SendAsync();

        await vm.SummarizeAndNewMeetingAsync();

        var ghostDir = Path.Combine(sessionDir, MarkdownLogWriter.DefaultFolderName);
        var newFolder = Path.GetDirectoryName(vm.LogPath)!;
        Assert.False(Directory.Exists(ghostDir));
        Assert.NotEqual(MarkdownLogWriter.DefaultFolderName, Path.GetFileName(newFolder));
        Assert.True(File.Exists(Path.Combine(newFolder, MeetingStore.StateFileName)));
    }
}
