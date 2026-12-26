using System.IO;
using NamakeKaigi.Models;
using NamakeKaigi.Services;
using NamakeKaigi.Services.Monitor;
using NamakeKaigi.ViewModels;

namespace NamakeKaigi.Tests.Monitor;

/// <summary>
/// ナマケモニター統合機能の異常系・境界値・エッジケースを検証する QA テスト。
/// </summary>
public sealed class MonitorEdgeCaseTests
{
    [Theory]
    [InlineData(@"\\server\share\page.html")]
    [InlineData(@"file://server/share/page.html")]
    public void InputTargetResolver_UncPath_ReturnsInvalid(string input)
    {
        var result = InputTargetResolver.Resolve(input, _ => true);

        Assert.False(result.IsValid);
        Assert.Equal(TargetKind.Invalid, result.Kind);
        Assert.Contains("UNC", result.ErrorMessage);
    }

    [Fact]
    public void InputTargetResolver_FileUriLocal_ReturnsLocalHtml()
    {
        var result = InputTargetResolver.Resolve("file:///C:/work/page.html", _ => true);

        Assert.True(result.IsValid);
        Assert.Equal(TargetKind.LocalHtml, result.Kind);
        Assert.Equal(@"C:\work\page.html", result.SourcePathOrUrl);
    }

    [Theory]
    [InlineData(@"C:\work\bad<file>.html")]
    [InlineData("C:\\work\\bad\0.md")]
    [InlineData("http://")]
    [InlineData("https://")]
    public void InputTargetResolver_InvalidCharactersOrMalformedUrl_ReturnsInvalid(string input)
    {
        var result = InputTargetResolver.Resolve(input, _ => true);

        Assert.False(result.IsValid);
        Assert.Equal(TargetKind.Invalid, result.Kind);
    }

