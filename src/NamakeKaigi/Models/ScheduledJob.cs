namespace NamakeKaigi.Models;

/// <summary>定期実行する予約1件(時刻になったら、新しい会議室で、決まった相手にプロンプトを送る)。</summary>
/// <param name="Id">予約の識別名(履歴に残す。重複しない短い英数字)</param>
/// <param name="Name">画面に出す名前(会議室の名前にもなる)</param>
/// <param name="Cron">実行する時刻のcron式(分 時 日 月 曜日。例: 0 0,2 * * *)</param>
/// <param name="Agent">送る相手の識別名(claude / gemini / chappy)</param>
/// <param name="Level">任せる段階(read=読むだけ / partial=一部できる・書き換えできる / full=何でもできる)</param>
/// <param name="Prompt">送る本文(普段チャットに打つ文と同じ)</param>
/// <param name="Enabled">動かすか(falseなら時刻になっても動かない)</param>
/// <param name="Model">使うモデル。省略(null)=ふだんの設定のまま / 空文字=指定なし(CLIの既定) / モデル名=そのモデル。この予約の会議室だけで使い、ふだんの設定は書き換えない</param>
/// <param name="Group">グループ名(一連の流れをまとめる。省略時は未分類)</param>
/// <param name="NextJobId">この予約が成功したあとに続けて動かす次の予約の識別名(省略時は連鎖しない)</param>
/// <param name="DelayMinutes">次の予約を動かすまでの待機分数(0ならすぐ)</param>
/// <param name="RequireApproval">trueのとき、完了後に人の確認(HITL)を待ってから次の予約へ進む</param>
/// <param name="SubAgentName">名簿から選んだサブエージェント名(性格。省略時はなし)</param>
/// <param name="InstructionPath">指示書Markdownのパス(作業フォルダ相対または絶対パス。省略時はなし)</param>
public sealed record ScheduledJob(string Id, string Name, string Cron, string Agent, string Level, string Prompt,
    bool Enabled = true, string? Model = null,
    string? Group = null, string? NextJobId = null, int DelayMinutes = 0, bool RequireApproval = false,
    string? SubAgentName = null, string? InstructionPath = null);

/// <summary>グループ(輪)の中の1工程(同じタスクを複数回入れることもできる)。</summary>
/// <param name="JobId">動かす予約(タスク部品)の識別名</param>
/// <param name="DelayMinutes">この工程が終わってから次へ進むまでの待機分数</param>
/// <param name="RequireApproval">完了後に人の確認(HITL)を待つならtrue</param>
/// <param name="Enabled">この工程を実行対象にするならtrue(falseなら今回スキップ)</param>
public sealed record ScheduleGroupStep(string JobId, int DelayMinutes = 0, bool RequireApproval = false, bool Enabled = true);

/// <summary>グループ単位の自動実行設定(開始時刻・開始タスク・ON/OFF・工程の輪のレシピ・共通お題・共有ボード)。</summary>
/// <param name="Name">グループ名</param>
/// <param name="Cron">グループを開始するcron式(空なら手動スタートのみ)</param>
/// <param name="StartJobId">開始時に最初に動かす予約の識別名</param>
/// <param name="Enabled">このグループの自動開始が有効ならtrue</param>
/// <param name="Steps">輪を構成する工程の並び順(省略時は各予約の Group / NextJobId から補完)</param>
/// <param name="Topic">このグループ(輪)で取り組む今回のお題・ゴール(全工程のプロンプト先頭に注入)</param>
/// <param name="SharedBoardPath">グループ全員が参照・更新する共有ボード(.md)のファイルパス</param>
public sealed record ScheduleGroupConfig(string Name, string Cron, string? StartJobId, bool Enabled = true,
    IReadOnlyList<ScheduleGroupStep>? Steps = null, string? Topic = null, string? SharedBoardPath = null);

/// <summary>予約の保存ファイル(schedule.json)の中身。</summary>
/// <param name="Jobs">予約の一覧</param>
/// <param name="TickSec">時刻を見に行く間隔(秒)</param>
/// <param name="GraceMinutes">予定の時刻から、この分数までの遅れなら実行する(それより遅れたら見送る。スリープ明けなど)</param>
/// <param name="HistoryFile">実行の記録(1行1件のJSON)を書くファイルのパス(省略時は schedule.json と同じ場所の schedule-history.jsonl)</param>
/// <param name="Groups">グループごとの開始設定</param>
public sealed record ScheduleFile(IReadOnlyList<ScheduledJob> Jobs, int TickSec = 30, int GraceMinutes = 5,
    string? HistoryFile = null, IReadOnlyList<ScheduleGroupConfig>? Groups = null)
{
    /// <summary>予約が1件もない状態。</summary>
    public static ScheduleFile Empty => new(Array.Empty<ScheduledJob>());
}

/// <summary>予約1回ぶんの実行結果(履歴に1行で残す)。</summary>
/// <param name="JobId">予約の識別名</param>
/// <param name="JobName">予約の名前</param>
/// <param name="ScheduledAt">予定の時刻(手動の「今すぐ実行」ならその時刻)</param>
/// <param name="StartedAt">実際に始めた時刻</param>
/// <param name="FinishedAt">終わった時刻</param>
/// <param name="Result">結果(ok=返答が届いた / error=エラーだった / skipped=見送った)</param>
/// <param name="Note">補足(エラーの内容、見送った理由など)</param>
/// <param name="Manual">手動の「今すぐ実行」ならtrue</param>
/// <param name="LogPath">その会議のログのパス(開ければ、何を話したか分かる。見送りなら空)</param>
/// <param name="GroupName">グループ名(グループ実行でないときはnull)</param>
/// <param name="GroupRunId">同一グループ実行セッションを識別するID(工程目次の切り分け用)</param>
public sealed record ScheduleRunRecord(string JobId, string JobName, DateTime ScheduledAt, DateTime StartedAt,
    DateTime FinishedAt, string Result, string Note, bool Manual, string LogPath,
    string? GroupName = null, string? GroupRunId = null)
{
    /// <summary>画面に出す結果の言葉(履歴ファイルには書かない)。</summary>
    [System.Text.Json.Serialization.JsonIgnore]
    public string ResultLabel => Result switch
    {
        Ok => "✔ 返答あり",
        Error => "✖ エラー",
        _ => "– 見送り",
    };

    /// <summary>結果: 返答が届いた。</summary>
    public const string Ok = "ok";

    /// <summary>結果: エラーだった。</summary>
    public const string Error = "error";

    /// <summary>結果: 見送った。</summary>
    public const string Skipped = "skipped";
}
