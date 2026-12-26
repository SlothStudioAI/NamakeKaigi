using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using NamakeKaigi.Models;
using NamakeKaigi.Services.Monitor;

namespace NamakeKaigi.ViewModels;

/// <summary>
/// ナマケモニター画面の状態管理およびユーザー操作コマンドを提供する ViewModel。
/// </summary>
public sealed class MonitorViewModel : ViewModelBase, IDisposable
{
    private readonly IBrowserHostService _browserHost;
    private readonly IFileDialogService _fileDialogService;
    private readonly IClipboardService _clipboardService;
    private readonly MonitorSettings _settings;
    private readonly Action<string>? _sendToChat;
    private readonly Action<string>? _attachFileToChat;
    private readonly Action<string> _openFileExternally;
    private readonly SynchronizationContext? _uiContext;
    private readonly object _watcherSync = new();

    private FileSystemWatcher? _markdownWatcher;
    private CancellationTokenSource? _reloadDebounceCts;
    private int _nextChannelNumber = 1;
    private MonitorChannelState _activeChannel;

    private string _addressInput = string.Empty;
    private ResolvedTarget? _currentTarget;
    private bool _isAwaitingMarkdownInitialNavigation;
    private int _inspectionVersion;
    private bool _disposed;
    private ShareGuardStatus _guardStatus = ShareGuardStatus.Unavailable;
    private bool _hasInaccessibleIframe;
    private string _sharedOutputText = string.Empty;
    private string _scriptInput = string.Empty;
    private string _scriptOutputText = string.Empty;
    private string _statusMessage = "WebView2 を初期化しています...";
    private bool _isBrowserInitialized;
    private bool _isBusy;
    private bool _includeDomHints = true;
    private bool _isConsoleVisible = true;
    private bool _isStandby = true;
    private MonitorChannelState? _navigatingChannel;
    private (string Title, string Markdown)? _pendingMarkdownTextProjection;

    /// <summary>
    /// <see cref="MonitorViewModel"/> を初期化します。
    /// </summary>
    /// <param name="browserHost">ブラウザホストサービス。</param>
    /// <param name="fileDialogService">ファイル選択ダイアログサービス。</param>
    /// <param name="clipboardService">クリップボードサービス。</param>
    /// <param name="settings">モニター設定。</param>
    /// <param name="sendToChat">取得情報や JS 実行結果を会議室入力欄へ送るコールバック（任意）。</param>
    /// <param name="attachFileToChat">スクリーンショット等のファイルを会議室へ添付するコールバック（任意）。</param>
    /// <param name="openFileExternally">ローカルファイルを外部エディタで開くコールバック（任意・テスト差し替え用）。</param>
    public MonitorViewModel(
        IBrowserHostService browserHost,
        IFileDialogService fileDialogService,
        IClipboardService clipboardService,
        MonitorSettings settings,
        Action<string>? sendToChat = null,
        Action<string>? attachFileToChat = null,
        Action<string>? openFileExternally = null)
    {
        _browserHost = browserHost ?? throw new ArgumentNullException(nameof(browserHost));
        _fileDialogService = fileDialogService ?? throw new ArgumentNullException(nameof(fileDialogService));
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _sendToChat = sendToChat;
        _attachFileToChat = attachFileToChat;
        _openFileExternally = openFileExternally ?? DefaultOpenFileExternally;
        _uiContext = SynchronizationContext.Current;

        _browserHost.NavigationCompleted += OnBrowserNavigationCompleted;

        var initialChannel = CreateChannelState();
        initialChannel.IsActive = true;
        initialChannel.StatusMessage = _statusMessage;
        Channels.Add(initialChannel);
        _activeChannel = initialChannel;

        OpenAddressCommand = new AsyncRelayCommand(OpenAddressAsync, CanOperateBrowser);
        OpenFileCommand = new AsyncRelayCommand(OpenFileAsync, CanOperateBrowser);
        OpenInEditorCommand = new RelayCommand(OpenInEditor, CanOpenInEditor);
        AddChannelCommand = new AsyncRelayCommand(AddChannelAsync, () => !_disposed);
        CaptureShareCommand = new AsyncRelayCommand(CaptureShareAsync, () => CanOperateBrowser() && GuardStatus != ShareGuardStatus.LockedByPassword);
        CopySharedOutputCommand = new RelayCommand(CopySharedOutput, () => !string.IsNullOrWhiteSpace(SharedOutputText));
        SendShareToChatCommand = new AsyncRelayCommand(SendShareToChatAsync, CanSendShareToChat);
        AttachScreenshotToChatCommand = new AsyncRelayCommand(AttachScreenshotToChatAsync, CanAttachScreenshotToChat);
        ExecuteScriptCommand = new AsyncRelayCommand(ExecuteScriptAsync, CanOperateBrowser);
        SendScriptResultToChatCommand = new RelayCommand(SendScriptResultToChat, CanSendScriptResultToChat);
        ToggleConsoleCommand = new RelayCommand(() => IsConsoleVisible = !IsConsoleVisible);
    }

    /// <summary>開いているチャンネル一覧を取得します。</summary>
    public ObservableCollection<MonitorChannelState> Channels { get; } = new();

    /// <summary>現在選択中のチャンネルを取得します。</summary>
    public MonitorChannelState ActiveChannel
    {
        get => _activeChannel;
        private set => Set(ref _activeChannel, value);
    }

    /// <summary>チャンネルを閉じられるかどうか（最後の 1 チャンネルは閉じない）を取得します。</summary>
    public bool CanCloseChannel => Channels.Count > 1;

    /// <summary>アドレスバーの入力文字列を取得または設定します。</summary>
    public string AddressInput
    {
        get => _addressInput;
        set => Set(ref _addressInput, value);
    }

