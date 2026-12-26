using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using System.Windows.Threading;
using NamakeKaigi.Models;
using NamakeKaigi.Services;
using NamakeKaigi.Services.Remote;
using NamakeKaigi.ViewModels;
using NamakeKaigi.Views;

namespace NamakeKaigi.Tests;

/// <summary>
/// 外部CLIだけ FakeAgent に差し替え、MainViewModel・ChatSession・MeetingStore・MarkdownLogWriter・実ファイルを
/// つないで確認する結合シナリオテスト。
/// </summary>
public class IntegrationScenarioTests
{
    private static IChatAgent CreateClaudeAgent() => new FakeAgent(
        Participants.ClaudeId,
        "Claude",
        (_, convId, n) => new AgentReply($"Claude返答#{n}", convId ?? $"claude-conv-{n}"))
    {
        CanWrite = true,
        CanFull = true,
        ModelOptions = new[]
        {
            new ModelOption("fake-model", "fake-model"),
            new ModelOption("claude-opus-test", "claude-opus-test"),
        },
    };

    private static IChatAgent CreateGeminiAgent() => new FakeAgent(
        Participants.GeminiId,
        "Gemini",
        (_, convId, n) => new AgentReply($"Gemini返答#{n}", convId ?? $"gemini-conv-{n}"))
    {
        CanWrite = true,
        CanFull = true,
        ModelOptions = new[]
        {
            new ModelOption("fake-model", "fake-model"),
            new ModelOption("gemini-pro-test", "gemini-pro-test"),
        },
    };

    private static IChatAgent CreateChappyAgent() => new FakeAgent(
        Participants.ChappyId,
        "Chappy",
        (_, convId, n) => new AgentReply($"Chappy返答#{n}", convId ?? $"chappy-conv-{n}"));

    /// <summary>実ファイル(meetingsDir)とつながった ChatSession を作るファクトリを返す。</summary>
    private static Func<string?, IChatSession> CreateRealSessionFactory(string meetingsDir, string workDir, DateTime sessionStamp)
    {
        var sessionDir = MarkdownLogWriter.SessionDirFor(meetingsDir, sessionStamp);

        ChatSession OpenExisting(string folderPath)
        {
            var state = MeetingStore.LoadState(folderPath);
            var log = new MarkdownLogWriter(folderPath, state.StartedAt, reopen: true);
            return new ChatSession(
                new[] { CreateClaudeAgent(), CreateGeminiAgent(), CreateChappyAgent() },
                log,
                maxInjectChars: 4000,
                workDir: workDir,
                restoredState: state,
                listPastMeetings: () => MeetingStore.ListMeetings(meetingsDir),
                openPastMeeting: OpenExisting);
        }

        return initialSummary =>
        {
            var log = new MarkdownLogWriter(sessionDir, sessionStamp);
            return new ChatSession(
                new[] { CreateClaudeAgent(), CreateGeminiAgent(), CreateChappyAgent() },
                log,
                maxInjectChars: 4000,
                workDir: workDir,
                listPastMeetings: () => MeetingStore.ListMeetings(meetingsDir),
                openPastMeeting: OpenExisting,
                initialSummary: initialSummary);
        };
    }

