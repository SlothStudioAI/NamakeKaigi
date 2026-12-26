namespace NamakeKaigi.Services.Monitor;

/// <summary>
/// クリップボード操作を抽象化するインターフェース。
/// </summary>
public interface IClipboardService
{
    /// <summary>
    /// 指定されたテキストをクリップボードへ設定します。
    /// </summary>
    /// <param name="text">コピーするテキスト。</param>
    void SetText(string text);
}
