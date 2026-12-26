using System.Windows.Input;
using NamakeKaigi.ViewModels;

namespace NamakeKaigi.Models;

/// <summary>
/// ナマケモニターの 1 チャンネル分の表示・共有・JS 実行状態を保持します。
/// </summary>
public sealed class MonitorChannelState : ViewModelBase
{
    private string _title;
    private bool _isActive;
    private string _addressInput = string.Empty;
    private ResolvedTarget? _currentTarget;
    private bool _isStandby = true;
    private ShareGuardStatus _guardStatus = ShareGuardStatus.Unavailable;
    private bool _hasInaccessibleIframe;
    private string _sharedOutputText = string.Empty;
    private string _scriptInput = string.Empty;
    private string _scriptOutputText = string.Empty;
    private string _statusMessage = "待機中（URL または .md / .html を指定してください）";
    private string? _inlineTitle;
    private string? _inlineMarkdownHtml;

    /// <summary>
    /// <see cref="MonitorChannelState"/> を初期化します。
    /// </summary>
    /// <param name="channelNumber">チャンネル番号（1始まり）。</param>
    /// <param name="selectCommand">このチャンネルを選択するコマンド。</param>
    /// <param name="closeCommand">このチャンネルを閉じるコマンド。</param>
    public MonitorChannelState(int channelNumber, ICommand selectCommand, ICommand closeCommand)
    {
        ChannelNumber = channelNumber;
        _title = $"{channelNumber}ch";
        SelectCommand = selectCommand ?? throw new ArgumentNullException(nameof(selectCommand));
        CloseCommand = closeCommand ?? throw new ArgumentNullException(nameof(closeCommand));
    }

    /// <summary>チャンネル番号（1始まり）を取得します。</summary>
    public int ChannelNumber { get; }

    /// <summary>このチャンネルを選択するコマンドを取得します。</summary>
    public ICommand SelectCommand { get; }

    /// <summary>このチャンネルを閉じるコマンドを取得します。</summary>
    public ICommand CloseCommand { get; }

    /// <summary>チャンネルタブに表示するタイトルを取得または設定します。</summary>
    public string Title
    {
        get => _title;
        set => Set(ref _title, value);
    }

    /// <summary>現在選択中のアクティブチャンネルかどうかを取得または設定します。</summary>
    public bool IsActive
    {
        get => _isActive;
        set => Set(ref _isActive, value);
    }

    /// <summary>アドレスバーの入力文字列を取得または設定します。</summary>
    public string AddressInput
    {
        get => _addressInput;
        set => Set(ref _addressInput, value);
    }

    /// <summary>現在表示中の解決済みターゲットを取得または設定します。</summary>
    public ResolvedTarget? CurrentTarget
    {
        get => _currentTarget;
        set => Set(ref _currentTarget, value);
    }

    /// <summary>まだページを開いていない待機状態かどうかを取得または設定します。</summary>
    public bool IsStandby
    {
        get => _isStandby;
        set => Set(ref _isStandby, value);
    }

    /// <summary>共有ガードの状態を取得または設定します。</summary>
    public ShareGuardStatus GuardStatus
    {
        get => _guardStatus;
        set => Set(ref _guardStatus, value);
    }

    /// <summary>アクセス不可の iframe が検知されているかどうかを取得または設定します。</summary>
    public bool HasInaccessibleIframe
    {
        get => _hasInaccessibleIframe;
        set => Set(ref _hasInaccessibleIframe, value);
    }

    /// <summary>共有情報出力欄のテキストを取得または設定します。</summary>
    public string SharedOutputText
    {
        get => _sharedOutputText;
        set => Set(ref _sharedOutputText, value);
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
        set => Set(ref _scriptOutputText, value);
    }

    /// <summary>このチャンネルのステータスメッセージを取得または設定します。</summary>
    public string StatusMessage
    {
        get => _statusMessage;
        set => Set(ref _statusMessage, value);
    }

    /// <summary>インメモリ Markdown 表示時のチャンネル見出し（任意）。</summary>
    public string? InlineTitle
    {
        get => _inlineTitle;
        set => Set(ref _inlineTitle, value);
    }

    /// <summary>インメモリ Markdown 表示時の変換済み HTML（チャンネル切替時の再描画用・任意）。</summary>
    public string? InlineMarkdownHtml
    {
        get => _inlineMarkdownHtml;
        set => Set(ref _inlineMarkdownHtml, value);
    }

    /// <summary>
    /// チャンネルタブの表示タイトルを現在のターゲットに合わせて更新します。
    /// </summary>
    public void UpdateTitleFromTarget()
    {
        if (CurrentTarget is not null && !string.IsNullOrWhiteSpace(CurrentTarget.DisplayTitle))
        {
            Title = $"{ChannelNumber}ch: {CurrentTarget.DisplayTitle}";
            return;
        }

        Title = !string.IsNullOrWhiteSpace(InlineTitle)
            ? $"{ChannelNumber}ch: {InlineTitle}"
            : $"{ChannelNumber}ch";
    }
}
