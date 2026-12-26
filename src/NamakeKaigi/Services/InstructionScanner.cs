using System.IO;
using NamakeKaigi.Models;

namespace NamakeKaigi.Services;

/// <summary>指示書ファイル1件の情報。</summary>
/// <param name="Name">表示名(拡張子を除いたファイル名)</param>
/// <param name="RelativePath">作業フォルダからの相対パス(区切りは /)</param>
/// <param name="FullPath">ファイルの実パス</param>
public sealed record InstructionFile(string Name, string RelativePath, string FullPath);

/// <summary>
/// 作業フォルダ配下の指示書(*.md)の走査と、工程実行時のプロンプト合成(性格×指示書×補足指示)を担当する。
/// </summary>
public static class InstructionScanner
{
    /// <summary>作業フォルダから指示書(*.md)を探す既定のサブフォルダ。</summary>
    private static readonly string[] SubDirs =
    {
        Path.Combine(".namake", "instructions"),
        "instructions",
    };

    /// <summary>作業フォルダ配下(.namake/instructions、instructions)から指示書(*.md)を列挙する。</summary>
    /// <param name="workDir">作業フォルダ</param>
    /// <returns>見つかった指示書の一覧(表示名順)</returns>
    public static IReadOnlyList<InstructionFile> Scan(string? workDir)
    {
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(workDir))
            return Array.Empty<InstructionFile>();

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<InstructionFile>();

        foreach (var sub in SubDirs)
        {
            var dir = Path.Combine(workDir, sub);
            if (!Directory.Exists(dir)) continue;

            IEnumerable<string> files;
            try
            {
                files = Directory.EnumerateFiles(dir, "*.md", SearchOption.AllDirectories);
            }
            catch
            {
                continue;
            }

            foreach (var file in files)
            {
                var rel = Path.GetRelativePath(workDir, file).Replace('\\', '/');
                if (!seen.Add(rel)) continue;
                var name = Path.GetFileNameWithoutExtension(file);
                list.Add(new InstructionFile(name, rel, file));
            }
        }

        return list
            .OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase)
            .ThenBy(i => i.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>指定された指示書パスの本文を読み込む(見つからない・読めない場合はnull)。</summary>
    /// <param name="workDir">作業フォルダ(相対パスの基準)</param>
    /// <param name="instructionPath">作業フォルダ相対パスまたは絶対パス</param>
    /// <returns>本文(見つからない場合はnull)</returns>
    public static string? ReadBody(string? workDir, string? instructionPath)
    {
        if (string.IsNullOrWhiteSpace(instructionPath)) return null;
        var resolved = Path.IsPathRooted(instructionPath)
            ? instructionPath
            : string.IsNullOrWhiteSpace(workDir) ? null : Path.Combine(workDir, instructionPath);
        if (string.IsNullOrWhiteSpace(resolved) || !File.Exists(resolved)) return null;
        try
        {
            return File.ReadAllText(resolved).Trim();
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// 予約/工程に設定されたサブエージェント(性格)・指示書・補足指示を1つのプロンプトに合成する。
    /// サブエージェントも指示書も未指定の場合は、元の Prompt をそのまま返す。
    /// </summary>
    /// <param name="job">予約/工程</param>
    /// <param name="workDir">作業フォルダ</param>
    /// <param name="roster">名簿メンバー一覧(省略可)</param>
    /// <returns>AIへ渡す最終プロンプト</returns>
    public static string ComposePrompt(ScheduledJob job, string? workDir, IReadOnlyList<RosterMember>? roster)
    {
        var hasSubAgent = !string.IsNullOrWhiteSpace(job.SubAgentName);
        var hasInstruction = !string.IsNullOrWhiteSpace(job.InstructionPath);
        if (!hasSubAgent && !hasInstruction) return job.Prompt;

        var parts = new List<string>();

        if (hasSubAgent)
        {
            var preset = StepPresets.FindPersonality(job.SubAgentName);
            if (preset is not null)
            {
                parts.Add($"[サブエージェント性格・スタンス: {preset.Label.Replace("★ 性格: ", "")}]\n{preset.Rules}");
            }
            else
            {
                var member = roster?.FirstOrDefault(m =>
                    string.Equals(m.Name, job.SubAgentName, StringComparison.OrdinalIgnoreCase));
                if (member is not null)
                {
                    var lines = new List<string> { $"[サブエージェント性格・行動ルール: {member.DisplayName}]" };
                    if (!string.IsNullOrWhiteSpace(member.Description)) lines.Add(member.Description.Trim());
                    if (!string.IsNullOrWhiteSpace(member.Rules)) lines.Add(member.Rules.Trim());
                    parts.Add(string.Join("\n", lines));
                }
                else
                {
                    parts.Add($"[サブエージェント指定: {job.SubAgentName}]");
                }
            }
        }

        if (hasInstruction)
        {
            var instPreset = StepPresets.FindInstruction(job.InstructionPath);
            if (instPreset is not null)
            {
                parts.Add($"[指示書: {instPreset.DefaultStepName}]\n{instPreset.Body.Trim()}");
            }
            else
            {
                var body = ReadBody(workDir, job.InstructionPath);
                var fileName = Path.GetFileName(job.InstructionPath!);
                parts.Add(body is not null
                    ? $"[指示書: {fileName}]\n{body}"
                    : $"[指示書が見つかりません: {job.InstructionPath}]");
            }
        }

        if (!string.IsNullOrWhiteSpace(job.Prompt))
            parts.Add($"[工程の指示]\n{job.Prompt.Trim()}");

        return string.Join("\n\n", parts);
    }
}
