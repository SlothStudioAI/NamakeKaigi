using System.IO;
using NamakeKaigi.Models;
using NamakeKaigi.Services;
using NamakeKaigi.ViewModels;

namespace NamakeKaigi.Tests;

/// <summary>会議室(タブ)の一覧の試験。画面なしで、部屋の追加・切り替え・閉じる・共有の設定の同期を確かめる。</summary>
public class MeetingRoomsTests
{
    private static (MeetingRooms Rooms, List<FakeSession> Sessions) Create(int maxRooms)
    {
        var sessions = new List<FakeSession>();
        var rooms = new MeetingRooms(() =>
        {
            var session = new FakeSession();
            sessions.Add(session);
            return new MainViewModel(() => session);
        }, maxRooms);
        return (rooms, sessions);
    }

    [Fact]
    public void 起動時は1部屋だけで_その部屋が画面に映る()
    {
        var (rooms, _) = Create(3);

        Assert.Single(rooms.Items);
        Assert.Same(rooms.Items[0], rooms.Current);
        Assert.Equal("会議室1", rooms.Current.RoomTitle);
        Assert.True(rooms.Current.IsCurrentRoom);
        Assert.False(rooms.CanCloseRoom);
    }

    [Fact]
    public void 部屋を増やすと_新しい部屋へ移り_上限で止まる()
    {
        var (rooms, sessions) = Create(2);
        var moved = new List<MainViewModel>();
        rooms.CurrentChanged += moved.Add;

        rooms.AddRoom();
        rooms.AddRoom(); // 上限なので増えない

        Assert.Equal(2, rooms.Items.Count);
        Assert.Equal(2, sessions.Count);
        Assert.Equal("会議室2", rooms.Current.RoomTitle);
        Assert.Single(moved);
        Assert.False(rooms.CanAddRoom);
        Assert.False(rooms.AddRoomCommand.CanExecute(null));
        Assert.False(rooms.Items[0].IsCurrentRoom);
        Assert.True(rooms.Items[1].IsCurrentRoom);
    }

    [Fact]
    public void 上限が0以下でも_1部屋は使える()
    {
        var (rooms, _) = Create(0);

        Assert.Single(rooms.Items);
        Assert.False(rooms.CanAddRoom);
    }

    [Fact]
    public void 部屋ごとに別の会議で_入力欄と発言が混ざらない()
    {
        var (rooms, _) = Create(3);
        var first = rooms.Current;
        first.InputText = "開発の話";

        rooms.AddRoom();
        rooms.Current.InputText = "動画の話";

        Assert.Equal("開発の話", first.InputText);
        Assert.Equal("動画の話", rooms.Current.InputText);
        Assert.NotSame(first, rooms.Current);
    }

    [Fact]
    public void タブの命令で部屋を切り替えられ_元の部屋の状態は残る()
    {
        var (rooms, _) = Create(3);
        var first = rooms.Current;
        first.InputText = "書きかけ";
        rooms.AddRoom();

        first.SelectRoomCommand.Execute(null);

        Assert.Same(first, rooms.Current);
        Assert.Equal("書きかけ", first.InputText);
        Assert.True(first.IsCurrentRoom);
    }

    [Fact]
    public void 部屋を閉じると_後片付けをして_隣の部屋へ移る_最後の1部屋は閉じない()
    {
        var (rooms, sessions) = Create(3);
        rooms.AddRoom();
        var second = rooms.Current;

        second.CloseRoomCommand.Execute(null);

        Assert.Single(rooms.Items);
        Assert.Same(rooms.Items[0], rooms.Current);
        Assert.Equal(1, sessions[1].ShutdownCount);

        rooms.Current.CloseRoomCommand.Execute(null); // 最後の1部屋
        Assert.Single(rooms.Items);
        Assert.Equal(0, sessions[0].ShutdownCount);
    }

    [Fact]
    public void 閉じたあとに部屋を増やすと_空いた番号の名前になる()
    {
        var (rooms, _) = Create(3);
        rooms.AddRoom();
        rooms.AddRoom();
        rooms.Close(rooms.Items[1]); // 会議室2を閉じる

        rooms.AddRoom();

        Assert.Equal(new[] { "会議室1", "会議室3", "会議室2" }, rooms.Items.Select(r => r.RoomTitle));
    }

