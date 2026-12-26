using System.Net;
using System.Net.Http;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Windows.Threading;
using NamakeKaigi.Models;
using NamakeKaigi.Services;
using NamakeKaigi.ViewModels;
using NamakeKaigi.Services.Remote;

namespace NamakeKaigi.Tests;

/// <summary>リモート(スマホ用Webページ)の試験: 合言葉・待ち受けアドレス・サーバーの入口。</summary>
public class RemoteTests
{
    /// <summary>会議の代わりの偽物。送られた発言を覚える。</summary>
    private sealed class FakeHost : IRemoteHost
    {
        public List<string> Sent { get; } = new();
        public List<(string Text, IReadOnlyList<string> Files)> SentWithFiles { get; } = new();
        public int? SwitchedRoomIndex { get; private set; }
        public bool Accept { get; set; } = true;

        public Task<RemoteSnapshot> GetSnapshotAsync(int maxMessages) =>
            Task.FromResult(new RemoteSnapshot(
                "会議室1",
                false,
                new[] { new RemoteMessage(0, "user", "あなた", "10:00", "こんにちは", true, false, false, "") },
                new[]
                {
                    new RemoteRoomInfo(0, "会議室1", true, false),
                    new RemoteRoomInfo(1, "会議室2", false, false),
                }));

        public Task<bool> SendAsync(string text)
        {
            if (Accept) Sent.Add(text);
            return Task.FromResult(Accept);
        }

        public Task<bool> SwitchRoomAsync(int index)
        {
            if (index is < 0 or > 1) return Task.FromResult(false);
            SwitchedRoomIndex = index;
            return Task.FromResult(true);
        }

        public Task<bool> SendWithFilesAsync(string text, IReadOnlyList<string> filePaths)
        {
            if (Accept) SentWithFiles.Add((text, filePaths));
            return Task.FromResult(Accept);
        }
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var port = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return port;
    }

