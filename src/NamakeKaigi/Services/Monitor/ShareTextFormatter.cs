using System.Text;
using NamakeKaigi.Models;

namespace NamakeKaigi.Services.Monitor;

/// <summary>
/// <see cref="PageShareSnapshot"/> を人間・AI が読みやすい共有テキスト形式に整形します。
/// </summary>
public static class ShareTextFormatter
{
    /// <summary>
    /// 画面情報スナップショットを共有用テキストへ整形します。
    /// パスワード欄が検知されている場合は本文を含めず警告メッセージを返します。
    /// </summary>
    /// <param name="snapshot">取得されたスナップショット。</param>
    /// <returns>整形された共有テキスト。</returns>
    public static string Format(PageShareSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        if (snapshot.HasPasswordInput)
        {
            return "【共有ロック】パスワード入力欄が検知されたため、画面テキストの取得を遮断しました。";
        }

        var sb = new StringBuilder();
        sb.AppendLine($"タイトル: {(string.IsNullOrWhiteSpace(snapshot.Title) ? "(無題)" : snapshot.Title)}");
        sb.AppendLine($"URL/パス: {(string.IsNullOrWhiteSpace(snapshot.Url) ? "(不明)" : snapshot.Url)}");
        sb.AppendLine($"取得日時: {snapshot.CapturedAt.ToLocalTime():yyyy-MM-dd HH:mm:ss}");

        if (snapshot.IsTruncated)
        {
            sb.AppendLine($"文字数: {snapshot.VisibleTextExcerpt.Length} / {snapshot.OriginalTextLength} 文字（上限により抜粋）");
        }
        else
        {
            sb.AppendLine($"文字数: {snapshot.OriginalTextLength} 文字");
        }

        sb.AppendLine("--- 本文抜粋 ---");
        sb.Append(string.IsNullOrWhiteSpace(snapshot.VisibleTextExcerpt)
            ? "(可視テキストはありません)"
            : snapshot.VisibleTextExcerpt);

        if (!string.IsNullOrWhiteSpace(snapshot.DomStructureExcerpt))
        {
            sb.AppendLine();
            sb.AppendLine("--- HTML部品ヒント（抜粋） ---");
            sb.Append(snapshot.DomStructureExcerpt);
        }

        return sb.ToString();
    }
}