    [Fact]
    public void 配色テーマは_ある部屋で変えると_ほかの部屋にも合う()
    {
        var (rooms, _) = Create(3);
        rooms.AddRoom();
        var first = rooms.Items[0];
        var second = rooms.Items[1];
        var other = ThemeCatalog.All.First(t => t.Id != first.SelectedThemeId).Id;

        second.SelectedThemeId = other;

        Assert.Equal(other, first.SelectedThemeId);
    }

    [Fact]
    public void 表示名の設定は_ある部屋で変えると_ほかの部屋にも合う()
    {
        var (rooms, sessions) = Create(3);
        rooms.AddRoom();
        var appearance = AppearanceSettings.Default with { IsBusinessMode = true };

        rooms.Items[1].UpdateAppearance(appearance);

        Assert.True(rooms.Items[0].IsBusinessMode);
        Assert.True(sessions[0].Appearance.IsBusinessMode);
    }

    [Fact]
    public void 単独で作った画面の状態は_部屋の一覧がなくても使える()
    {
        var vm = new MainViewModel(() => new FakeSession());

        Assert.Null(vm.Rooms);
        Assert.True(vm.IsCurrentRoom);
        Assert.False(vm.CloseRoomCommand.CanExecute(null));
    }

    [Fact]
    public void 同じ名前の会議を同じ起動で作っても_会議フォルダは別になる()
    {
        using var dir = new TempDir();
        var now = new DateTime(2026, 10, 30, 12, 0, 0);
        var session = MarkdownLogWriter.SessionDirFor(dir.Path, now);

        // どちらも、まだ発言がない(フォルダは作られていない)
        var a = new MarkdownLogWriter(session, now, "会議室1");
        var b = new MarkdownLogWriter(session, now, "会議室1");
        Assert.False(Directory.Exists(session));

        // 最初の発言で、それぞれのフォルダができる(あとの方は番号つき)
        var entry = new ChatEntry(Participants.UserId, "こんにちは", now);
        a.Append(entry);
        b.Append(entry);
        Assert.NotEqual(a.Path, b.Path);
        Assert.True(File.Exists(a.Path));
        Assert.True(File.Exists(b.Path));
        Assert.EndsWith(Path.Combine("会議室1 (2)", "log.md"), b.Path);
    }

    [Fact]
    public void Moveでタブの並び順を入れ替えても_現在の選択状態は維持される()
    {
        var (rooms, _) = Create(3);
        rooms.AddRoom();
        rooms.AddRoom();
        var current = rooms.Current; // 会議室3

        rooms.Move(rooms.Items[2], rooms.Items[0]);

        Assert.Equal(new[] { "会議室3", "会議室1", "会議室2" }, rooms.Items.Select(r => r.RoomTitle));
        Assert.Same(current, rooms.Current);
        Assert.True(rooms.Items[0].IsCurrentRoom);
    }

    [Fact]
    public async Task 裏のタブでAIが返答を終えると未読バッジが点き_開くと消える()
    {
        var (rooms, sessions) = Create(2);
        var room1 = rooms.Items[0];
        rooms.AddRoom(); // room2 が現在タブになる
        var room2 = rooms.Items[1];

        room1.TargetClaude = true;
        room1.InputText = "裏で進めて";
        var sending = room1.SendAsync();
        Assert.True(room1.IsBusy);
        Assert.False(room1.HasUnreadBadge); // 考え中は●を優先

        sessions[0].Finish(new ChatProgress(Participants.ClaudeId, ChatProgressKind.Done, "完了しました"));
        await sending;

        Assert.False(room1.IsBusy);
        Assert.True(room1.HasUnreadReply);
        Assert.True(room1.HasUnreadBadge);
        Assert.False(room2.HasUnreadBadge);

        rooms.Select(room1); // 開くと消える
        Assert.False(room1.HasUnreadReply);
        Assert.False(room1.HasUnreadBadge);
    }