    [Theory]
    [InlineData("""{"hasPasswordInput":"false","title":"T","url":"https://a.test","visibleText":"secret"}""")]
    [InlineData("""{"hasPasswordInput":0,"title":"T","url":"https://a.test","visibleText":"secret"}""")]
    public void PageShareEvaluator_InvalidPasswordFlagType_FailsSafeToLocked(string rawJson)
    {
        var snapshot = PageShareEvaluator.EvaluateFromScriptResult(rawJson, 4000);

        Assert.True(snapshot.HasPasswordInput);
        Assert.Equal(string.Empty, snapshot.VisibleTextExcerpt);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-100)]
    public void PageShareEvaluator_NonPositiveMaxLength_FallsBackToDefaultLimit(int invalidMax)
    {
        var longText = new string('a', MonitorSettings.DefaultMaxVisibleTextLength + 50);
        var json = $$"""{"hasPasswordInput":false,"title":"T","url":"https://a.test","visibleText":"{{longText}}"}""";

        var snapshot = PageShareEvaluator.EvaluateFromScriptResult(json, invalidMax);

        Assert.False(snapshot.HasPasswordInput);
        Assert.True(snapshot.IsTruncated);
        Assert.Equal(MonitorSettings.DefaultMaxVisibleTextLength, snapshot.VisibleTextExcerpt.Length);
    }

    [Fact]
    public void PageShareEvaluator_FormatScriptResult_NullErrorMessageOnFailure_ReturnsFallbackMessage()
    {
        var result = PageShareEvaluator.FormatScriptResult(false, null, null);

        Assert.False(result.IsSuccess);
        Assert.False(string.IsNullOrWhiteSpace(result.ErrorMessage));
    }

    [Fact]
    public void MarkdownHtmlConverter_RawIframeAndEventAttributes_AreEscaped()
    {
        var markdown = """
<iframe src="https://evil.example"></iframe>
[クリック](javascript:alert(1))
""";

        var html = MarkdownHtmlConverter.ConvertToHtml(markdown, "Security");

        Assert.DoesNotContain("<iframe src=", html);
        Assert.Contains("&lt;iframe", html);
    }

    [Fact]
    public async Task InitializeBrowserAsync_WhenHostThrows_KeepsUninitializedAndSetsErrorStatus()
    {
        var host = new EdgeBrowserHostService { ThrowOnInitialize = new InvalidOperationException("WebView2 runtime missing") };
        var vm = CreateViewModel(host);

        await vm.InitializeBrowserAsync(new object());

        Assert.False(vm.IsBrowserInitialized);
        Assert.Equal(ShareGuardStatus.Unavailable, vm.GuardStatus);
        Assert.Contains("WebView2 runtime missing", vm.StatusMessage);
    }

    [Fact]
    public async Task OpenAddressAsync_LocalMarkdownExceedingMaxSize_IsRejectedBeforeNavigation()
    {
        var tempFile = Path.Combine(Path.GetTempPath(), $"namake_qa_{Guid.NewGuid():N}.md");
        try
        {
            await File.WriteAllTextAsync(tempFile, new string('x', 200));
            var host = new EdgeBrowserHostService();
            var settings = new MonitorSettings { MaxLocalFileSizeBytes = 100 };
            var vm = CreateViewModel(host, settings: settings);
            await vm.InitializeBrowserAsync(new object());

            vm.AddressInput = tempFile;
            await vm.OpenAddressAsync();

            Assert.Equal(0, host.NavigateToHtmlCallCount);
            Assert.Equal(ShareGuardStatus.Unavailable, vm.GuardStatus);
            Assert.Contains("上限", vm.StatusMessage);
        }
        finally
        {
            if (File.Exists(tempFile))
            {
                File.Delete(tempFile);
            }
        }
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \r\n  ")]
    public async Task ExecuteScriptAsync_WhitespaceInput_DoesNotInvokeHost(string script)
    {
        var host = new EdgeBrowserHostService();
        var vm = CreateViewModel(host);
        await vm.InitializeBrowserAsync(new object());

        vm.ScriptInput = script;
        await vm.ExecuteScriptAsync();

        Assert.Equal(0, host.ExecuteScriptCallCount);
        Assert.Contains("入力してください", vm.ScriptOutputText);
    }

    [Fact]
    public async Task CaptureShareAsync_WhenClipboardThrows_StillCompletesWithUnlockedOutput()
    {
        var host = new EdgeBrowserHostService();
        var clipboard = new ThrowingClipboardService();
        var vm = CreateViewModel(host, clipboard: clipboard);
        await vm.InitializeBrowserAsync(new object());

        await vm.CaptureShareAsync();

        Assert.Equal(ShareGuardStatus.Unlocked, vm.GuardStatus);
        Assert.Contains("Body", vm.SharedOutputText);
        Assert.Contains("クリップボードへのコピーに失敗", vm.StatusMessage);
    }

    [Fact]
    public async Task CaptureShareAsync_DisposedWhileInspecting_DoesNotUpdateState()
    {
        var inspectStarted = new TaskCompletionSource<bool>();
        var inspectGate = new TaskCompletionSource<PageShareSnapshot>();
        var host = new EdgeBrowserHostService
        {
            CustomInspectAsync = async () =>
            {
                inspectStarted.TrySetResult(true);
                return await inspectGate.Task;
            }
        };
        var vm = CreateViewModel(host);
        await vm.InitializeBrowserAsync(new object());

        var captureTask = vm.CaptureShareAsync();
        await inspectStarted.Task;
        vm.Dispose();
        inspectGate.TrySetResult(new PageShareSnapshot("https://a.test", "T", "Leak", false, 4, false, DateTimeOffset.Now));
        await captureTask;

        Assert.Equal(string.Empty, vm.SharedOutputText);
        Assert.Equal(ShareGuardStatus.Unavailable, vm.GuardStatus);
    }

    [Fact]
    public async Task NavigationFailure_AfterPreviousUnlockedCapture_DisablesSendShareToChat()
    {
        var attachedFiles = new List<string>();
        var host = new EdgeBrowserHostService();
        var vm = CreateViewModel(host, attachFileToChat: attachedFiles.Add);
        await vm.InitializeBrowserAsync(new object());

        await vm.CaptureShareAsync();
        Assert.Equal(ShareGuardStatus.Unlocked, vm.GuardStatus);
        Assert.True(vm.SendShareToChatCommand.CanExecute(null));

        // 遷移失敗で Unavailable になった場合、前ページの共有テキストを誤送信できてはならない
        host.RaiseNavigationCompleted(false);

        Assert.Equal(ShareGuardStatus.Unavailable, vm.GuardStatus);
        Assert.False(vm.SendShareToChatCommand.CanExecute(null));
    }

    [Fact]
    public async Task ExecuteScriptAsync_DisposedWhileRunning_DoesNotMutateScriptOutput()
    {
        var execStarted = new TaskCompletionSource<bool>();
        var execGate = new TaskCompletionSource<ScriptExecutionResult>();
        var host = new EdgeBrowserHostService
        {
            CustomExecuteScriptAsync = async () =>
            {
                execStarted.TrySetResult(true);
                return await execGate.Task;
            }
        };
        var vm = CreateViewModel(host);
        await vm.InitializeBrowserAsync(new object());
        vm.ScriptInput = "1 + 1";

        var execTask = vm.ExecuteScriptAsync();
        await execStarted.Task;
        vm.Dispose();
        execGate.TrySetResult(ScriptExecutionResult.Success("2"));
        await execTask;

        Assert.Equal(string.Empty, vm.ScriptOutputText);
    }

    [Fact]
    public void SettingsLoader_ResolvePaths_ResolvesRelativeMonitorUserDataFolderPathToAbsolute()
    {
        var appSettings = new AppSettings(
            new ClaudeSettings("claude", "sonnet", Array.Empty<string>()),
            new AgySettings("agy", Array.Empty<string>(), ""),
            WorkDir: @"C:\work",
            MeetingsDir: "meetings",
            MaxInjectChars: 4000,
            TimeoutSec: 600,
            Monitor: new MonitorSettings { UserDataFolderPath = @"relative\MonitorWebView2" });

        var resolved = SettingsLoader.ResolvePaths(appSettings, @"C:\app");

        Assert.NotNull(resolved.Monitor);
        Assert.True(Path.IsPathRooted(resolved.Monitor!.UserDataFolderPath));
    }

    [Fact]
    public async Task AttachScreenshotToChatAsync_WhenUnlocked_SavesPngAndInvokesCallback()
    {
        var host = new EdgeBrowserHostService();
        string? attachedPath = null;
        using var vm = CreateViewModel(host, attachFileToChat: p => attachedPath = p);
        await vm.InitializeBrowserAsync(new object());
        host.RaiseNavigationCompleted(true);
        await Task.Delay(30);

        Assert.True(vm.AttachScreenshotToChatCommand.CanExecute(null));
        await vm.AttachScreenshotToChatAsync();

        Assert.False(string.IsNullOrWhiteSpace(attachedPath));
        Assert.True(File.Exists(attachedPath));
        Assert.EndsWith(".png", attachedPath, StringComparison.OrdinalIgnoreCase);
        File.Delete(attachedPath!);
    }

    [Fact]
    public async Task AttachScreenshotToChatAsync_WhenLockedByPassword_IsDisabledAndDoesNotCapture()
    {
        var host = new EdgeBrowserHostService
        {
            CustomInspectAsync = () => Task.FromResult(new PageShareSnapshot(
                "https://example.com/login",
                "Login",
                string.Empty,
                false,
                0,
                HasPasswordInput: true,
                DateTimeOffset.Now))
        };
        string? attachedPath = null;
        using var vm = CreateViewModel(host, attachFileToChat: p => attachedPath = p);
        await vm.InitializeBrowserAsync(new object());
        host.RaiseNavigationCompleted(true);
        await Task.Delay(30);

        Assert.False(vm.AttachScreenshotToChatCommand.CanExecute(null));
        await vm.AttachScreenshotToChatAsync();

        Assert.Null(attachedPath);
        Assert.Equal(0, host.CapturePreviewCallCount);
    }

    [Fact]
    public void EvaluateFromScriptResult_WithDomStructure_IncludesWhenUnlockedAndOmitsWhenPassword()
    {
        var safeJson = """{"hasPasswordInput":false,"title":"T","url":"https://a.example","visibleText":"Hello","domStructure":"button#go \"Go\""}""";
        var safeSnapshot = NamakeKaigi.Services.Monitor.PageShareEvaluator.EvaluateFromScriptResult(safeJson, 4000);
        Assert.Contains("button#go", safeSnapshot.DomStructureExcerpt);
        Assert.Contains("HTML部品ヒント", NamakeKaigi.Services.Monitor.ShareTextFormatter.Format(safeSnapshot));

        var lockedJson = """{"hasPasswordInput":true,"title":"T","url":"https://a.example","visibleText":"Secret","domStructure":"button#go \"Go\""}""";
        var lockedSnapshot = NamakeKaigi.Services.Monitor.PageShareEvaluator.EvaluateFromScriptResult(lockedJson, 4000);
        Assert.Equal(string.Empty, lockedSnapshot.DomStructureExcerpt);
    }

    [Fact]
    public void ToggleConsoleCommand_TogglesIsConsoleVisible()
    {
        var host = new EdgeBrowserHostService();
        using var vm = CreateViewModel(host);

        Assert.True(vm.IsConsoleVisible);
        vm.ToggleConsoleCommand.Execute(null);
        Assert.False(vm.IsConsoleVisible);
        vm.ToggleConsoleCommand.Execute(null);
        Assert.True(vm.IsConsoleVisible);
    }

    private static MonitorViewModel CreateViewModel(
        IBrowserHostService host,
        IClipboardService? clipboard = null,
        MonitorSettings? settings = null,
        Action<string>? sendToChat = null,
        Action<string>? attachFileToChat = null)
    {
        return new MonitorViewModel(
            host,
            new StubFileDialogService(),
            clipboard ?? new StubClipboardService(),
            settings ?? new MonitorSettings(),
            sendToChat,
            attachFileToChat);
    }

    private sealed class EdgeBrowserHostService : IBrowserHostService, IDisposable
    {
        public bool IsInitialized { get; private set; }
        public string? CurrentUrl { get; set; }
        public Exception? ThrowOnInitialize { get; set; }
        public int NavigateToHtmlCallCount { get; private set; }
        public int ExecuteScriptCallCount { get; private set; }
        public int CapturePreviewCallCount { get; private set; }
        public Func<Task<PageShareSnapshot>>? CustomInspectAsync { get; set; }
        public Func<Task<ScriptExecutionResult>>? CustomExecuteScriptAsync { get; set; }

        public event EventHandler<bool>? NavigationCompleted;

        public Task InitializeAsync(object webViewControl, string userDataFolder)
        {
            if (ThrowOnInitialize is not null)
            {
                throw ThrowOnInitialize;
            }

            IsInitialized = true;
            return Task.CompletedTask;
        }

        public Task NavigateAsync(Uri uri)
        {
            CurrentUrl = uri.AbsoluteUri;
            return Task.CompletedTask;
        }

        public Task NavigateToHtmlAsync(string html)
        {
            NavigateToHtmlCallCount++;
            CurrentUrl = "about:blank";
            return Task.CompletedTask;
        }

        public Task<PageShareSnapshot> InspectPageAsync(
            int maxVisibleTextLength,
            string? overrideUrl = null,
            string? overrideTitle = null,
            bool includeDomHints = false)
        {
            if (CustomInspectAsync is not null)
            {
                return CustomInspectAsync();
            }

            return Task.FromResult(new PageShareSnapshot(
                "https://example.com",
                "Title",
                "Body",
                false,
                4,
                false,
                DateTimeOffset.Now));
        }

        public Task<byte[]> CapturePreviewPngAsync()
        {
            CapturePreviewCallCount++;
            return Task.FromResult(new byte[] { 0x89, 0x50, 0x4E, 0x47 });
        }

        public Task<ScriptExecutionResult> ExecuteScriptAsync(string script)
        {
            ExecuteScriptCallCount++;
            if (CustomExecuteScriptAsync is not null)
            {
                return CustomExecuteScriptAsync();
            }

            return Task.FromResult(ScriptExecutionResult.Success("ok"));
        }

        public void RaiseNavigationCompleted(bool isSuccess) => NavigationCompleted?.Invoke(this, isSuccess);

        public void Dispose()
        {
        }
    }

    private sealed class StubFileDialogService : IFileDialogService
    {
        public string? OpenDocumentFile() => null;
    }

    private sealed class StubClipboardService : IClipboardService
    {
        public void SetText(string text)
        {
        }
    }

    private sealed class ThrowingClipboardService : IClipboardService
    {
        public void SetText(string text) => throw new InvalidOperationException("Clipboard locked");
    }
}
