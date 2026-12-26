using NamakeKaigi.Models;

namespace NamakeKaigi.Services;

/// <summary>工程でそのまま使える性格プリセット。</summary>
/// <param name="Id">保存用の識別子(preset: で始まる)</param>
/// <param name="Label">画面に出す名前</param>
/// <param name="Description">1行の説明</param>
/// <param name="Rules">AIへ渡す性格・スタンスの指示</param>
public sealed record PersonalityPreset(string Id, string Label, string Description, string Rules);

/// <summary>工程でそのまま使える定番の指示書プリセット。</summary>
/// <param name="Id">保存用の識別子(preset: で始まる)</param>
/// <param name="DefaultStepName">工程名が未入力のときに自動入力する名前</param>
/// <param name="Label">画面に出す名前</param>
/// <param name="RecommendedLevelId">推奨権限(read / partial / full)</param>
/// <param name="RecommendedApproval">完了後に人の確認(HITL)を待つのがおすすめならtrue</param>
/// <param name="Body">AIへ渡す指示書本文</param>
public sealed record InstructionPreset(
    string Id,
    string DefaultStepName,
    string Label,
    string RecommendedLevelId,
    bool RecommendedApproval,
    string Body);

/// <summary>
/// 初見でもすぐ工程を組めるよう内蔵する「性格」と「定番指示書」のプリセット集。
/// </summary>
public static class StepPresets
{
    /// <summary>プリセット識別子の接頭辞。</summary>
    public const string Prefix = "preset:";

    /// <summary>性格プリセット一覧。</summary>
    public static IReadOnlyList<PersonalityPreset> Personalities { get; } = new[]
    {
        new PersonalityPreset(
            Id: "preset:careful",
            Label: "★ 性格: 細かい違和感に気づく慎重派",
            Description: "境界値・抜け漏れ・前提のズレを丁寧に見つけ、推測で断定しません",
            Rules: "あなたは細かい違和感や抜け漏れを見逃さない慎重な性格です。推測で「大丈夫」と断定せず、必ず実際のファイル・コード・ログを根拠に確認し、境界値や失敗ケースを丁寧に指摘してください。"),
        new PersonalityPreset(
            Id: "preset:organizer",
            Label: "★ 性格: 全体をシンプルにまとめる整理派",
            Description: "重複を削ぎ落とし、分かりやすい構造・手順に整理します",
            Rules: "あなたは複雑なものをシンプルに整理したがる性格です。責務の分離・重複の排除・分かりやすい命名を重視し、最小で壊れにくい構造を提案・維持してください。"),
        new PersonalityPreset(
            Id: "preset:builder",
            Label: "★ 性格: 手を動かして形にする実装派",
            Description: "既存規約に合わせて、まず動く最小の形を手堅く作ります",
            Rules: "あなたは迷わず手を動かして動く形を作る実装派です。既存のコード規約・フォルダ構成に合わせ、不要な大改造は避けて最小限の明確な変更で仕上げてください。"),
        new PersonalityPreset(
            Id: "preset:user_eye",
            Label: "★ 性格: 初めて使う人目線の突っ込み派",
            Description: "「初見で迷わないか」「説明が専門的すぎないか」を厳しく見ます",
            Rules: "あなたは初めてその画面・機能を触る一般ユーザーの視点を持つ性格です。専門用語が多すぎないか、画面の導線で迷わないか、エラー時にどうすればよいか分かるかを率直に指摘してください。"),
    };

