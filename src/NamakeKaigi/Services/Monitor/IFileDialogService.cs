namespace NamakeKaigi.Services.Monitor;

/// <summary>
/// ファイル選択ダイアログ操作を抽象化するインターフェース。
/// </summary>
public interface IFileDialogService
{
    /// <summary>
    /// HTML / Markdown ファイルを選択するダイアログを表示します。
    /// </summary>
    /// <returns>選択されたファイルパス。キャンセル時は <c>null</c>。</returns>
    string? OpenDocumentFile();
}
