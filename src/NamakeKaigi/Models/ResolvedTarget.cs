namespace NamakeKaigi.Models;

/// <summary>
/// 解決された表示対象（URL またはローカルファイル）の情報を保持します。
/// </summary>
public sealed record ResolvedTarget(
    TargetKind Kind,
    Uri? Uri,
    string SourcePathOrUrl,
    string DisplayTitle,
    string? ErrorMessage)
{
    /// <summary>
    /// 有効な表示対象かどうかを返します。
    /// </summary>
    public bool IsValid => Kind != TargetKind.Invalid && Uri is not null;

    /// <summary>
    /// 有効な表示対象を生成します。
    /// </summary>
    /// <param name="kind">対象の種別。</param>
    /// <param name="uri">解決済みの URI。</param>
    /// <param name="sourcePathOrUrl">表示・共有用の元パスまたは URL。</param>
    /// <param name="displayTitle">表示用タイトル。</param>
    /// <returns>生成された <see cref="ResolvedTarget"/>。</returns>
    public static ResolvedTarget Success(
        TargetKind kind,
        Uri uri,
        string sourcePathOrUrl,
        string displayTitle) =>
        new(kind, uri, sourcePathOrUrl, displayTitle, null);

    /// <summary>
    /// 無効な表示対象を生成します。
    /// </summary>
    /// <param name="errorMessage">エラーメッセージ。</param>
    /// <returns>失敗状態の <see cref="ResolvedTarget"/>。</returns>
    public static ResolvedTarget Failure(string errorMessage) =>
        new(TargetKind.Invalid, null, string.Empty, string.Empty, errorMessage);
}