    /// <summary>共有ガードの状態を取得します。</summary>
    public ShareGuardStatus GuardStatus
    {
        get => _guardStatus;
        private set
        {
            if (Set(ref _guardStatus, value))
            {
                Raise(nameof(StatusBadgeText));
                Raise(nameof(IsShareLocked));
                CaptureShareCommand.RaiseCanExecuteChanged();
                SendShareToChatCommand.RaiseCanExecuteChanged();
                AttachScreenshotToChatCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>JS 作成用の HTML 部品ヒントを共有時に含めるかどうかを取得または設定します。</summary>
    public bool IncludeDomHints
    {
        get => _includeDomHints;
        set => Set(ref _includeDomHints, value);
    }

    /// <summary>右側の操作コンソールを表示するかどうかを取得または設定します。</summary>
    public bool IsConsoleVisible
    {
        get => _isConsoleVisible;
        set => Set(ref _isConsoleVisible, value);
    }

    /// <summary>まだページを開いていない待機状態かどうかを取得します。</summary>
    public bool IsStandby
    {
        get => _isStandby;
        private set
        {
            if (Set(ref _isStandby, value))
            {
                OpenInEditorCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>ステータスバッジに表示する短いラベルを取得します。</summary>
    public string StatusBadgeText => GuardStatus switch
    {
        ShareGuardStatus.Unlocked => "共有可能",
        ShareGuardStatus.LockedByPassword => "ロック中（パスワード欄検知）",
        _ => "未読込"
    };

    /// <summary>パスワード欄検知により共有がロックされているかどうかを取得します。</summary>
    public bool IsShareLocked => GuardStatus == ShareGuardStatus.LockedByPassword;

    /// <summary>アクセス不可（外部オリジン・sandbox 等）の iframe が検知されているかどうかを取得します。</summary>
    public bool HasInaccessibleIframe
    {
        get => _hasInaccessibleIframe;
        private set => Set(ref _hasInaccessibleIframe, value);
    }

    /// <summary>共有情報出力欄のテキストを取得または設定します。</summary>
    public string SharedOutputText
    {
        get => _sharedOutputText;
        set
        {
            if (Set(ref _sharedOutputText, value))
            {
                CopySharedOutputCommand.RaiseCanExecuteChanged();
                SendShareToChatCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>JS 入力欄のコードを取得または設定します。</summary>
    public string ScriptInput
    {
        get => _scriptInput;
        set => Set(ref _scriptInput, value);
    }

    /// <summary>JS 実行結果欄のテキストを取得または設定します。</summary>
    public string ScriptOutputText
    {
        get => _scriptOutputText;
        set
        {
            if (Set(ref _scriptOutputText, value))
            {
                SendScriptResultToChatCommand.RaiseCanExecuteChanged();
            }
        }
    }

    /// <summary>画面下部のステータスバーに表示するメッセージを取得します。</summary>
    public string StatusMessage
    {
        get => _statusMessage;
        private set => Set(ref _statusMessage, value);
    }

    /// <summary>ブラウザが初期化済みかどうかを取得します。</summary>
    public bool IsBrowserInitialized
    {
        get => _isBrowserInitialized;
        private set
        {
            if (Set(ref _isBrowserInitialized, value))
            {
                RefreshCommandStates();
            }
        }
    }

    /// <summary>処理中かどうかを取得します。</summary>
    public bool IsBusy
    {
        get => _isBusy;
        private set
        {
            if (Set(ref _isBusy, value))
            {
                RefreshCommandStates();
            }
        }
    }

    /// <summary>アドレスバーの URL / パスを開くコマンド。</summary>
    public AsyncRelayCommand OpenAddressCommand { get; }

    /// <summary>ファイル選択ダイアログからローカルファイルを開くコマンド。</summary>
    public AsyncRelayCommand OpenFileCommand { get; }

    /// <summary>表示中のローカルファイルを外部エディタで開くコマンド。</summary>
    public RelayCommand OpenInEditorCommand { get; }

    /// <summary>新しいチャンネルを追加して切り替えるコマンド。</summary>
    public AsyncRelayCommand AddChannelCommand { get; }

    /// <summary>画面情報をオンデマンド取得して共有欄・クリップボードへ出力するコマンド。</summary>
    public AsyncRelayCommand CaptureShareCommand { get; }

    /// <summary>共有欄のテキストをクリップボードへ再コピーするコマンド。</summary>
    public RelayCommand CopySharedOutputCommand { get; }

    /// <summary>画面情報を .md ファイルとスクリーンショットに保存して会議室へ添付するコマンド。</summary>
    public AsyncRelayCommand SendShareToChatCommand { get; }

    /// <summary>画面スクリーンショットを撮影してアクティブな会議室へ添付するコマンド。</summary>
    public AsyncRelayCommand AttachScreenshotToChatCommand { get; }

    /// <summary>右側の操作コンソールを表示/非表示に切り替えるコマンド。</summary>
    public RelayCommand ToggleConsoleCommand { get; }

    /// <summary>入力された JavaScript を人間承認で実行するコマンド。</summary>
    public AsyncRelayCommand ExecuteScriptCommand { get; }

    /// <summary>JS 実行結果を会議室の入力欄へ送るコマンド。</summary>
    public RelayCommand SendScriptResultToChatCommand { get; }

    /// <summary>
    /// ブラウザコントロールを専用プロファイルフォルダで初期化します。
    /// </summary>
    /// <param name="webViewControl">WebView2 コントロールインスタンス。</param>
    public async Task InitializeBrowserAsync(object webViewControl)
    {
        try
        {
            var userDataFolder = _settings.ResolveUserDataFolder();
            await _browserHost.InitializeAsync(webViewControl, userDataFolder);
            if (_disposed)
            {
                return;
            }

            IsBrowserInitialized = true;
            StatusMessage = $"準備完了（プロファイル: {userDataFolder}）";
            if (_pendingMarkdownTextProjection is { } pending)
            {
                _pendingMarkdownTextProjection = null;
                await ProjectMarkdownTextCoreAsync(pending.Title, pending.Markdown);
            }
        }
        catch (Exception ex)
        {
            if (_disposed)
            {
                return;
            }

            IsBrowserInitialized = false;
            GuardStatus = ShareGuardStatus.Unavailable;
            StatusMessage = $"WebView2 の初期化に失敗しました: {ex.Message}";
        }
    }

    /// <summary>
    /// アドレスバーの入力を解決してページを開きます。
    /// </summary>
    public async Task OpenAddressAsync()
    {
        if (!CanOperateBrowser())
        {
            return;
        }

        var resolved = InputTargetResolver.Resolve(AddressInput);
        if (!resolved.IsValid)
        {
            StatusMessage = resolved.ErrorMessage ?? "入力が不正です。";
            return;
        }

        await NavigateToTargetAsync(resolved);
    }

    /// <summary>
    /// ファイル選択ダイアログを開き、選択されたローカルファイルを表示します。
    /// </summary>
    public async Task OpenFileAsync()
    {
        if (!CanOperateBrowser())
        {
            return;
        }

        var selectedPath = _fileDialogService.OpenDocumentFile();
        if (string.IsNullOrWhiteSpace(selectedPath))
        {
            return;
        }

        AddressInput = selectedPath;
        var resolved = InputTargetResolver.Resolve(selectedPath);
        if (!resolved.IsValid)
        {
            StatusMessage = resolved.ErrorMessage ?? "ファイルの読み込みに失敗しました。";
            return;
        }

        await NavigateToTargetAsync(resolved);
    }

    /// <summary>
    /// 画面情報をオンデマンド取得します。取得直前に必ずパスワード欄の再検査を行います。
    /// </summary>
    public async Task CaptureShareAsync()
    {
        if (!CanOperateBrowser())
        {
            return;
        }

        IsBusy = true;
        var inspectionVersion = Volatile.Read(ref _inspectionVersion);
        try
        {
            var snapshot = await InspectWithCanonicalContextAsync();
            if (_disposed)
            {
                return;
            }

            if (inspectionVersion != Volatile.Read(ref _inspectionVersion))
            {
                StatusMessage = "検査中にページが切り替わったため、画面情報の取得を中断しました。";
                return;
            }

            HasInaccessibleIframe = snapshot.HasInaccessibleIframe;

            if (snapshot.HasPasswordInput)
            {
                GuardStatus = ShareGuardStatus.LockedByPassword;
                SharedOutputText = ShareTextFormatter.Format(snapshot);
                StatusMessage = "パスワード入力欄が検知されたため、画面共有をロックしました。";
                return;
            }

            GuardStatus = ShareGuardStatus.Unlocked;
            var formatted = ShareTextFormatter.Format(snapshot);
            SharedOutputText = formatted;

            try
            {
                _clipboardService.SetText(formatted);
                StatusMessage = snapshot.HasInaccessibleIframe
                    ? "画面情報を取得し、クリップボードへコピーしました（※外部/制限付き iframe は検査対象外です）。"
                    : "画面情報を取得し、クリップボードへコピーしました。";
            }
            catch (Exception ex)
            {
                StatusMessage = $"画面情報は取得しましたが、クリップボードへのコピーに失敗しました: {ex.Message}";
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                StatusMessage = $"画面情報の取得に失敗しました: {ex.Message}";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 入力された JavaScript を実行します（パスワード欄検知時でも人間承認で実行可能）。
    /// </summary>
    public async Task ExecuteScriptAsync()
    {
        if (!CanOperateBrowser())
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(ScriptInput))
        {
            ScriptOutputText = "実行する JavaScript を入力してください。";
            StatusMessage = "スクリプトが空のため実行をスキップしました。";
            return;
        }

        IsBusy = true;
        try
        {
            var result = await _browserHost.ExecuteScriptAsync(ScriptInput);
            if (_disposed)
            {
                return;
            }

            if (result.IsSuccess)
            {
                ScriptOutputText = result.FormattedResult;
                StatusMessage = "JavaScript を実行しました。";
            }
            else
            {
                ScriptOutputText = $"エラー: {result.ErrorMessage}";
                StatusMessage = "JavaScript の実行でエラーが発生しました。";
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                ScriptOutputText = $"エラー: {ex.Message}";
                StatusMessage = $"JavaScript の実行に失敗しました: {ex.Message}";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async Task NavigateToTargetAsync(ResolvedTarget target, bool preserveChannelOutputs = false)
    {
        IsBusy = true;
        Interlocked.Increment(ref _inspectionVersion);
        if (!preserveChannelOutputs)
        {
            SharedOutputText = string.Empty;
            ScriptOutputText = string.Empty;
        }
        try
        {
            if (target.Kind is TargetKind.LocalMarkdown or TargetKind.LocalHtml)
            {
                var maxBytes = GetMaxLocalFileSizeBytes();
                var fileInfo = new FileInfo(target.SourcePathOrUrl);
                if (fileInfo.Exists && fileInfo.Length > maxBytes)
                {
                    StopMarkdownWatcher();
                    _currentTarget = null;
                    _isAwaitingMarkdownInitialNavigation = false;
                    GuardStatus = ShareGuardStatus.Unavailable;
                    HasInaccessibleIframe = false;
                    var maxMb = maxBytes / (1024d * 1024d);
                    StatusMessage = $"ファイルサイズが上限（{maxMb:0.##} MB）を超えているため読み込めません。";
                    ActiveChannel.CurrentTarget = null;
                    ActiveChannel.UpdateTitleFromTarget();
                    OpenInEditorCommand.RaiseCanExecuteChanged();
                    return;
                }
            }

            if (target.Kind == TargetKind.LocalMarkdown)
            {
                var markdown = await File.ReadAllTextAsync(target.SourcePathOrUrl);
                var html = MarkdownHtmlConverter.ConvertToHtml(markdown, target.DisplayTitle);
                if (_disposed)
                {
                    return;
                }

                _currentTarget = target;
                _isAwaitingMarkdownInitialNavigation = true;
                _navigatingChannel = ActiveChannel;
                IsStandby = false;
                GuardStatus = ShareGuardStatus.Unavailable;
                HasInaccessibleIframe = false;
                AddressInput = target.SourcePathOrUrl;
                ActiveChannel.AddressInput = target.SourcePathOrUrl;
                ActiveChannel.CurrentTarget = target;
                ActiveChannel.InlineTitle = null;
                ActiveChannel.InlineMarkdownHtml = null;
                ActiveChannel.IsStandby = false;
                ActiveChannel.UpdateTitleFromTarget();
                StartMarkdownWatcher(target.SourcePathOrUrl);
                OpenInEditorCommand.RaiseCanExecuteChanged();
                await _browserHost.NavigateToHtmlAsync(html);
                if (!_disposed)
                {
                    StatusMessage = $"Markdown を変換して表示しました: {target.DisplayTitle}";
                }
            }
            else
            {
                StopMarkdownWatcher();
                _currentTarget = target;
                _isAwaitingMarkdownInitialNavigation = false;
                _navigatingChannel = ActiveChannel;
                IsStandby = false;
                GuardStatus = ShareGuardStatus.Unavailable;
                HasInaccessibleIframe = false;
                AddressInput = target.SourcePathOrUrl;
                ActiveChannel.AddressInput = target.SourcePathOrUrl;
                ActiveChannel.CurrentTarget = target;
                ActiveChannel.InlineTitle = null;
                ActiveChannel.InlineMarkdownHtml = null;
                ActiveChannel.IsStandby = false;
                ActiveChannel.UpdateTitleFromTarget();
                OpenInEditorCommand.RaiseCanExecuteChanged();
                await _browserHost.NavigateAsync(target.Uri!);
                if (!_disposed)
                {
                    StatusMessage = $"読み込み中: {target.SourcePathOrUrl}";
                }
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                StopMarkdownWatcher();
                _currentTarget = null;
                _isAwaitingMarkdownInitialNavigation = false;
                GuardStatus = ShareGuardStatus.Unavailable;
                HasInaccessibleIframe = false;
                ActiveChannel.CurrentTarget = null;
                ActiveChannel.UpdateTitleFromTarget();
                OpenInEditorCommand.RaiseCanExecuteChanged();
                StatusMessage = $"表示に失敗しました: {ex.Message}";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private async void OnBrowserNavigationCompleted(object? sender, bool isSuccess)
    {
        if (_disposed)
        {
            return;
        }

        if (_navigatingChannel is not null && !ReferenceEquals(_navigatingChannel, ActiveChannel))
        {
            return;
        }

        var inspectionVersion = Interlocked.Increment(ref _inspectionVersion);

        if (!isSuccess)
        {
            if (!_isAwaitingMarkdownInitialNavigation)
            {
                StopMarkdownWatcher();
                _currentTarget = null;
                ActiveChannel.CurrentTarget = null;
                ActiveChannel.UpdateTitleFromTarget();
                OpenInEditorCommand.RaiseCanExecuteChanged();
            }

            GuardStatus = ShareGuardStatus.Unavailable;
            HasInaccessibleIframe = false;
            StatusMessage = "ページの読み込みに失敗しました。";
            return;
        }

        if (_isAwaitingMarkdownInitialNavigation && IsMarkdownDocumentUrl(_browserHost.CurrentUrl))
        {
            _isAwaitingMarkdownInitialNavigation = false;
        }
        else if (_currentTarget?.Kind == TargetKind.LocalMarkdown)
        {
            _isAwaitingMarkdownInitialNavigation = false;
            StopMarkdownWatcher();
            _currentTarget = null;
            ActiveChannel.CurrentTarget = null;
            ActiveChannel.UpdateTitleFromTarget();
            OpenInEditorCommand.RaiseCanExecuteChanged();
        }
        else
        {
            _isAwaitingMarkdownInitialNavigation = false;
            if (!string.IsNullOrWhiteSpace(_browserHost.CurrentUrl)
                && !IsMarkdownDocumentUrl(_browserHost.CurrentUrl))
            {
                var updated = InputTargetResolver.Resolve(_browserHost.CurrentUrl);
                if (updated.IsValid)
                {
                    _currentTarget = updated;
                    ActiveChannel.CurrentTarget = updated;
                    ActiveChannel.UpdateTitleFromTarget();
                }
            }
            OpenInEditorCommand.RaiseCanExecuteChanged();
        }

        try
        {
            var snapshot = await InspectWithCanonicalContextAsync();
            if (_disposed || inspectionVersion != Volatile.Read(ref _inspectionVersion))
            {
                return;
            }

            HasInaccessibleIframe = snapshot.HasInaccessibleIframe;

            if (snapshot.HasPasswordInput)
            {
                GuardStatus = ShareGuardStatus.LockedByPassword;
                StatusMessage = "パスワード入力欄を検知しました（共有ロック中）。";
            }
            else
            {
                GuardStatus = ShareGuardStatus.Unlocked;
                StatusMessage = snapshot.HasInaccessibleIframe
                    ? $"表示完了（共有可能・外部 iframe あり）: {snapshot.Title}"
                    : $"表示完了（共有可能）: {snapshot.Title}";
            }
        }
        catch (Exception ex)
        {
            if (_disposed || inspectionVersion != Volatile.Read(ref _inspectionVersion))
            {
                return;
            }

            GuardStatus = ShareGuardStatus.Unavailable;
            HasInaccessibleIframe = false;
            StatusMessage = $"画面状態の検査に失敗しました: {ex.Message}";
        }
    }

    private Task<PageShareSnapshot> InspectWithCanonicalContextAsync()
    {
        // Markdown 等 NavigateToString 表示時は WebView2 側の URL が about:blank になるため正本で補完
        var overrideUrl = _currentTarget?.Kind == TargetKind.LocalMarkdown
            ? _currentTarget.SourcePathOrUrl
            : null;
        var overrideTitle = _currentTarget?.Kind == TargetKind.LocalMarkdown
            ? _currentTarget.DisplayTitle
            : null;

        return _browserHost.InspectPageAsync(
            _settings.MaxVisibleTextLength,
            overrideUrl,
            overrideTitle,
            IncludeDomHints);
    }

    private void CopySharedOutput()
    {
        if (string.IsNullOrWhiteSpace(SharedOutputText))
        {
            return;
        }

        try
        {
            _clipboardService.SetText(SharedOutputText);
            StatusMessage = "共有テキストをクリップボードへコピーしました。";
        }
        catch (Exception ex)
        {
            StatusMessage = $"クリップボードへのコピーに失敗しました: {ex.Message}";
        }
    }

    /// <summary>
    /// 取得済みの画面情報（.md）と表示中画面のスクリーンショット（.png）を
    /// まとめてアクティブな会議室へ添付します。
    /// </summary>
    public async Task SendShareToChatAsync()
    {
        if (!CanSendShareToChat())
        {
            return;
        }

        IsBusy = true;
        try
        {
            var sharesDir = Path.Combine(Path.GetTempPath(), "NamakeMonitorTemp", "monitor-shares");
            Directory.CreateDirectory(sharesDir);
            var stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss_fff");
            var mdPath = Path.Combine(sharesDir, $"monitor_share_{stamp}.md");
            await File.WriteAllTextAsync(mdPath, SharedOutputText);
            if (_disposed)
            {
                return;
            }

            _attachFileToChat!(mdPath);

            try
            {
                var pngBytes = await _browserHost.CapturePreviewPngAsync();
                if (_disposed)
                {
                    return;
                }

                if (pngBytes.Length > 0)
                {
                    var pngPath = Path.Combine(sharesDir, $"monitor_share_{stamp}.png");
                    await File.WriteAllBytesAsync(pngPath, pngBytes);
                    if (_disposed)
                    {
                        return;
                    }

                    _attachFileToChat!(pngPath);
                    StatusMessage = $"画面情報(.md)とスクショ(.png)を会議へ添付しました: {Path.GetFileName(mdPath)}";
                }
                else
                {
                    StatusMessage = $"画面情報(.md)を会議へ添付しました（スクショは空のため省略）: {Path.GetFileName(mdPath)}";
                }
            }
            catch (Exception ex)
            {
                if (!_disposed)
                {
                    StatusMessage = $"画面情報(.md)は添付しましたが、スクショ撮影に失敗しました: {ex.Message}";
                }
            }
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                StatusMessage = $"会議への添付に失敗しました: {ex.Message}";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// 表示中の画面を PNG 撮影し、アクティブな会議室へ添付します。
    /// </summary>
    public async Task AttachScreenshotToChatAsync()
    {
        if (!CanAttachScreenshotToChat())
        {
            return;
        }

        IsBusy = true;
        try
        {
            var pngBytes = await _browserHost.CapturePreviewPngAsync();
            if (_disposed)
            {
                return;
            }

            if (pngBytes.Length == 0)
            {
                StatusMessage = "スクリーンショットの取得結果が空でした。";
                return;
            }

            var shotsDir = Path.Combine(Path.GetTempPath(), "NamakeMonitorTemp", "monitor-shots");
            Directory.CreateDirectory(shotsDir);
            var filePath = Path.Combine(shotsDir, $"monitor_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");
            await File.WriteAllBytesAsync(filePath, pngBytes);
            if (_disposed)
            {
                return;
            }

            _attachFileToChat!(filePath);
            StatusMessage = $"スクリーンショットを会議へ添付しました: {Path.GetFileName(filePath)}";
        }
        catch (Exception ex)
        {
            if (!_disposed)
            {
                StatusMessage = $"スクリーンショットの添付に失敗しました: {ex.Message}";
            }
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void SendScriptResultToChat()
    {
        if (!CanSendScriptResultToChat())
        {
            return;
        }

        var message = $"[モニター JS 実行結果]\n{ScriptOutputText}";
        _sendToChat!(message);
        StatusMessage = "JS 実行結果を会議室の入力欄へ送りました。";
    }

    private bool CanSendShareToChat() =>
        !_disposed
        && IsBrowserInitialized
        && !IsBusy
        && _attachFileToChat is not null
        && !string.IsNullOrWhiteSpace(SharedOutputText)
        && GuardStatus == ShareGuardStatus.Unlocked;

    private bool CanAttachScreenshotToChat() =>
        !_disposed
        && IsBrowserInitialized
        && !IsBusy
        && _attachFileToChat is not null
        && GuardStatus == ShareGuardStatus.Unlocked;

    private bool CanSendScriptResultToChat() =>
        !_disposed
        && _sendToChat is not null
        && !string.IsNullOrWhiteSpace(ScriptOutputText);

    private bool CanOpenInEditor() =>
        !_disposed
        && !IsStandby
        && _currentTarget is { Kind: TargetKind.LocalMarkdown or TargetKind.LocalHtml }
        && File.Exists(_currentTarget.SourcePathOrUrl);

    private void OpenInEditor()
    {
        if (!CanOpenInEditor())
        {
            return;
        }

        try
        {
            _openFileExternally(_currentTarget!.SourcePathOrUrl);
            StatusMessage = $"外部エディタで開きました: {_currentTarget.DisplayTitle}";
        }
        catch (Exception ex)
        {
            StatusMessage = $"外部エディタでの起動に失敗しました: {ex.Message}";
        }
    }

    private static void DefaultOpenFileExternally(string fullPath)
    {
        Process.Start(new ProcessStartInfo(fullPath)
        {
            UseShellExecute = true
        });
    }

    /// <summary>
    /// 新しいチャンネルを追加して切り替えます。
    /// </summary>
    public async Task<MonitorChannelState> AddChannelAsync()
    {
        var channel = CreateChannelState();
        Channels.Add(channel);
        NotifyChannelCountChanged();
        await SwitchToChannelAsync(channel);
        return channel;
    }

    /// <summary>
    /// 指定されたチャンネルへ切り替えます。
    /// </summary>
    /// <param name="channel">切り替え先チャンネル。</param>
    public Task SelectChannelAsync(MonitorChannelState channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (!Channels.Contains(channel))
        {
            return Task.CompletedTask;
        }

        return SwitchToChannelAsync(channel);
    }

    /// <summary>
    /// 指定されたチャンネルを閉じます（最後の 1 チャンネルは閉じません）。
    /// </summary>
    /// <param name="channel">閉じるチャンネル。</param>
    public async Task CloseChannelAsync(MonitorChannelState channel)
    {
        ArgumentNullException.ThrowIfNull(channel);
        if (_disposed || Channels.Count <= 1)
        {
            return;
        }

        var index = Channels.IndexOf(channel);
        if (index < 0)
        {
            return;
        }

        var wasActive = ReferenceEquals(channel, ActiveChannel);
        if (wasActive)
        {
            var nextIndex = index > 0 ? index - 1 : 1;
            var nextChannel = Channels[nextIndex];
            await SwitchToChannelAsync(nextChannel);
        }

        if (_disposed || Channels.Count <= 1 || !Channels.Contains(channel))
        {
            return;
        }

        Channels.Remove(channel);
        NotifyChannelCountChanged();
    }

    /// <summary>
    /// 会議中の AI 発言から検出されたローカル Markdown を、安全境界（作業フォルダ配下）を検証した上でモニターへ投影します。
    /// </summary>
    /// <param name="markdownFilePath">投影対象のローカル .md ファイルパス。</param>
    /// <param name="allowedRootDir">許可される作業フォルダ（会議室の WorkDir）。</param>
    /// <returns>安全境界を満たして投影を実行した場合は true。</returns>
    public async Task<bool> ProjectMarkdownFromMeetingAsync(string markdownFilePath, string? allowedRootDir)
    {
        if (_disposed || !IsBrowserInitialized)
        {
            return false;
        }

        var resolved = InputTargetResolver.ResolveForAutoProjection(markdownFilePath, allowedRootDir);
        if (!resolved.IsValid)
        {
            return false;
        }

        SaveStateToChannel(ActiveChannel);

        // 1. 同じ正規化パスを表示中のチャンネルがあればそこを再利用・更新
        var existing = Channels.FirstOrDefault(c =>
            c.CurrentTarget?.Kind == TargetKind.LocalMarkdown
            && string.Equals(c.CurrentTarget.SourcePathOrUrl, resolved.SourcePathOrUrl, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            if (!ReferenceEquals(existing, ActiveChannel))
            {
                await SwitchToChannelCoreAsync(existing, reloadBrowser: false);
            }

            AddressInput = resolved.SourcePathOrUrl;
            await NavigateToTargetAsync(resolved);
            return true;
        }

        // 2. 待機中チャンネル（アクティブ優先）があれば再利用、なければ新規追加
        var standby = ActiveChannel.IsStandby
            ? ActiveChannel
            : Channels.FirstOrDefault(c => c.IsStandby);
        if (standby is not null)
        {
            if (!ReferenceEquals(standby, ActiveChannel))
            {
                await SwitchToChannelCoreAsync(standby, reloadBrowser: false);
            }
        }
        else
        {
            var newChannel = CreateChannelState();
            Channels.Add(newChannel);
            NotifyChannelCountChanged();
            await SwitchToChannelCoreAsync(newChannel, reloadBrowser: false);
        }

        AddressInput = resolved.SourcePathOrUrl;
        await NavigateToTargetAsync(resolved);
        return true;
    }

    /// <summary>
    /// ローカル .md ファイルを作成せず、Markdown 文字列をそのままモニターへ投影します。
    /// ブラウザ初期化前に呼ばれた場合は初期化完了後に自動投影します。
    /// </summary>
    /// <param name="title">チャンネル見出しおよび HTML タイトル。</param>
    /// <param name="markdown">表示する Markdown 本文。</param>
    /// <returns>投影を受け付けた場合は true。</returns>
    public async Task<bool> ProjectMarkdownTextAsync(string title, string markdown)
    {
        if (_disposed || string.IsNullOrWhiteSpace(markdown))
        {
            return false;
        }

        var safeTitle = string.IsNullOrWhiteSpace(title) ? "会議メモ" : title.Trim();
        if (!IsBrowserInitialized)
        {
            _pendingMarkdownTextProjection = (safeTitle, markdown);
            return true;
        }

        return await ProjectMarkdownTextCoreAsync(safeTitle, markdown);
    }

    private async Task<bool> ProjectMarkdownTextCoreAsync(string title, string markdown)
    {
        if (_disposed || !IsBrowserInitialized || string.IsNullOrWhiteSpace(markdown))
        {
            return false;
        }

        SaveStateToChannel(ActiveChannel);

        var standby = ActiveChannel.IsStandby
            ? ActiveChannel
            : Channels.FirstOrDefault(c => c.IsStandby);
        if (standby is not null)
        {
            if (!ReferenceEquals(standby, ActiveChannel))
            {
                await SwitchToChannelCoreAsync(standby, reloadBrowser: false);
            }
        }
        else
        {
            var newChannel = CreateChannelState();
            Channels.Add(newChannel);
            NotifyChannelCountChanged();
            await SwitchToChannelCoreAsync(newChannel, reloadBrowser: false);
        }

        if (_disposed)
        {
            return false;
        }

        StopMarkdownWatcher();
        var html = MarkdownHtmlConverter.ConvertToHtml(markdown, title);
        _currentTarget = null;
        _isAwaitingMarkdownInitialNavigation = false;
        _navigatingChannel = ActiveChannel;
        IsStandby = false;
        GuardStatus = ShareGuardStatus.Unavailable;
        HasInaccessibleIframe = false;
        AddressInput = title;
        ActiveChannel.AddressInput = title;
        ActiveChannel.CurrentTarget = null;
        ActiveChannel.InlineTitle = title;
        ActiveChannel.InlineMarkdownHtml = html;
        ActiveChannel.IsStandby = false;
        ActiveChannel.UpdateTitleFromTarget();
        OpenInEditorCommand.RaiseCanExecuteChanged();
        await _browserHost.NavigateToHtmlAsync(html);
        if (!_disposed)
        {
            StatusMessage = $"発言をモニターに表示しました: {title}";
        }

        return true;
    }

    private MonitorChannelState CreateChannelState()
    {
        MonitorChannelState? state = null;
        var selectCmd = new AsyncRelayCommand(() => SelectChannelAsync(state!), () => !_disposed);
        var closeCmd = new AsyncRelayCommand(() => CloseChannelAsync(state!), () => !_disposed && CanCloseChannel);
        state = new MonitorChannelState(_nextChannelNumber++, selectCmd, closeCmd);
        return state;
    }

    private void NotifyChannelCountChanged()
    {
        Raise(nameof(CanCloseChannel));
        foreach (var channel in Channels)
        {
            if (channel.CloseCommand is AsyncRelayCommand closeCmd)
            {
                closeCmd.RaiseCanExecuteChanged();
            }
        }
    }

    private Task SwitchToChannelAsync(MonitorChannelState targetChannel) =>
        SwitchToChannelCoreAsync(targetChannel, reloadBrowser: true);

    private async Task SwitchToChannelCoreAsync(MonitorChannelState targetChannel, bool reloadBrowser)
    {
        if (_disposed || ReferenceEquals(targetChannel, ActiveChannel))
        {
            return;
        }

        SaveStateToChannel(ActiveChannel);
        Interlocked.Increment(ref _inspectionVersion);
        StopMarkdownWatcher();

        ActiveChannel.IsActive = false;
        ActiveChannel = targetChannel;
        ActiveChannel.IsActive = true;
        RestoreStateFromChannel(targetChannel);
        RefreshCommandStates();

        if (reloadBrowser && !targetChannel.IsStandby && IsBrowserInitialized)
        {
            if (targetChannel.CurrentTarget is not null)
            {
                await NavigateToTargetAsync(targetChannel.CurrentTarget, preserveChannelOutputs: true);
            }
            else if (!string.IsNullOrEmpty(targetChannel.InlineMarkdownHtml))
            {
                _navigatingChannel = targetChannel;
                await _browserHost.NavigateToHtmlAsync(targetChannel.InlineMarkdownHtml);
            }
        }
    }

    private void SaveStateToChannel(MonitorChannelState channel)
    {
        channel.AddressInput = AddressInput;
        channel.CurrentTarget = _currentTarget;
        channel.IsStandby = IsStandby;
        channel.GuardStatus = GuardStatus;
        channel.HasInaccessibleIframe = HasInaccessibleIframe;
        channel.SharedOutputText = SharedOutputText;
        channel.ScriptInput = ScriptInput;
        channel.ScriptOutputText = ScriptOutputText;
        channel.StatusMessage = StatusMessage;
        channel.UpdateTitleFromTarget();
    }

    private void RestoreStateFromChannel(MonitorChannelState channel)
    {
        AddressInput = channel.AddressInput;
        _currentTarget = channel.CurrentTarget;
        IsStandby = channel.IsStandby;
        GuardStatus = channel.GuardStatus;
        HasInaccessibleIframe = channel.HasInaccessibleIframe;
        SharedOutputText = channel.SharedOutputText;
        ScriptInput = channel.ScriptInput;
        ScriptOutputText = channel.ScriptOutputText;
        StatusMessage = channel.StatusMessage;
    }

    private void StartMarkdownWatcher(string fullPath)
    {
        StopMarkdownWatcher();

        var dir = Path.GetDirectoryName(fullPath);
        var fileName = Path.GetFileName(fullPath);
        if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(fileName) || !Directory.Exists(dir))
        {
            return;
        }

        try
        {
            var watcher = new FileSystemWatcher(dir, fileName)
            {
                NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.CreationTime,
                IncludeSubdirectories = false
            };

            FileSystemEventHandler onChanged = (_, _) => ScheduleMarkdownReload(fullPath);
            RenamedEventHandler onRenamed = (_, e) =>
            {
                if (string.Equals(e.FullPath, fullPath, StringComparison.OrdinalIgnoreCase))
                {
                    ScheduleMarkdownReload(fullPath);
                }
            };

            watcher.Changed += onChanged;
            watcher.Created += onChanged;
            watcher.Renamed += onRenamed;
            watcher.EnableRaisingEvents = true;

            lock (_watcherSync)
            {
                if (_disposed)
                {
                    watcher.Dispose();
                    return;
                }

                _markdownWatcher = watcher;
            }
        }
        catch
        {
            // 監視開始に失敗しても手動表示自体は継続する
        }
    }

    private void StopMarkdownWatcher()
    {
        lock (_watcherSync)
        {
            if (_reloadDebounceCts is not null)
            {
                _reloadDebounceCts.Cancel();
                _reloadDebounceCts.Dispose();
                _reloadDebounceCts = null;
            }

            if (_markdownWatcher is not null)
            {
                _markdownWatcher.EnableRaisingEvents = false;
                _markdownWatcher.Dispose();
                _markdownWatcher = null;
            }
        }
    }

    private void ScheduleMarkdownReload(string fullPath)
    {
        CancellationToken token;
        lock (_watcherSync)
        {
            if (_disposed)
            {
                return;
            }

            _reloadDebounceCts?.Cancel();
            _reloadDebounceCts?.Dispose();
            _reloadDebounceCts = new CancellationTokenSource();
            token = _reloadDebounceCts.Token;
        }

        var debounceMs = _settings.MarkdownReloadDebounceMs > 0
            ? _settings.MarkdownReloadDebounceMs
            : MonitorSettings.DefaultMarkdownReloadDebounceMs;
        var retryCount = _settings.MarkdownReloadRetryCount > 0
            ? _settings.MarkdownReloadRetryCount
            : MonitorSettings.DefaultMarkdownReloadRetryCount;
        var retryDelayMs = _settings.MarkdownReloadRetryDelayMs > 0
            ? _settings.MarkdownReloadRetryDelayMs
            : MonitorSettings.DefaultMarkdownReloadRetryDelayMs;

        var maxBytes = GetMaxLocalFileSizeBytes();

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(debounceMs, token).ConfigureAwait(false);
                var markdown = await ReadFileWithRetryAsync(fullPath, maxBytes, retryCount, retryDelayMs, token).ConfigureAwait(false);
                if (markdown is null || token.IsCancellationRequested || _disposed)
                {
                    return;
                }

                await DispatchToUiAsync(() => ReloadActiveMarkdownIfMatchingAsync(fullPath, markdown)).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // デバウンスキャンセルは正常系
            }
            catch
            {
                // バックグラウンド監視の想定外例外でアプリを落とさない
            }
        }, token);
    }

    private long GetMaxLocalFileSizeBytes() =>
        _settings.MaxLocalFileSizeBytes > 0
            ? _settings.MaxLocalFileSizeBytes
            : MonitorSettings.DefaultMaxLocalFileSizeBytes;

    private static async Task<string?> ReadFileWithRetryAsync(
        string fullPath,
        long maxLocalFileSizeBytes,
        int retryCount,
        int retryDelayMs,
        CancellationToken token)
    {
        for (var attempt = 0; attempt <= retryCount; attempt++)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                var info = new FileInfo(fullPath);
                if (!info.Exists || info.Length > maxLocalFileSizeBytes)
                {
                    return null;
                }

                return await File.ReadAllTextAsync(fullPath, token).ConfigureAwait(false);
            }
            catch (IOException) when (attempt < retryCount)
            {
                await Task.Delay(retryDelayMs, token).ConfigureAwait(false);
            }
        }

        return null;
    }

    private Task DispatchToUiAsync(Func<Task> action)
    {
        if (_uiContext is null || ReferenceEquals(SynchronizationContext.Current, _uiContext))
        {
            return action();
        }

        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _uiContext.Post(async _ =>
        {
            try
            {
                await action().ConfigureAwait(false);
                tcs.TrySetResult();
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
        }, null);
        return tcs.Task;
    }

    private async Task ReloadActiveMarkdownIfMatchingAsync(string fullPath, string markdown)
    {
        if (_disposed
            || !IsBrowserInitialized
            || _currentTarget?.Kind != TargetKind.LocalMarkdown
            || !string.Equals(_currentTarget.SourcePathOrUrl, fullPath, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        var html = MarkdownHtmlConverter.ConvertToHtml(markdown, _currentTarget.DisplayTitle);
        _isAwaitingMarkdownInitialNavigation = true;
        Interlocked.Increment(ref _inspectionVersion);
        await _browserHost.NavigateToHtmlAsync(html);
        if (!_disposed)
        {
            StatusMessage = $"Markdown を自動再読込しました: {_currentTarget.DisplayTitle}";
        }
    }

    private bool CanOperateBrowser() => !_disposed && IsBrowserInitialized && !IsBusy;

    private static bool IsMarkdownDocumentUrl(string? currentUrl) =>
        string.IsNullOrWhiteSpace(currentUrl)
        || string.Equals(currentUrl, "about:blank", StringComparison.OrdinalIgnoreCase)
        || currentUrl.StartsWith("data:text/html", StringComparison.OrdinalIgnoreCase);

    private void RefreshCommandStates()
    {
        OpenAddressCommand.RaiseCanExecuteChanged();
        OpenFileCommand.RaiseCanExecuteChanged();
        OpenInEditorCommand.RaiseCanExecuteChanged();
        AddChannelCommand.RaiseCanExecuteChanged();
        CaptureShareCommand.RaiseCanExecuteChanged();
        SendShareToChatCommand.RaiseCanExecuteChanged();
        AttachScreenshotToChatCommand.RaiseCanExecuteChanged();
        ExecuteScriptCommand.RaiseCanExecuteChanged();
        SendScriptResultToChatCommand.RaiseCanExecuteChanged();
    }

    /// <inheritdoc />
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        Interlocked.Increment(ref _inspectionVersion);
        StopMarkdownWatcher();
        _browserHost.NavigationCompleted -= OnBrowserNavigationCompleted;
        if (_browserHost is IDisposable disposableHost)
        {
            disposableHost.Dispose();
        }
        RefreshCommandStates();
        foreach (var channel in Channels)
        {
            if (channel.SelectCommand is AsyncRelayCommand selectCmd) selectCmd.RaiseCanExecuteChanged();
            if (channel.CloseCommand is AsyncRelayCommand closeCmd) closeCmd.RaiseCanExecuteChanged();
        }
    }
}
