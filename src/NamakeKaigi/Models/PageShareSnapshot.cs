namespace NamakeKaigi.Models;

/// <summary>
/// オンデマンド共有のために取得した画面情報のスナップショットを表します。
/// </summary>
public sealed record PageShareSnapshot(
    string Url,
    string Title,
    string VisibleTextExcerpt,
    bool IsTruncated,
    int OriginalTextLength,
    bool HasPasswordInput,
    DateTimeOffset CapturedAt,
    bool HasInaccessibleIframe = false,
    string DomStructureExcerpt = "");
