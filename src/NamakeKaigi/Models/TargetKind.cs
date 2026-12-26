namespace NamakeKaigi.Models;

/// <summary>
/// 入力された表示対象の種別を表します。
/// </summary>
public enum TargetKind
{
    /// <summary>HTTP / HTTPS の Web URL。</summary>
    WebUrl,

    /// <summary>ローカルの HTML ファイル（.html / .htm）。</summary>
    LocalHtml,

    /// <summary>ローカルの Markdown ファイル（.md）。</summary>
    LocalMarkdown,

    /// <summary>不正な入力または非対応の形式。</summary>
    Invalid
}