    [Fact]
    public void 手動と自動実行の部屋上限は別枠で数えられ_互いに邪魔しない()
    {
        var sessions = new List<FakeSession>();
        var rooms = new MeetingRooms(() =>
        {
            var s = new FakeSession();
            sessions.Add(s);
            return new MainViewModel(() => s);
        }, maxRooms: 2, maxScheduledRooms: 2);

        // 手動1部屋の状態で自動実行を2つ開いても、手動の追加枠は残る
        Assert.NotNull(rooms.OpenScheduledRoom("自動1"));
        Assert.NotNull(rooms.OpenScheduledRoom("自動2"));
        Assert.True(rooms.CanAddRoom);

        rooms.AddRoom();
        Assert.False(rooms.CanAddRoom); // 手動が2部屋になったので上限

        // 手動が上限でも、自動実行は古い自動実行部屋を閉じて新しく開ける
        var s3 = rooms.OpenScheduledRoom("自動3");
        Assert.NotNull(s3);
        Assert.DoesNotContain(rooms.Items, r => r.RoomTitle == "自動1");
        Assert.Contains(rooms.Items, r => r.RoomTitle == "自動2");
        Assert.Contains(rooms.Items, r => r.RoomTitle == "自動3");
        Assert.Equal(2, rooms.Items.Count(r => !r.IsScheduledRoom));
    }

    [Fact]
    public void 自動実行の部屋はTabItemsに出ず_手動の部屋だけがタブに並ぶ()
    {
        var (rooms, _) = Create(3);
        rooms.OpenScheduledRoom("自動1");

        Assert.Equal(2, rooms.Items.Count);
        Assert.Single(rooms.TabItems);
        Assert.Equal("会議室1", rooms.TabItems[0].RoomTitle);
        Assert.False(rooms.CanCloseRoom); // 手動は1部屋だけなので閉じられない

        rooms.AddRoom();
        Assert.Equal(2, rooms.TabItems.Count);
        Assert.True(rooms.CanCloseRoom);

        // 自動実行部屋が間に挟まっていても、手動タブを閉じたら次の手動タブへ移る(裏部屋へ移らない)
        rooms.OpenScheduledRoom("自動2");
        rooms.Close(rooms.TabItems[1]);
        Assert.Single(rooms.TabItems);
        Assert.False(rooms.Current.IsScheduledRoom);
        Assert.Equal("会議室1", rooms.Current.RoomTitle);
    }

    [Fact]
    public async Task PrepareRoomForPastMeeting_未使用なら今の部屋を使い_会話済みなら新規タブを追加する()
    {
        var (rooms, sessions) = Create(2);
        var first = rooms.Current;

        // 1. 未使用(発言ゼロ)のときは今の部屋をそのまま使う
        var (target1, alreadyOpen1, blocked1, added1) = rooms.PrepareRoomForPastMeeting(@"C:\meetings\m1");
        Assert.Same(first, target1);
        Assert.False(alreadyOpen1);
        Assert.False(blocked1);
        Assert.False(added1);
        Assert.Single(rooms.TabItems);

        // 2. 発言して会話済みになったら、新しいタブを追加して返す
        sessions[0].Script = _ => new[] { new ChatProgress(Participants.ClaudeId, ChatProgressKind.Done, "ok") };
        first.InputText = "こんにちは";
        await first.SendAsync();

        var (target2, alreadyOpen2, blocked2, added2) = rooms.PrepareRoomForPastMeeting(@"C:\meetings\m2");
        Assert.NotSame(first, target2);
        Assert.False(alreadyOpen2);
        Assert.False(blocked2);
        Assert.True(added2);
        Assert.Equal(2, rooms.TabItems.Count);
        Assert.Same(target2, rooms.Current);

        // 3. 上限(2)に達していて2部屋目も会話済みのときは BlockedByLimit = true
        sessions[1].Script = _ => new[] { new ChatProgress(Participants.ClaudeId, ChatProgressKind.Done, "ok") };
        target2!.InputText = "こんにちは2";
        await target2.SendAsync();

        var (target3, _, blocked3, added3) = rooms.PrepareRoomForPastMeeting(@"C:\meetings\m3");
        Assert.Null(target3);
        Assert.True(blocked3);
        Assert.False(added3);
    }

    [Fact]
    public void PrepareRoomForPastMeeting_すでに開いている会議ならそのタブへ切り替える()
    {
        var dir1 = Path.Combine(Path.GetTempPath(), "namake_open_1");
        var dir2 = Path.Combine(Path.GetTempPath(), "namake_open_2");
        var idx = 0;
        var rooms = new MeetingRooms(() =>
        {
            idx++;
            var logPath = idx == 1 ? Path.Combine(dir1, "log.md") : Path.Combine(dir2, "log.md");
            return new MainViewModel(() => new FakeSession { LogPath = logPath });
        }, 3);

        rooms.AddRoom(); // 2部屋目を選択中
        Assert.Same(rooms.TabItems[1], rooms.Current);

        var (target, alreadyOpen, blocked, added) = rooms.PrepareRoomForPastMeeting(dir1);
        Assert.True(alreadyOpen);
        Assert.False(blocked);
        Assert.False(added);
        Assert.Same(rooms.TabItems[0], target);
        Assert.Same(rooms.TabItems[0], rooms.Current);
    }

