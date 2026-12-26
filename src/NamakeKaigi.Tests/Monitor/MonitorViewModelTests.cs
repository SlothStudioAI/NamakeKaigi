using System.IO;
using NamakeKaigi.Models;
using NamakeKaigi.Services;
using NamakeKaigi.Services.Monitor;
using NamakeKaigi.ViewModels;

namespace NamakeKaigi.Tests.Monitor;

/// <summary>
/// <see cref="MonitorViewModel"/> および統合連携機能の単体テスト。
/// </summary>
public sealed class MonitorViewModelTests
{
    [Fact]
    public async Task InitializeBrowserAsync_EnablesCommandsAfterSuccess()
    {
        var host = new FakeBrowserHostService();
        var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService());

        Assert.False(vm.OpenAddressCommand.CanExecute(null));

        await vm.InitializeBrowserAsync(new object());

        Assert.True(vm.IsBrowserInitialized);
        Assert.True(vm.OpenAddressCommand.CanExecute(null));
        Assert.True(vm.ExecuteScriptCommand.CanExecute(null));
    }

    [Fact]
    public async Task NavigationCompleted_WithPasswordInput_LocksShareGuardAndDisablesSendToChat()
    {
        var sentTexts = new List<string>();
        var host = new FakeBrowserHostService
        {
            NextSnapshot = new PageShareSnapshot(
                "https://example.com/login",
                "ログイン",
                string.Empty,
                false,
                0,
                HasPasswordInput: true,
                DateTimeOffset.Now)
        };
        var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService(), sendToChat: sentTexts.Add);
        await vm.InitializeBrowserAsync(new object());

        host.RaiseNavigationCompleted(true);
        await Task.Delay(30);

        Assert.Equal(ShareGuardStatus.LockedByPassword, vm.GuardStatus);
        Assert.True(vm.IsShareLocked);
        Assert.False(vm.CaptureShareCommand.CanExecute(null));
        Assert.False(vm.SendShareToChatCommand.CanExecute(null));
    }

    [Fact]
    public async Task CaptureShareAsync_ReinspectsAndLocksIfPasswordAppearedDynamically()
    {
        var sentTexts = new List<string>();
        var host = new FakeBrowserHostService
        {
            NextSnapshot = new PageShareSnapshot(
                "https://example.com",
                "通常画面",
                "本文",
                false,
                2,
                HasPasswordInput: false,
                DateTimeOffset.Now)
        };
        var clipboard = new FakeClipboardService();
        var vm = CreateViewModel(host, new FakeFileDialogService(), clipboard, sendToChat: sentTexts.Add);
        await vm.InitializeBrowserAsync(new object());

        host.RaiseNavigationCompleted(true);
        await Task.Delay(30);
        Assert.Equal(ShareGuardStatus.Unlocked, vm.GuardStatus);

        // 共有ボタン押下直前に SPA 等でパスワード欄が追加された想定（TOCTOU 対策確認）
        host.NextSnapshot = new PageShareSnapshot(
            "https://example.com",
            "動的ログイン",
            string.Empty,
            false,
            0,
            HasPasswordInput: true,
            DateTimeOffset.Now);

        await vm.CaptureShareAsync();

        Assert.Equal(ShareGuardStatus.LockedByPassword, vm.GuardStatus);
        Assert.Contains("共有ロック", vm.SharedOutputText);
        Assert.Null(clipboard.LastCopiedText);
        Assert.False(vm.SendShareToChatCommand.CanExecute(null));
    }

    [Fact]
    public async Task CaptureShareAsync_WhenUnlocked_CopiesFormattedTextAndAllowsSendToChat()
    {
        var attachedFiles = new List<string>();
        var host = new FakeBrowserHostService
        {
            NextSnapshot = new PageShareSnapshot(
                "https://example.com/docs",
                "ドキュメント",
                "サンプル本文",
                false,
                6,
                HasPasswordInput: false,
                DateTimeOffset.Now)
        };
        var clipboard = new FakeClipboardService();
        var vm = CreateViewModel(host, new FakeFileDialogService(), clipboard, attachFileToChat: attachedFiles.Add);
        await vm.InitializeBrowserAsync(new object());

        await vm.CaptureShareAsync();

        Assert.Equal(ShareGuardStatus.Unlocked, vm.GuardStatus);
        Assert.Contains("サンプル本文", vm.SharedOutputText);
        Assert.Equal(vm.SharedOutputText, clipboard.LastCopiedText);
        Assert.True(vm.SendShareToChatCommand.CanExecute(null));

        await vm.SendShareToChatAsync();
        Assert.Equal(2, attachedFiles.Count);
        Assert.EndsWith(".md", attachedFiles[0], StringComparison.OrdinalIgnoreCase);
        Assert.EndsWith(".png", attachedFiles[1], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("サンプル本文", await File.ReadAllTextAsync(attachedFiles[0]));

        foreach (var path in attachedFiles)
        {
            if (File.Exists(path)) File.Delete(path);
        }
    }

    [Fact]
    public async Task SendShareToChatCommand_WithoutCallback_CannotExecute()
    {
        var host = new FakeBrowserHostService();
        var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService(), attachFileToChat: null);
        await vm.InitializeBrowserAsync(new object());
        await vm.CaptureShareAsync();

        Assert.False(vm.SendShareToChatCommand.CanExecute(null));
    }

    [Fact]
    public async Task ExecuteScriptAsync_WhenSucceeded_EnablesSendScriptResultToChat()
    {
        var sentTexts = new List<string>();
        var host = new FakeBrowserHostService
        {
            NextScriptResult = ScriptExecutionResult.Success("42")
        };
        var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService(), sendToChat: sentTexts.Add);
        await vm.InitializeBrowserAsync(new object());

        vm.ScriptInput = "1 + 41";
        await vm.ExecuteScriptAsync();

        Assert.Equal("42", vm.ScriptOutputText);
        Assert.True(vm.SendScriptResultToChatCommand.CanExecute(null));

        vm.SendScriptResultToChatCommand.Execute(null);
        Assert.Single(sentTexts);
        Assert.Contains("[モニター JS 実行結果]", sentTexts[0]);
        Assert.Contains("42", sentTexts[0]);
    }

    [Fact]
    public void MonitorSettings_ResolveUserDataFolder_UsesNamakeKaigiDefaultWhenEmpty()
    {
        var settings = new MonitorSettings();
        var resolved = settings.ResolveUserDataFolder();

        Assert.EndsWith(Path.Combine("NamakeKaigi", "MonitorWebView2"), resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void SettingsLoader_ResolvePaths_ExpandsMonitorUserDataFolderPath()
    {
        var appSettings = new AppSettings(
            new ClaudeSettings("claude", "sonnet", Array.Empty<string>()),
            new AgySettings("agy", Array.Empty<string>(), ""),
            WorkDir: @"C:\work",
            MeetingsDir: "meetings",
            MaxInjectChars: 4000,
            TimeoutSec: 600,
            Monitor: new MonitorSettings { UserDataFolderPath = @"%LOCALAPPDATA%\CustomMonitor" });

        var resolved = SettingsLoader.ResolvePaths(appSettings, @"C:\app");

        Assert.NotNull(resolved.Monitor);
        Assert.DoesNotContain("%LOCALAPPDATA%", resolved.Monitor!.UserDataFolderPath);
        Assert.EndsWith("CustomMonitor", resolved.Monitor.UserDataFolderPath, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void MainViewModel_AppendInputText_AppendsWithBlankLineWhenExistingDraftExists()
    {
        var vm = new MainViewModel(() => new FakeSession());

        vm.AppendInputText("画面情報1");
        Assert.Equal("画面情報1", vm.InputText);

        vm.AppendInputText("JS実行結果");
        Assert.Equal("画面情報1\n\nJS実行結果", vm.InputText);
    }

    [Fact]
    public void Dispose_UnsubscribesAndPreventsFurtherOperations()
    {
        var host = new FakeBrowserHostService();
        var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService());

        vm.Dispose();

        Assert.True(host.IsDisposed);
        Assert.False(vm.OpenAddressCommand.CanExecute(null));
        Assert.False(vm.ExecuteScriptCommand.CanExecute(null));
    }

    private static MonitorViewModel CreateViewModel(
        IBrowserHostService host,
        IFileDialogService fileDialog,
        IClipboardService clipboard,
        MonitorSettings? settings = null,
        Action<string>? sendToChat = null,
        Action<string>? attachFileToChat = null,
        Action<string>? openFileExternally = null)
    {
        return new MonitorViewModel(
            host,
            fileDialog,
            clipboard,
            settings ?? new MonitorSettings(),
            sendToChat,
            attachFileToChat,
            openFileExternally);
    }

    [Fact]
    public async Task AddAndSwitchChannel_IsolatesStateBetweenChannels()
    {
        var host = new FakeBrowserHostService();
        using var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService());
        await vm.InitializeBrowserAsync(new object());

        // 1ch で URL と共有テキスト・JS入出力を設定
        vm.AddressInput = "https://example.com/one";
        await vm.OpenAddressAsync();
        host.RaiseNavigationCompleted(true);
        await Task.Delay(30);
        vm.SharedOutputText = "1ch share";
        vm.ScriptInput = "1 + 1";
        vm.ScriptOutputText = "2";

        // 2ch を追加
        var ch2 = await vm.AddChannelAsync();
        Assert.Equal(2, vm.Channels.Count);
        Assert.Same(ch2, vm.ActiveChannel);
        Assert.True(vm.IsStandby);
        Assert.Equal(string.Empty, vm.AddressInput);
        Assert.Equal(string.Empty, vm.SharedOutputText);
        Assert.Equal(string.Empty, vm.ScriptInput);
        Assert.Equal(string.Empty, vm.ScriptOutputText);

        // 2ch で別 URL を開く
        vm.AddressInput = "https://example.com/two";
        await vm.OpenAddressAsync();
        vm.ScriptInput = "2 + 2";
        vm.ScriptOutputText = "4";

        // 1ch に戻すと 1ch の状態が復元され、2ch の状態と混ざらない
        await vm.SelectChannelAsync(vm.Channels[0]);
        Assert.Equal("https://example.com/one", vm.AddressInput);
        Assert.Equal("1ch share", vm.SharedOutputText);
        Assert.Equal("1 + 1", vm.ScriptInput);
        Assert.Equal("2", vm.ScriptOutputText);

        // 2ch に戻すと 2ch の状態が復元される
        await vm.SelectChannelAsync(ch2);
        Assert.Equal("https://example.com/two", vm.AddressInput);
        Assert.Equal("2 + 2", vm.ScriptInput);
        Assert.Equal("4", vm.ScriptOutputText);
    }

    [Fact]
    public async Task CloseChannel_DoesNotCloseLastChannel_AndSwitchesWhenClosingActive()
    {
        var host = new FakeBrowserHostService();
        using var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService());
        await vm.InitializeBrowserAsync(new object());

        Assert.False(vm.CanCloseChannel);
        await vm.CloseChannelAsync(vm.Channels[0]);
        Assert.Single(vm.Channels);

        var ch2 = await vm.AddChannelAsync();
        Assert.True(vm.CanCloseChannel);
        Assert.Same(ch2, vm.ActiveChannel);

        await vm.CloseChannelAsync(ch2);
        Assert.Single(vm.Channels);
        Assert.Same(vm.Channels[0], vm.ActiveChannel);
        Assert.False(vm.CanCloseChannel);
    }

    [Fact]
    public async Task SwitchChannel_CancelsStaleInspectionResult()
    {
        var inspectStarted = new TaskCompletionSource();
        var releaseInspect = new TaskCompletionSource();
        var host = new FakeBrowserHostService
        {
            OnInspectAsync = async () =>
            {
                inspectStarted.TrySetResult();
                await releaseInspect.Task;
                return new PageShareSnapshot(
                    "https://example.com/login",
                    "Login",
                    "",
                    false,
                    0,
                    HasPasswordInput: true,
                    DateTimeOffset.Now);
            }
        };
        using var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService());
        await vm.InitializeBrowserAsync(new object());

        // 1ch でナビゲーション完了→検査中に止める
        host.RaiseNavigationCompleted(true);
        await inspectStarted.Task;

        // 2ch へ切り替え（_inspectionVersion が進む）
        var ch2 = await vm.AddChannelAsync();
        Assert.Same(ch2, vm.ActiveChannel);
        Assert.Equal(ShareGuardStatus.Unavailable, vm.GuardStatus);

        // 古い 1ch の検査結果が返ってきても 2ch の GuardStatus を汚染しない
        releaseInspect.TrySetResult();
        await Task.Delay(30);
        Assert.Equal(ShareGuardStatus.Unavailable, vm.GuardStatus);
    }

    [Fact]
    public async Task ProjectMarkdownFromMeetingAsync_ProjectsSafeMdAndBlocksUnsafeTargets()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "NamakeMonitorStep4Tests_" + Guid.NewGuid().ToString("N"));
        var outsideRoot = Path.Combine(Path.GetTempPath(), "NamakeMonitorStep4Outside_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        Directory.CreateDirectory(outsideRoot);
        try
        {
            var md1 = Path.Combine(tempRoot, "doc1.md");
            var md2 = Path.Combine(tempRoot, "doc2.md");
            var htmlFile = Path.Combine(tempRoot, "page.html");
            var outsideMd = Path.Combine(outsideRoot, "secret.md");
            await File.WriteAllTextAsync(md1, "# Doc 1");
            await File.WriteAllTextAsync(md2, "# Doc 2");
            await File.WriteAllTextAsync(htmlFile, "<html></html>");
            await File.WriteAllTextAsync(outsideMd, "# Secret");

            var host = new FakeBrowserHostService();
            using var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService());
            await vm.InitializeBrowserAsync(new object());

            // 外部URL / HTML / WorkDir 外はすべて遮断
            Assert.False(await vm.ProjectMarkdownFromMeetingAsync("https://example.com/a.md", tempRoot));
            Assert.False(await vm.ProjectMarkdownFromMeetingAsync(htmlFile, tempRoot));
            Assert.False(await vm.ProjectMarkdownFromMeetingAsync(outsideMd, tempRoot));
            Assert.True(vm.IsStandby);

            // 1つ目の .md は待機中の 1ch に投影される
            Assert.True(await vm.ProjectMarkdownFromMeetingAsync(md1, tempRoot));
            Assert.Single(vm.Channels);
            Assert.False(vm.IsStandby);
            Assert.Equal(md1, vm.AddressInput);

            // 2つ目の .md は 2ch を増やして投影される
            Assert.True(await vm.ProjectMarkdownFromMeetingAsync(md2, tempRoot));
            Assert.Equal(2, vm.Channels.Count);
            Assert.Equal(md2, vm.AddressInput);

            // 既に表示中の md1 を再投影すると 3ch を増やさず 1ch に戻って更新される
            Assert.True(await vm.ProjectMarkdownFromMeetingAsync(md1, tempRoot));
            Assert.Equal(2, vm.Channels.Count);
            Assert.Same(vm.Channels[0], vm.ActiveChannel);
            Assert.Equal(md1, vm.AddressInput);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
            Directory.Delete(outsideRoot, recursive: true);
        }
    }

    [Fact]
    public async Task OpenInEditorCommand_InvokesExternalOpenerForLocalFileOnly()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "NamakeMonitorEditorTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var mdPath = Path.Combine(tempRoot, "note.md");
            await File.WriteAllTextAsync(mdPath, "# Hello");

            var openedPaths = new List<string>();
            var host = new FakeBrowserHostService();
            using var vm = CreateViewModel(
                host,
                new FakeFileDialogService(),
                new FakeClipboardService(),
                openFileExternally: openedPaths.Add);
            await vm.InitializeBrowserAsync(new object());

            // 待機中は無効
            Assert.False(vm.OpenInEditorCommand.CanExecute(null));

            // Web URL 表示中も無効
            vm.AddressInput = "https://example.com";
            await vm.OpenAddressAsync();
            Assert.False(vm.OpenInEditorCommand.CanExecute(null));

            // ローカル .md 表示中は有効になり、実行で外部エディタを起動
            vm.AddressInput = mdPath;
            await vm.OpenAddressAsync();
            Assert.True(vm.OpenInEditorCommand.CanExecute(null));
            vm.OpenInEditorCommand.Execute(null);

            Assert.Single(openedPaths);
            Assert.Equal(mdPath, openedPaths[0]);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task LocalMarkdownAutoReload_UpdatesHtmlWhenFileChanges()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "NamakeMonitorReloadTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var mdPath = Path.Combine(tempRoot, "live.md");
            await File.WriteAllTextAsync(mdPath, "# First");

            var htmlHistory = new List<string>();
            var reloaded = new TaskCompletionSource();
            var host = new FakeBrowserHostService
            {
                OnNavigateToHtmlAsync = html =>
                {
                    htmlHistory.Add(html);
                    if (html.Contains("SecondReloaded", StringComparison.Ordinal))
                    {
                        reloaded.TrySetResult();
                    }
                }
            };
            var settings = new MonitorSettings
            {
                MarkdownReloadDebounceMs = 50,
                MarkdownReloadRetryCount = 2,
                MarkdownReloadRetryDelayMs = 20
            };

            using var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService(), settings);
            await vm.InitializeBrowserAsync(new object());

            vm.AddressInput = mdPath;
            await vm.OpenAddressAsync();
            Assert.Single(htmlHistory);

            await File.WriteAllTextAsync(mdPath, "# SecondReloaded");
            var completed = await Task.WhenAny(reloaded.Task, Task.Delay(3000));

            Assert.Same(reloaded.Task, completed);
            Assert.Contains(htmlHistory, h => h.Contains("SecondReloaded", StringComparison.Ordinal));
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task DelayedNavigationCompleted_AfterSwitchingToStandbyChannel_DoesNotPolluteStandbyChannel()
    {
        var host = new FakeBrowserHostService();
        using var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService());
        await vm.InitializeBrowserAsync(new object());

        // 1ch で Web URL を開く（まだ NavigationCompleted は発火させない）
        vm.AddressInput = "https://example.com/slow";
        await vm.OpenAddressAsync();

        // 2ch（待機中）を追加して切り替え
        await vm.AddChannelAsync();
        Assert.True(vm.IsStandby);
        Assert.Equal(ShareGuardStatus.Unavailable, vm.GuardStatus);

        // 1ch の NavigationCompleted が遅延発火しても、待機中の 2ch が汚染されないこと
        host.NextSnapshot = new PageShareSnapshot(
            "https://example.com/slow",
            "Slow Page",
            "Body",
            false,
            4,
            false,
            DateTimeOffset.Now);
        host.RaiseNavigationCompleted(true);
        await Task.Delay(50);

        Assert.True(vm.IsStandby);
        Assert.Null(vm.ActiveChannel.CurrentTarget);
        Assert.Equal(ShareGuardStatus.Unavailable, vm.GuardStatus);
    }

    [Fact]
    public async Task ConcurrentCloseChannel_WithTwoChannels_NeverLeavesZeroChannels()
    {
        var host = new FakeBrowserHostService();
        var navGate = new TaskCompletionSource();
        host.OnNavigateAsync = _ => navGate.Task;

        using var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService());
        await vm.InitializeBrowserAsync(new object());

        // 1ch に URL 設定後、2ch を追加（2ch がアクティブ）
        vm.AddressInput = "https://example.com/1";
        var openTask = vm.OpenAddressAsync();
        navGate.TrySetResult();
        await openTask;

        await vm.AddChannelAsync();
        Assert.Equal(2, vm.Channels.Count);

        // 1ch へ戻る際に NavigateAsync が待機する状態を作り、その間に両方の Close を呼ぶ
        var blockGate = new TaskCompletionSource();
        host.OnNavigateAsync = _ => blockGate.Task;
        var ch1 = vm.Channels[0];
        var ch2 = vm.Channels[1];

        var close2 = vm.CloseChannelAsync(ch2);
        var close1 = vm.CloseChannelAsync(ch1);
        blockGate.TrySetResult();

        await Task.WhenAll(close2, close1);

        Assert.True(vm.Channels.Count >= 1);
    }

    [Fact]
    public async Task LocalMarkdownAutoReload_WhenExceedingMaxFileSize_SkipsReload()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "NamakeMonitorSizeLimitTests_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var mdPath = Path.Combine(tempRoot, "limit.md");
            await File.WriteAllTextAsync(mdPath, "# Small");

            var htmlHistory = new List<string>();
            var host = new FakeBrowserHostService
            {
                OnNavigateToHtmlAsync = html => htmlHistory.Add(html)
            };
            var settings = new MonitorSettings
            {
                MaxLocalFileSizeBytes = 100,
                MarkdownReloadDebounceMs = 30,
                MarkdownReloadRetryCount = 1,
                MarkdownReloadRetryDelayMs = 10
            };

            using var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService(), settings);
            await vm.InitializeBrowserAsync(new object());

            vm.AddressInput = mdPath;
            await vm.OpenAddressAsync();
            Assert.Single(htmlHistory);

            // 上限（100バイト）を超える内容へ更新
            await File.WriteAllTextAsync(mdPath, new string('A', 500));
            await Task.Delay(300);

            // 自動リロードがスキップされていること
            Assert.Single(htmlHistory);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ActiveChannel_AddressInput_IsSynchronizedImmediatelyOnNavigate()
    {
        var host = new FakeBrowserHostService();
        using var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService());
        await vm.InitializeBrowserAsync(new object());

        vm.AddressInput = "https://example.com/sync-check";
        await vm.OpenAddressAsync();

        Assert.Equal("https://example.com/sync-check", vm.ActiveChannel.AddressInput);
    }

    [Fact]
    public async Task ProjectMarkdownFromMeeting_ConcurrentCalls_DoNotCorruptActiveChannelState()
    {
        var tempRoot = Path.Combine(Path.GetTempPath(), "NamakeMonitorConcurrentProj_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempRoot);
        try
        {
            var md1 = Path.Combine(tempRoot, "a.md");
            var md2 = Path.Combine(tempRoot, "b.md");
            await File.WriteAllTextAsync(md1, "# A");
            await File.WriteAllTextAsync(md2, "# B");

            var host = new FakeBrowserHostService();
            using var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService());
            await vm.InitializeBrowserAsync(new object());

            var t1 = vm.ProjectMarkdownFromMeetingAsync(md1, tempRoot);
            var t2 = vm.ProjectMarkdownFromMeetingAsync(md2, tempRoot);
            var results = await Task.WhenAll(t1, t2);

            Assert.All(results, Assert.True);
            Assert.NotNull(vm.ActiveChannel.CurrentTarget);
            Assert.False(vm.IsBusy);
            Assert.Equal(vm.ActiveChannel.CurrentTarget?.SourcePathOrUrl, vm.AddressInput);
        }
        finally
        {
            Directory.Delete(tempRoot, recursive: true);
        }
    }

    [Fact]
    public async Task ProjectMarkdownTextAsync_ProjectsBeforeAndAfterInitialize_AndPreservesAcrossChannelSwitch()
    {
        var htmlHistory = new List<string>();
        var host = new FakeBrowserHostService
        {
            OnNavigateToHtmlAsync = html => htmlHistory.Add(html)
        };

        using var vm = CreateViewModel(host, new FakeFileDialogService(), new FakeClipboardService());

        // ブラウザ初期化前に呼んでもキューに積まれ、初期化完了後に自動投影されること
        var queued = await vm.ProjectMarkdownTextAsync("クローディ の発言", "# テスト見出し\n\n```csharp\nvar x = 1;\n```");
        Assert.True(queued);
        Assert.Single(vm.Channels);

        await vm.InitializeBrowserAsync(new object());
        Assert.False(vm.IsStandby);
        Assert.Equal("1ch: クローディ の発言", vm.ActiveChannel.Title);
        Assert.Single(htmlHistory);
        Assert.Contains("<pre><code class=\"language-csharp\">", htmlHistory[0]);

        // 2ch へ切り替えても、1ch へ戻したときにインメモリ HTML が再描画されること
        await vm.AddChannelAsync();
        Assert.True(vm.IsStandby);
        await vm.SelectChannelAsync(vm.Channels[0]);
        Assert.False(vm.IsStandby);
        Assert.Equal(2, htmlHistory.Count);
        Assert.Equal("1ch: クローディ の発言", vm.ActiveChannel.Title);
    }

    private sealed class FakeBrowserHostService : IBrowserHostService, IDisposable
    {
        public bool IsInitialized { get; private set; }
        public string? CurrentUrl { get; set; }
        public bool IsDisposed { get; private set; }
        public PageShareSnapshot NextSnapshot { get; set; } = new(
            "https://example.com",
            "Title",
            "Body",
            false,
            4,
            false,
            DateTimeOffset.Now);
        public ScriptExecutionResult NextScriptResult { get; set; } = ScriptExecutionResult.Success("ok");
        public Func<Task<PageShareSnapshot>>? OnInspectAsync { get; set; }
        public Action<string>? OnNavigateToHtmlAsync { get; set; }
        public Func<Uri, Task>? OnNavigateAsync { get; set; }

        public event EventHandler<bool>? NavigationCompleted;

        public Task InitializeAsync(object webViewControl, string userDataFolder)
        {
            IsInitialized = true;
            return Task.CompletedTask;
        }

        public Task NavigateAsync(Uri uri)
        {
            CurrentUrl = uri.AbsoluteUri;
            if (OnNavigateAsync is not null)
            {
                return OnNavigateAsync(uri);
            }
            return Task.CompletedTask;
        }

        public Task NavigateToHtmlAsync(string html)
        {
            CurrentUrl = "about:blank";
            OnNavigateToHtmlAsync?.Invoke(html);
            return Task.CompletedTask;
        }

        public Task<PageShareSnapshot> InspectPageAsync(
            int maxVisibleTextLength,
            string? overrideUrl = null,
            string? overrideTitle = null,
            bool includeDomHints = false)
        {
            if (OnInspectAsync is not null)
            {
                return OnInspectAsync();
            }

            return Task.FromResult(NextSnapshot);
        }

        public Task<byte[]> CapturePreviewPngAsync()
        {
            return Task.FromResult(new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        }

        public Task<ScriptExecutionResult> ExecuteScriptAsync(string script)
        {
            return Task.FromResult(NextScriptResult);
        }

        public void RaiseNavigationCompleted(bool isSuccess)
        {
            NavigationCompleted?.Invoke(this, isSuccess);
        }

        public void Dispose()
        {
            IsDisposed = true;
        }
    }

    private sealed class FakeFileDialogService : IFileDialogService
    {
        public string? NextFile { get; set; }
        public string? OpenDocumentFile() => NextFile;
    }

    private sealed class FakeClipboardService : IClipboardService
    {
        public string? LastCopiedText { get; private set; }
        public void SetText(string text) => LastCopiedText = text;
    }
}
