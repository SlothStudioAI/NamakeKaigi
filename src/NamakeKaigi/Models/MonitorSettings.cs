using System.IO;

namespace NamakeKaigi.Models;

/// <summary>
/// モニター機能の設定値を保持します。
/// </summary>
public sealed class MonitorSettings
{
    /// <summary>
    /// 可視テキスト抜粋の既定上限文字数。
    /// </summary>
    public const int DefaultMaxVisibleTextLength = 4000;

    /// <summary>
    /// ローカルファイル読み込みの既定上限サイズ（5 MB）。
    /// </summary>
    public const long DefaultMaxLocalFileSizeBytes = 5 * 1024 * 1024;

    /// <summary>
    /// ローカル Markdown 自動リロード時のデバウンス待機時間（ミリ秒）の既定値。
    /// </summary>
    public const int DefaultMarkdownReloadDebounceMs = 250;

    /// <summary>
    /// ローカル Markdown 自動リロード時のファイル読み込みリトライ回数の既定値。
    /// </summary>
    public const int DefaultMarkdownReloadRetryCount = 3;

    /// <summary>
    /// ローカル Markdown 自動リロード時のファイル読み込みリトライ間隔（ミリ秒）の既定値。
    /// </summary>
    public const int DefaultMarkdownReloadRetryDelayMs = 100;

    /// <summary>
    /// モニター機能を有効にするかどうか(既定はfalse。trueにするとタイトルバーと吹き出しにボタンが出る)。
    /// </summary>
    public bool Enabled { get; set; } = false;

    /// <summary>
    /// 共有時に抜粋する可視テキストの最大文字数を取得または設定します。
    /// </summary>
    public int MaxVisibleTextLength { get; set; } = DefaultMaxVisibleTextLength;

    /// <summary>
    /// ローカルファイル読み込みの最大サイズ（バイト）を取得または設定します。
    /// </summary>
    public long MaxLocalFileSizeBytes { get; set; } = DefaultMaxLocalFileSizeBytes;

    /// <summary>
    /// ローカル Markdown 自動リロード時のデバウンス待機時間（ミリ秒）を取得または設定します。
    /// </summary>
    public int MarkdownReloadDebounceMs { get; set; } = DefaultMarkdownReloadDebounceMs;

    /// <summary>
    /// ローカル Markdown 自動リロード時のファイル読み込みリトライ回数を取得または設定します。
    /// </summary>
    public int MarkdownReloadRetryCount { get; set; } = DefaultMarkdownReloadRetryCount;

    /// <summary>
    /// ローカル Markdown 自動リロード時のファイル読み込みリトライ間隔（ミリ秒）を取得または設定します。
    /// </summary>
    public int MarkdownReloadRetryDelayMs { get; set; } = DefaultMarkdownReloadRetryDelayMs;

    /// <summary>
    /// WebView2 の専用プロファイルフォルダパス（空の場合は既定の LocalAppData 配下を使用）を取得または設定します。
    /// </summary>
    public string UserDataFolderPath { get; set; } = string.Empty;

    /// <summary>
    /// 実際に使用する WebView2 の UserDataFolder パスを解決して返します。
    /// </summary>
    /// <returns>プロファイル格納先ディレクトリのフルパス。</returns>
    public string ResolveUserDataFolder()
    {
        if (!string.IsNullOrWhiteSpace(UserDataFolderPath))
        {
            return Environment.ExpandEnvironmentVariables(UserDataFolderPath.Trim());
        }

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "NamakeKaigi", "MonitorWebView2");
    }
}
