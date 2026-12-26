namespace NamakeKaigi.Services.Remote;

/// <summary>スマホに見せる発言1件。</summary>
/// <param name="Index">一覧での通し番号</param>
/// <param name="Speaker">話した人の識別名(user / claude / gemini / chappy)</param>
/// <param name="Name">表示名</param>
/// <param name="Time">時刻(HH:mm)</param>
/// <param name="Text">本文</param>
/// <param name="IsUser">ユーザーの発言か</param>
/// <param name="IsError">エラーの知らせか</param>
/// <param name="Streaming">返答の途中か</param>
/// <param name="Status">返答途中の作業の様子(なければ空)</param>
public sealed record RemoteMessage(
    int Index, string Speaker, string Name, string Time, string Text,
    bool IsUser, bool IsError, bool Streaming, string Status);

/// <summary>スマホに見せる会議室タブ1件。</summary>
/// <param name="Index">タブの並び順(0始まり)</param>
/// <param name="Title">会議室の名前</param>
/// <param name="IsCurrent">現在選ばれている部屋か</param>
/// <param name="IsBusy">AIが返答中か</param>
public sealed record RemoteRoomInfo(int Index, string Title, bool IsCurrent, bool IsBusy);

/// <summary>スマホに見せる、いまの会議室の状態。</summary>
/// <param name="Room">会議室の名前</param>
/// <param name="Busy">AIが返答中か</param>
/// <param name="Messages">発言(古い順)</param>
/// <param name="Rooms">開いている会議室タブ一覧(任意)</param>
/// <param name="AllowRoomSwitch">会議室切り替えが有効ならtrue</param>
/// <param name="AllowFileUpload">ファイル送信が有効ならtrue</param>
public sealed record RemoteSnapshot(
    string Room,
    bool Busy,
    IReadOnlyList<RemoteMessage> Messages,
    IReadOnlyList<RemoteRoomInfo>? Rooms = null,
    bool AllowRoomSwitch = false,
    bool AllowFileUpload = false);

/// <summary>リモートのサーバーが、会議(アプリ本体)を操作するための窓口。画面のスレッドへの受け渡しは、実装側が行う。</summary>
public interface IRemoteHost
{
    /// <summary>いまの会議室の状態を返す。</summary>
    /// <param name="maxMessages">返す発言の最大件数(新しい順に数える)</param>
    Task<RemoteSnapshot> GetSnapshotAsync(int maxMessages);

    /// <summary>いまの会議室へ発言を送る(返答の完了は待たない)。</summary>
    /// <param name="text">発言の本文</param>
    /// <returns>送れたらtrue</returns>
    Task<bool> SendAsync(string text);

    /// <summary>表示する会議室を切り替える。</summary>
    /// <param name="index">タブの並び順(0始まり)</param>
    /// <returns>切り替えられたらtrue</returns>
    Task<bool> SwitchRoomAsync(int index) => Task.FromResult(false);

    /// <summary>ファイル添付つきで発言を送る(返答の完了は待たない)。</summary>
    /// <param name="text">発言の本文(空可)</param>
    /// <param name="filePaths">保存済み一時ファイルのパス一覧</param>
    /// <returns>送れたらtrue</returns>
    Task<bool> SendWithFilesAsync(string text, IReadOnlyList<string> filePaths) => Task.FromResult(false);
}
