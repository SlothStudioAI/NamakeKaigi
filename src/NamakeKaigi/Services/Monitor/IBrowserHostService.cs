using NamakeKaigi.Models;

namespace NamakeKaigi.Services.Monitor;

/// <summary>
/// ブラウザホスト（WebView2 等）の操作を抽象化するサービスインターフェース。
/// </summary>
public interface IBrowserHostService
{
    /// <summary>
    /// ブラウザの初期化が完了しているかどうかを返します。
    /// </summary>
    bool IsInitialized { get; }

    /// <summary>
    /// ブラウザが現在表示している URL を返します（未初期化時は null）。
    /// </summary>
    string? CurrentUrl { get; }

    /// <summary>
    /// ページのナビゲーションが完了したときに発生します（引数は成功したかどうか）。
    /// </summary>
    event EventHandler<bool>? NavigationCompleted;

    /// <summary>
    /// 指定された WebView コントロールとプロファイル保存先を用いてブラウザを初期化します。
    /// </summary>
    /// <param name="webViewControl">WebView2 コントロールインスタンス。</param>
    /// <param name="userDataFolder">プロファイル保存先ディレクトリパス。</param>
    Task InitializeAsync(object webViewControl, string userDataFolder);

    /// <summary>
    /// 指定された URI へ遷移します。
    /// </summary>
    /// <param name="uri">遷移先 URI。</param>
    Task NavigateAsync(Uri uri);

    /// <summary>
    /// 生成済み HTML 文字列をブラウザへ直接表示します（Markdown プレビュー等）。
    /// </summary>
    /// <param name="html">表示する HTML ドキュメント。</param>
    Task NavigateToHtmlAsync(string html);

    /// <summary>
    /// 現在のページを検査し、パスワード欄有無および可視テキスト抜粋を取得します。
    /// </summary>
    /// <param name="maxVisibleTextLength">可視テキストの最大文字数。</param>
    /// <param name="overrideUrl">表示上の正本 URL（任意）。</param>
    /// <param name="overrideTitle">表示上の正本タイトル（任意）。</param>
    /// <param name="includeDomHints">JS 作成用の HTML 部品ヒントも取得するかどうか。</param>
    /// <returns>検査結果の <see cref="PageShareSnapshot"/>。</returns>
    Task<PageShareSnapshot> InspectPageAsync(
        int maxVisibleTextLength,
        string? overrideUrl = null,
        string? overrideTitle = null,
        bool includeDomHints = false);

    /// <summary>
    /// 現在の表示領域を PNG 形式のスクリーンショットとして取得します。
    /// </summary>
    /// <returns>PNG 画像のバイト列。</returns>
    Task<byte[]> CapturePreviewPngAsync();

    /// <summary>
    /// 現在のページ上で JavaScript を実行します。
    /// </summary>
    /// <param name="script">実行する JavaScript コード。</param>
    /// <returns>実行結果の <see cref="ScriptExecutionResult"/>。</returns>
    Task<ScriptExecutionResult> ExecuteScriptAsync(string script);
}