    /// <summary>定番の指示書プリセット一覧。</summary>
    public static IReadOnlyList<InstructionPreset> Instructions { get; } = new[]
    {
        new InstructionPreset(
            Id: "preset:design",
            DefaultStepName: "設計・仕様確認",
            Label: "★ 定番: 設計・仕様確認 (推奨: 読むだけ)",
            RecommendedLevelId: PermissionLevelOption.ReadId,
            RecommendedApproval: true,
            Body: """
                  目的: 実装に入る前に、要件・対象ファイル・変更方針・確認観点を整理する。
                  やること:
                  1. 関連する既存コード・設計メモを読み、現状の仕組みを把握する。
                  2. 変更が必要な箇所・影響範囲・エッジケースを箇条書きで整理する。
                  3. 曖昧な点や選択肢がある場合は、メリット・デメリットを添えて判断ポイントを明記する。
                  注意: この工程ではコードの書き換えを行わず、方針の確定に集中する。
                  """),
        new InstructionPreset(
            Id: "preset:implement",
            DefaultStepName: "実装",
            Label: "★ 定番: 実装 (推奨: 読み書き)",
            RecommendedLevelId: PermissionLevelOption.PartialId,
            RecommendedApproval: false,
            Body: """
                  目的: 確定した設計・引き継ぎ内容に沿って、必要なコードと単体テストを実装する。
                  やること:
                  1. 既存の設計・命名規約に合わせて最小限の変更で実装する。
                  2. 変更した振る舞いを検証する単体テストを追加または更新する。
                  3. 変更したファイル・内容を簡潔にまとめて次の工程へ引き継ぐ。
                  注意: 指示された範囲外の大規模なリファクタや関係ない既存コードの変更は避ける。
                  """),
        new InstructionPreset(
            Id: "preset:review",
            DefaultStepName: "コードレビュー",
            Label: "★ 定番: コードレビュー (推奨: 読むだけ)",
            RecommendedLevelId: PermissionLevelOption.ReadId,
            RecommendedApproval: true,
            Body: """
                  目的: 実装された変更を第三者の目で検証し、不具合や設計漏れを洗い出す。
                  見るべき観点:
                  1. 仕様や要件の抜け漏れ・境界値（null / 空 / 0件 / 想定外入力）のガード。
                  2. 例外処理・リソース解放・ロックやスレッド競合の有無。
                  3. 重複ロジックや不要な複雑さがないか、テストが重要なケースを網羅しているか。
                  注意: コードは変更せず、問題点と修正案を重要度順に報告する。
                  """),
        new InstructionPreset(
            Id: "preset:test",
            DefaultStepName: "テスト・動作確認",
            Label: "★ 定番: テスト・動作確認 (推奨: 何でも)",
            RecommendedLevelId: PermissionLevelOption.FullId,
            RecommendedApproval: true,
            Body: """
                  目的: ビルドおよび自動テストを実行し、動作と品質に問題がないか実物で検証する。
                  やること:
                  1. 対象プロジェクトのビルドを実行し、警告・エラーがないか確認する。
                  2. 自動テストを実行し、全件合格（件数・失敗数・スキップ数）を確認する。
                  3. 失敗があれば原因を調査して報告し、合格であれば実測値とともに完了を報告する。
                  注意: 実行していないテストを「合格」と報告しない。
                  """),
    };

    /// <summary>識別子から性格プリセットを探す(見つからなければnull)。</summary>
    public static PersonalityPreset? FindPersonality(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null
        : Personalities.FirstOrDefault(p => string.Equals(p.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>識別子から定番指示書プリセットを探す(見つからなければnull)。</summary>
    public static InstructionPreset? FindInstruction(string? id) =>
        string.IsNullOrWhiteSpace(id) ? null
        : Instructions.FirstOrDefault(i => string.Equals(i.Id, id, StringComparison.OrdinalIgnoreCase));

    /// <summary>工程カード表示用の短いラベルを返す(プリセットなら短縮名、それ以外はファイル名等)。</summary>
    public static string ShortPersonalityLabel(string? nameOrId)
    {
        var p = FindPersonality(nameOrId);
        return p is not null ? p.Label.Replace("★ 性格: ", "") : (nameOrId ?? "");
    }

    /// <summary>工程カード表示用の短い指示書ラベルを返す。</summary>
    public static string ShortInstructionLabel(string? pathOrId)
    {
        var i = FindInstruction(pathOrId);
        return i is not null ? $"定番: {i.DefaultStepName}" : (string.IsNullOrWhiteSpace(pathOrId) ? "" : System.IO.Path.GetFileName(pathOrId));
    }
}
