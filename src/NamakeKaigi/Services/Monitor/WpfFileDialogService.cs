using Microsoft.Win32;

namespace NamakeKaigi.Services.Monitor;

/// <summary>
/// WPF の <see cref="OpenFileDialog"/> を用いたファイル選択ダイアログサービス。
/// </summary>
public sealed class WpfFileDialogService : IFileDialogService
{
    /// <inheritdoc />
    public string? OpenDocumentFile()
    {
        var dialog = new OpenFileDialog
        {
            Title = "表示するファイルを選択",
            Filter = "対応ファイル (*.html;*.htm;*.md)|*.html;*.htm;*.md|HTML ファイル (*.html;*.htm)|*.html;*.htm|Markdown ファイル (*.md)|*.md|すべてのファイル (*.*)|*.*",
            CheckFileExists = true
        };

        return dialog.ShowDialog() == true ? dialog.FileName : null;
    }
}