    [Fact]
    public void OpenRoomsStore_タブ状態を保存して復元できる()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "namake_open_rooms_" + Guid.NewGuid().ToString("N"));
        var dir1 = Path.Combine(tempRoot, "m1");
        var dir2 = Path.Combine(tempRoot, "m2");
        var missingDir = Path.Combine(tempRoot, "missing");
        Directory.CreateDirectory(dir1);
        Directory.CreateDirectory(dir2);
        MeetingStore.SaveState(Path.Combine(dir1, MeetingStore.StateFileName), new MeetingState
        {
            Entries = new List<ChatEntry> { new(Participants.UserId, "1つ目", DateTime.Now) },
        });
        MeetingStore.SaveState(Path.Combine(dir2, MeetingStore.StateFileName), new MeetingState
        {
            Entries = new List<ChatEntry> { new(Participants.UserId, "2つ目", DateTime.Now) },
        });

        try
        {
            var storePath = Path.Combine(tempRoot, "open_rooms.json");
            // missingDir(インデックス1) が間に挟まっていても、SelectedIndex: 2(dir2) が正しく選ばれ、missingDir はスキップ一覧に返る
            OpenRoomsStore.Save(storePath, new OpenRoomsState(new[] { dir1, missingDir, dir2 }, SelectedIndex: 2));
            var loaded = OpenRoomsStore.Load(storePath);

            var rooms = new MeetingRooms(() => new MainViewModel(() => new FakeSession
            {
                OnOpenPastMeeting = f => new FakeSession
                {
                    LogPath = Path.Combine(f, "log.md"),
                    RestoredEntries = MeetingStore.LoadState(f).Entries,
                },
            }), 5);

            var skipped = OpenRoomsStore.Restore(rooms, loaded);

            Assert.Equal(new[] { missingDir }, skipped);
            Assert.Equal(2, rooms.TabItems.Count);
            Assert.Equal(Path.Combine(dir1, "log.md"), rooms.TabItems[0].LogPath);
            Assert.Equal(Path.Combine(dir2, "log.md"), rooms.TabItems[1].LogPath);
            Assert.Same(rooms.TabItems[1], rooms.Current);

            var captured = OpenRoomsStore.Capture(rooms);
            Assert.Equal(new[] { dir1, dir2 }, captured.FolderPaths);
            Assert.Equal(1, captured.SelectedIndex);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public void OpenRoomsStore_要約引き継ぎ直後の未発言タブも保存と復元ができる()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "namake_handover_tab_" + Guid.NewGuid().ToString("N"));
        var dirHandover = Path.Combine(tempRoot, "handover");
        Directory.CreateDirectory(dirHandover);
        MeetingStore.SaveState(Path.Combine(dirHandover, MeetingStore.StateFileName), new MeetingState
        {
            InitialSummary = "引き継いだ要約本文",
            Entries = new List<ChatEntry>(),
        });

        try
        {
            var rooms = new MeetingRooms(() => new MainViewModel(() => new FakeSession
            {
                OnOpenPastMeeting = f => new FakeSession
                {
                    LogPath = Path.Combine(f, "log.md"),
                    RestoredEntries = MeetingStore.LoadState(f).Entries,
                    InitialSummary = MeetingStore.LoadState(f).InitialSummary,
                },
            }), 3);

            Assert.True(rooms.Current.OpenPastMeeting(dirHandover));
            Assert.False(rooms.Current.HasConversationStarted);
            Assert.True(rooms.Current.HasHandoverPreview);
            Assert.Contains(rooms.Current.Messages, m => m.IsHandoverPreview && m.Text.Contains("引き継いだ要約本文"));

            var captured = OpenRoomsStore.Capture(rooms);
            Assert.Equal(new[] { dirHandover }, captured.FolderPaths);
        }
        finally
        {
            if (Directory.Exists(tempRoot)) Directory.Delete(tempRoot, recursive: true);
        }
    }
}
