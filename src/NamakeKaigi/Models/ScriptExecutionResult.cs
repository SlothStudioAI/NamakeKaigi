namespace NamakeKaigi.Models;

/// <summary>
/// 承認付き JavaScript 実行（HITL）の結果を表します。
/// </summary>
public sealed record ScriptExecutionResult(
    bool IsSuccess,
    string FormattedResult,
    string ErrorMessage)
{
    /// <summary>
    /// 実行成功時の結果を生成します。
    /// </summary>
    /// <param name="formattedResult">整形済みの戻り値テキスト。</param>
    /// <returns>成功状態の <see cref="ScriptExecutionResult"/>。</returns>
    public static ScriptExecutionResult Success(string formattedResult) =>
        new(true, formattedResult, string.Empty);

    /// <summary>
    /// 実行失敗時の結果を生成します。
    /// </summary>
    /// <param name="errorMessage">エラー内容。</param>
    /// <returns>失敗状態の <see cref="ScriptExecutionResult"/>。</returns>
    public static ScriptExecutionResult Failure(string errorMessage) =>
        new(false, string.Empty, errorMessage);
}