    private static async Task<(RemoteServer Server, HttpClient Client, FakeHost Host)> StartAsync(string token = "secret-token")
    {
        var host = new FakeHost();
        var settings = new RemoteSettings(Enabled: true, Port: FreePort(), FailDelayMs: 0, MaxTextChars: 20);
        var server = new RemoteServer(settings, token, IPAddress.Loopback, host);
        await server.StartAsync();
        return (server, new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") }, host);
    }

    [Fact]
    public void 合言葉は一致したときだけ通る()
    {
        Assert.True(RemoteAccess.TokenMatches("abc", "abc"));
        Assert.False(RemoteAccess.TokenMatches("abc", "abd"));
        Assert.False(RemoteAccess.TokenMatches("abc", null));
        Assert.False(RemoteAccess.TokenMatches("", ""));
    }

    [Fact]
    public void 新しい合言葉は毎回違い32文字()
    {
        var a = RemoteAccess.NewToken();
        Assert.Equal(32, a.Length);
        Assert.NotEqual(a, RemoteAccess.NewToken());
    }

    [Theory]
    [InlineData("100.64.0.1", true)]
    [InlineData("100.127.255.254", true)]
    [InlineData("100.128.0.1", false)]
    [InlineData("192.168.0.5", false)]
    public void Tailscaleのアドレスを見分ける(string ip, bool expected) =>
        Assert.Equal(expected, RemoteAccess.IsTailscale(IPAddress.Parse(ip)));

    [Fact]
    public void アドレスは設定優先_次にTailscale_なければ自分のPC内だけ()
    {
        var local = new[] { IPAddress.Parse("192.168.0.5"), IPAddress.Parse("100.90.1.2") };
        Assert.Equal(IPAddress.Parse("100.90.1.2"), RemoteAccess.PickBindAddress(null, local).Address);
        Assert.Equal(IPAddress.Parse("10.0.0.9"), RemoteAccess.PickBindAddress("10.0.0.9", local).Address);
        var none = RemoteAccess.PickBindAddress("", new[] { IPAddress.Parse("192.168.0.5") });
        Assert.Equal(IPAddress.Loopback, none.Address);
        Assert.True(none.LoopbackOnly);
    }

    [Fact]
    public async Task 合言葉がないとページも状態も送信も401()
    {
        var (server, client, host) = await StartAsync();
        await using var _ = server;
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/?t=wrong")).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/state")).StatusCode);
        var post = await client.PostAsJsonAsync("/api/send", new { text = "こんにちは" });
        Assert.Equal(HttpStatusCode.Unauthorized, post.StatusCode);
        Assert.Empty(host.Sent);
    }

    [Fact]
    public async Task 合言葉があればページと状態が返る()
    {
        var (server, client, _) = await StartAsync();
        await using var _ = server;
        var page = await client.GetAsync("/?t=secret-token");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();
        Assert.Contains("ナマケ会議", html);
        Assert.DoesNotContain("__POLL_MS__", html);

        var req = new HttpRequestMessage(HttpMethod.Get, "/api/state");
        req.Headers.Add("X-Token", "secret-token");
        var state = await client.SendAsync(req);
        Assert.Equal(HttpStatusCode.OK, state.StatusCode);
        using var doc = System.Text.Json.JsonDocument.Parse(await state.Content.ReadAsStringAsync());
        Assert.Equal("会議室1", doc.RootElement.GetProperty("room").GetString());
        Assert.Equal("こんにちは", doc.RootElement.GetProperty("messages")[0].GetProperty("text").GetString());
    }

    [Fact]
    public async Task 発言は届き_空や長すぎる発言は断る()
    {
        var (server, client, host) = await StartAsync();
        await using var _ = server;

        async Task<HttpStatusCode> Post(string text)
        {
            var req = new HttpRequestMessage(HttpMethod.Post, "/api/send") { Content = JsonContent.Create(new { text }) };
            req.Headers.Add("X-Token", "secret-token");
            return (await client.SendAsync(req)).StatusCode;
        }

        Assert.Equal(HttpStatusCode.OK, await Post("  よろしく  "));
        Assert.Equal(new[] { "よろしく" }, host.Sent);
        Assert.Equal(HttpStatusCode.BadRequest, await Post("   "));
        Assert.Equal(HttpStatusCode.BadRequest, await Post(new string('あ', 21)));
        host.Accept = false;
        Assert.Equal(HttpStatusCode.Conflict, await Post("送れない"));
    }

    [Fact]
    public void 合言葉が空ならサーバーを作れない() =>
        Assert.Throws<ArgumentException>(() =>
            new RemoteServer(new RemoteSettings(), "", IPAddress.Loopback, new FakeHost()));

    [Fact]
    public async Task スマホからの発言は会議に載り_PCの入力欄の下書きは残る()
    {
        Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() => { dispatcher = Dispatcher.CurrentDispatcher; ready.Set(); Dispatcher.Run(); }) { IsBackground = true };
        thread.Start();
        ready.Wait();
        try
        {
            var rooms = await dispatcher!.InvokeAsync(() => new MeetingRooms(() => new MainViewModel(() => new FakeSession()), 3)).Task;
            await dispatcher.InvokeAsync(() => rooms.Current.InputText = "書きかけ").Task;
            var host = new RemoteHost(rooms, dispatcher);

            Assert.True(await host.SendAsync("スマホから"));
            var snapshot = await host.GetSnapshotAsync(10);

            Assert.Equal("会議室1", snapshot.Room);
            Assert.Contains(snapshot.Messages, m => m.IsUser && m.Text == "スマホから");
            Assert.Equal("書きかけ", await dispatcher.InvokeAsync(() => rooms.Current.InputText).Task);
        }
        finally
        {
            dispatcher!.InvokeShutdown();
        }
    }

    [Fact]
    public void URLを_QRコードのPNG画像にできる()
    {
        var png = RemoteQr.ToPng("http://100.64.0.1:8765/?t=abc");
        Assert.True(png.Length > 100);
        Assert.Equal(new byte[] { 0x89, 0x50, 0x4E, 0x47 }, png[..4]); // PNGの印
    }

    [Fact]
    public async Task 既定は無効なので部屋切替もファイル送信も403で拒否される()
    {
        var (server, client, _) = await StartAsync();
        await using var _ = server;

        var stateReq = new HttpRequestMessage(HttpMethod.Get, "/api/state");
        stateReq.Headers.Add("X-Token", "secret-token");
        var stateRes = await client.SendAsync(stateReq);
        using var doc = System.Text.Json.JsonDocument.Parse(await stateRes.Content.ReadAsStringAsync());
        Assert.False(doc.RootElement.GetProperty("allowRoomSwitch").GetBoolean());
        Assert.False(doc.RootElement.GetProperty("allowFileUpload").GetBoolean());

        var roomReq = new HttpRequestMessage(HttpMethod.Post, "/api/room") { Content = JsonContent.Create(new { index = 1 }) };
        roomReq.Headers.Add("X-Token", "secret-token");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(roomReq)).StatusCode);

        using var form = new MultipartFormDataContent();
        form.Add(new StringContent("添付テスト"), "text");
        var uploadReq = new HttpRequestMessage(HttpMethod.Post, "/api/upload") { Content = form };
        uploadReq.Headers.Add("X-Token", "secret-token");
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync(uploadReq)).StatusCode);
    }

    [Fact]
    public async Task 有効化時は会議室切替とファイル送信ができ_サイズ超過は400になる()
    {
        var host = new FakeHost();
        var settings = new RemoteSettings(
            Enabled: true,
            Port: FreePort(),
            FailDelayMs: 0,
            AllowRoomSwitch: true,
            AllowFileUpload: true,
            MaxUploadBytes: 16);
        var server = new RemoteServer(settings, "secret-token", IPAddress.Loopback, host);
        await server.StartAsync();
        await using var _ = server;
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };

        // 部屋切り替え
        var roomReq = new HttpRequestMessage(HttpMethod.Post, "/api/room") { Content = JsonContent.Create(new { index = 1 }) };
        roomReq.Headers.Add("X-Token", "secret-token");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(roomReq)).StatusCode);
        Assert.Equal(1, host.SwitchedRoomIndex);

        // ファイル送信（16バイト以内）
        using var okForm = new MultipartFormDataContent();
        okForm.Add(new StringContent("画像です"), "text");
        okForm.Add(new ByteArrayContent(new byte[] { 1, 2, 3, 4 }), "files", "../evil/test.bin");
        var okReq = new HttpRequestMessage(HttpMethod.Post, "/api/upload") { Content = okForm };
        okReq.Headers.Add("X-Token", "secret-token");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(okReq)).StatusCode);
        Assert.Single(host.SentWithFiles);
        Assert.Equal("画像です", host.SentWithFiles[0].Text);
        Assert.Equal("test.bin", System.IO.Path.GetFileName(host.SentWithFiles[0].Files[0]));

        // サイズ上限超過（17バイト）
        using var ngForm = new MultipartFormDataContent();
        ngForm.Add(new ByteArrayContent(new byte[17]), "files", "big.bin");
        var ngReq = new HttpRequestMessage(HttpMethod.Post, "/api/upload") { Content = ngForm };
        ngReq.Headers.Add("X-Token", "secret-token");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(ngReq)).StatusCode);
    }

    [Fact]
    public async Task 同名ファイル衝突と危険ファイル名と途中失敗時の一時フォルダ掃除が正しく動く()
    {
        var host = new FakeHost();
        var settings = new RemoteSettings(
            Enabled: true,
            Port: FreePort(),
            FailDelayMs: 0,
            AllowFileUpload: true,
            MaxUploadBytes: 32,
            MaxUploadFiles: 5);
        var server = new RemoteServer(settings, "secret-token", IPAddress.Loopback, host);
        await server.StartAsync();
        await using var _ = server;
        using var client = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{server.Port}") };

        // 1. 同名ファイル2件 + ".." / "CON.txt" を送信しても上書きや脱出が起きない
        using var dupForm = new MultipartFormDataContent();
        dupForm.Add(new ByteArrayContent(new byte[] { 1, 2 }), "files", "photo.png");
        dupForm.Add(new ByteArrayContent(new byte[] { 3, 4 }), "files", "../dir/photo.png");
        dupForm.Add(new ByteArrayContent(new byte[] { 5, 6 }), "files", "..");
        dupForm.Add(new ByteArrayContent(new byte[] { 7, 8 }), "files", "CON.txt");
        var dupReq = new HttpRequestMessage(HttpMethod.Post, "/api/upload") { Content = dupForm };
        dupReq.Headers.Add("X-Token", "secret-token");
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(dupReq)).StatusCode);

        var files = host.SentWithFiles[0].Files;
        Assert.Equal(4, files.Count);
        Assert.Equal(4, files.Select(System.IO.Path.GetFileName).Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Contains(files, f => System.IO.Path.GetFileName(f) == "photo.png");
        Assert.Contains(files, f => System.IO.Path.GetFileName(f) == "photo_1.png");
        Assert.Contains(files, f => System.IO.Path.GetFileName(f) == "_CON.txt");
        Assert.All(files, f => Assert.True(System.IO.File.Exists(f)));
        var dir = System.IO.Path.GetDirectoryName(files[0])!;
        System.IO.Directory.Delete(dir, recursive: true);

        // 2. 2個目がサイズ超過で途中失敗した場合、一時フォルダは掃除されて残らない
        var tempRoot = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "NamakeKaigiRemoteUpload");
        var beforeDirs = System.IO.Directory.Exists(tempRoot)
            ? System.IO.Directory.GetDirectories(tempRoot).ToHashSet()
            : new HashSet<string>();

        using var failForm = new MultipartFormDataContent();
        failForm.Add(new ByteArrayContent(new byte[] { 1, 2 }), "files", "ok.txt");
        failForm.Add(new ByteArrayContent(new byte[33]), "files", "too_big.txt");
        var failReq = new HttpRequestMessage(HttpMethod.Post, "/api/upload") { Content = failForm };
        failReq.Headers.Add("X-Token", "secret-token");
        Assert.Equal(HttpStatusCode.BadRequest, (await client.SendAsync(failReq)).StatusCode);

        var afterDirs = System.IO.Directory.Exists(tempRoot)
            ? System.IO.Directory.GetDirectories(tempRoot).ToHashSet()
            : new HashSet<string>();
        Assert.Equal(beforeDirs, afterDirs);

        // 3. リクエスト全体の上限 (MaxUploadBytes * MaxUploadFiles + 1MB) を超える場合は 413 になる
        using var hugeForm = new MultipartFormDataContent();
        hugeForm.Add(new ByteArrayContent(new byte[1024 * 1024 + 200]), "files", "huge.bin");
        var hugeReq = new HttpRequestMessage(HttpMethod.Post, "/api/upload") { Content = hugeForm };
        hugeReq.Headers.Add("X-Token", "secret-token");
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, (await client.SendAsync(hugeReq)).StatusCode);
    }

    [Fact]
    public async Task RemoteHostで会議室の切り替えと範囲外拒否ができる()
    {
        Dispatcher? dispatcher = null;
        var ready = new ManualResetEventSlim();
        var thread = new Thread(() => { dispatcher = Dispatcher.CurrentDispatcher; ready.Set(); Dispatcher.Run(); }) { IsBackground = true };
        thread.Start();
        ready.Wait();
        try
        {
            var rooms = await dispatcher!.InvokeAsync(() => new MeetingRooms(() => new MainViewModel(() => new FakeSession()), 3)).Task;
            await dispatcher.InvokeAsync(() => rooms.AddRoom()).Task;
            var host = new RemoteHost(rooms, dispatcher);

            Assert.True(await host.SwitchRoomAsync(0));
            Assert.Equal("会議室1", (await host.GetSnapshotAsync(5)).Room);

            Assert.True(await host.SwitchRoomAsync(1));
            Assert.Equal("会議室2", (await host.GetSnapshotAsync(5)).Room);

            Assert.False(await host.SwitchRoomAsync(99));
            Assert.False(await host.SwitchRoomAsync(-1));
        }
        finally
        {
            dispatcher!.InvokeShutdown();
        }
    }
}