    private static int FreePort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }

    [Fact]
    public async Task 結合_引き継ぎとスター移行とゴースト防止が一気通貫で成立する()
    {
        using var dir = new TempDir();
        var meetingsDir = Path.Combine(dir.Path, "meetings");
        var stamp = new DateTime(2026, 12, 26, 22, 0, 0);
        var sessionDir = MarkdownLogWriter.SessionDirFor(meetingsDir, stamp);
        var createSession = CreateRealSessionFactory(meetingsDir, dir.Path, stamp);

        var summaryAgent = new FakeAgent(Participants.ClaudeId, "Claude", (_, _, _) => new AgentReply("## 決定事項\n- 要約テキスト", "sum-1"));
        var summaryService = new MeetingSummaryService(_ => summaryAgent);

        var vm = new MainViewModel(
            () => createSession(null),
            summarySessionFactory: createSession,
            summaryService: summaryService,
            summarySettings: new SummarySettings(Enabled: true));
        vm.RenameRoom("統合テスト会議");

        // 権限を上げた状態で発言し、スターを付与する
        vm.Members.First(m => m.Participant.Id == Participants.ClaudeId).SelectedLevelId = PermissionLevelOption.PartialId;
        vm.Target = ChatTarget.Claude;
        vm.InputText = "最初の発言";
        await vm.SendAsync();

        var oldFolder = Path.GetDirectoryName(vm.LogPath)!;
        MeetingStore.SetStarred(oldFolder, true);
        Assert.True(MeetingStore.LoadState(oldFolder).IsStarred);

        // 要約引き継ぎを実行
        await vm.SummarizeAndNewMeetingAsync();

        var newFolder = Path.GetDirectoryName(vm.LogPath)!;
        var ghostDir = Path.Combine(sessionDir, MarkdownLogWriter.DefaultFolderName);

        // ゴースト「会議」フォルダが残っていないこと
        Assert.False(Directory.Exists(ghostDir));
        Assert.NotEqual(oldFolder, newFolder);
        Assert.NotEqual(MarkdownLogWriter.DefaultFolderName, Path.GetFileName(newFolder));
        Assert.True(File.Exists(Path.Combine(newFolder, MeetingStore.StateFileName)));
        Assert.True(File.Exists(Path.Combine(newFolder, MeetingStore.LogFileName)));

        // スターが新会議へ移り、旧会議から外れていること
        Assert.False(MeetingStore.LoadState(oldFolder).IsStarred);
        Assert.True(MeetingStore.LoadState(newFolder).IsStarred);

        // 過去一覧取得と表示フィルタの結果が意図通りであること
        var all = vm.ListPastMeetings();
        Assert.Equal(2, all.Count);
        Assert.DoesNotContain(all, m => Path.GetFileName(m.FolderPath) == MarkdownLogWriter.DefaultFolderName);

        var (visible, hiddenCount) = PastMeetingsWindow.FilterForDisplay(all, hideScheduled: true, showAll: false);
        Assert.Single(visible);
        Assert.Equal(1, hiddenCount);
        Assert.Equal(newFolder, visible[0].FolderPath);
        Assert.True(visible[0].IsStarred);
        Assert.Equal("（引き継ぎ済み・未発言）", visible[0].Title);

        // 引き継ぎ後に1回発言してもスターと会議名が維持されること
        vm.Target = ChatTarget.Claude;
        vm.InputText = "引き継ぎ後の発言";
        await vm.SendAsync();
        Assert.True(MeetingStore.LoadState(newFolder).IsStarred);
        Assert.Equal(Path.GetFileName(newFolder), MarkdownLogWriter.ReadTitle(Path.Combine(newFolder, MeetingStore.LogFileName)));
    }

    [Fact]
    public async Task 結合_リネームと権限モデルスター変更後に再起動相当の復元で保持される()
    {
        using var dir = new TempDir();
        var meetingsDir = Path.Combine(dir.Path, "meetings");
        var stamp = new DateTime(2026, 12, 26, 22, 10, 0);
        var createSession = CreateRealSessionFactory(meetingsDir, dir.Path, stamp);

        // 1つ目のインスタンス(終了前)
        var vm1 = new MainViewModel(() => createSession(null));
        vm1.RenameRoom("変更前の部屋");

        var claude1 = vm1.Members.First(m => m.Participant.Id == Participants.ClaudeId);
        claude1.SelectedLevelId = PermissionLevelOption.FullId;
        claude1.SelectedModelId = "claude-opus-test";

        vm1.Target = ChatTarget.Claude;
        vm1.InputText = "再起動前のメッセージ";
        await vm1.SendAsync();

        var initialFolder = Path.GetDirectoryName(vm1.LogPath)!;
        MeetingStore.SetStarred(initialFolder, true);

        // 発言後にリネーム(フォルダ付け替え＋log.md見出し更新)
        vm1.RenameRoom("リネーム後の部屋");
        var renamedFolder = Path.GetDirectoryName(vm1.LogPath)!;
        Assert.Equal("リネーム後の部屋", Path.GetFileName(renamedFolder));
        Assert.False(Directory.Exists(initialFolder));
        Assert.True(MeetingStore.LoadState(renamedFolder).IsStarred);

        // 2つ目のインスタンス(再起動相当)で過去会議を開く
        var vm2 = new MainViewModel(() => createSession(null));
        Assert.True(vm2.OpenPastMeeting(renamedFolder));

        Assert.Equal("リネーム後の部屋", vm2.RoomTitle);
        var claude2 = vm2.Members.First(m => m.Participant.Id == Participants.ClaudeId);
        Assert.Equal(PermissionLevelOption.FullId, claude2.SelectedLevelId);
        Assert.Equal("claude-opus-test", claude2.SelectedModelId);
        Assert.True(MeetingStore.LoadState(renamedFolder).IsStarred);
        Assert.Contains(vm2.Messages, m => m.Text == "再起動前のメッセージ");

        // 復元後に続けて発言してもスター・タイトルが崩れないこと
        vm2.Target = ChatTarget.Claude;
        vm2.InputText = "再起動後のメッセージ";
        await vm2.SendAsync();

        Assert.True(MeetingStore.LoadState(renamedFolder).IsStarred);
        Assert.Equal("リネーム後の部屋", MarkdownLogWriter.ReadTitle(Path.Combine(renamedFolder, MeetingStore.LogFileName)));
    }

    [Fact]
    public async Task 結合_スマホリモートHTTP経由で状態取得と部屋切替とファイル送信がPC側へ反映される()
    {
        using var dir = new TempDir();
        var meetingsDir = Path.Combine(dir.Path, "meetings");
        var stamp = new DateTime(2026, 12, 26, 22, 20, 0);
        var createSession = CreateRealSessionFactory(meetingsDir, dir.Path, stamp);

        Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() =>
        {
            dispatcher = Dispatcher.CurrentDispatcher;
            ready.Set();
            Dispatcher.Run();
        }) { IsBackground = true };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        ready.Wait();

        try
        {
            var rooms = await dispatcher!.InvokeAsync(() =>
                new MeetingRooms(() => new MainViewModel(() => createSession(null)), maxRooms: 3)).Task;
            await dispatcher.InvokeAsync(() =>
            {
                rooms.Items[0].RenameRoom("部屋A");
                rooms.AddRoom();
                rooms.Items[1].RenameRoom("部屋B");
                rooms.Select(rooms.Items[0]);
            }).Task;

            var host = new RemoteHost(rooms, dispatcher);
            var settings = new RemoteSettings(
                Enabled: true,
                Port: FreePort(),
                FailDelayMs: 0,
                AllowRoomSwitch: true,
                AllowFileUpload: true,
                MaxUploadBytes: 1024);
            var server = new RemoteServer(settings, "integration-token", IPAddress.Loopback, host);
            await server.StartAsync();
            await using var _ = server;
            using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };

            // 1. 状態取得
            var stateReq = new HttpRequestMessage(HttpMethod.Get, "/api/state");
            stateReq.Headers.Add("X-Token", "integration-token");
            var stateRes = await client.SendAsync(stateReq);
            Assert.Equal(HttpStatusCode.OK, stateRes.StatusCode);
            using (var doc = JsonDocument.Parse(await stateRes.Content.ReadAsStringAsync()))
            {
                Assert.Equal("部屋A", doc.RootElement.GetProperty("room").GetString());
                Assert.Equal(2, doc.RootElement.GetProperty("rooms").GetArrayLength());
            }

            // 2. 部屋切替(部屋A -> 部屋B)
            var roomReq = new HttpRequestMessage(HttpMethod.Post, "/api/room") { Content = JsonContent.Create(new { index = 1 }) };
            roomReq.Headers.Add("X-Token", "integration-token");
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(roomReq)).StatusCode);
            Assert.Equal("部屋B", await dispatcher.InvokeAsync(() => rooms.Current.RoomTitle).Task);

            // 3. ファイル付き送信(部屋BのMainViewModelと実ファイルに反映)
            using var form = new MultipartFormDataContent();
            form.Add(new StringContent("スマホからファイル送信"), "text");
            form.Add(new ByteArrayContent(new byte[] { 0x41, 0x42, 0x43, 0x44 }), "files", "memo.txt");
            var uploadReq = new HttpRequestMessage(HttpMethod.Post, "/api/upload") { Content = form };
            uploadReq.Headers.Add("X-Token", "integration-token");
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(uploadReq)).StatusCode);

            // 非同期の送信完了(log.md / meeting.json 保存)を待つ
            var deadline = DateTime.UtcNow.AddSeconds(5);
            string logPath = "";
            string statePath = "";
            while (DateTime.UtcNow < deadline)
            {
                (logPath, statePath) = await dispatcher.InvokeAsync(() =>
                {
                    var lp = rooms.Current.LogPath;
                    return (lp, Path.Combine(Path.GetDirectoryName(lp)!, MeetingStore.StateFileName));
                }).Task;
                if (File.Exists(logPath) && File.Exists(statePath)
                    && File.ReadAllText(logPath).Contains("スマホからファイル送信"))
                    break;
                await Task.Delay(50);
            }

            Assert.True(File.Exists(logPath));
            Assert.True(File.Exists(statePath));
            Assert.Contains("スマホからファイル送信", File.ReadAllText(logPath));
            Assert.Contains("memo.txt", File.ReadAllText(logPath));

            var saved = MeetingStore.LoadState(Path.GetDirectoryName(logPath)!);
            Assert.Contains(saved.Entries, e => e.Text.Contains("スマホからファイル送信"));

            var pcMessages = await dispatcher.InvokeAsync(() =>
                rooms.Items[1].Messages.Select(m => m.Text).ToList()).Task;
            Assert.Contains(pcMessages, t => t.Contains("スマホからファイル送信"));
        }
        finally
        {
            dispatcher!.InvokeShutdown();
        }
    }
}
