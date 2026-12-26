namespace NamakeKaigi.Models;

/// <summary>
/// 画面情報のオンデマンド共有における安全ガード状態を表します。
/// </summary>
public enum ShareGuardStatus
{
    /// <summary>ページ未読込または検査未実施・エラー状態。</summary>
    Unavailable,

    /// <summary>パスワード入力欄が検知されず、共有可能な状態。</summary>
    Unlocked,

    /// <summary>パスワード入力欄が検知されたため、共有がロックされた状態。</summary>
    LockedByPassword
}
