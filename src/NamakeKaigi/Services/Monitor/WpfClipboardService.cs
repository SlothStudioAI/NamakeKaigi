using System.Windows;

namespace NamakeKaigi.Services.Monitor;

/// <summary>
/// WPF の <see cref="Clipboard"/> を用いたクリップボードサービス。
/// </summary>
public sealed class WpfClipboardService : IClipboardService
{
    /// <inheritdoc />
    public void SetText(string text)
    {
        Clipboard.SetText(text);
    }
}
