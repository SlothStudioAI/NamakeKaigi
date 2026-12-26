using System.IO;
using System.Text.RegularExpressions;
using NamakeKaigi.Models;

namespace NamakeKaigi.Services.Monitor;

/// <summary>
/// アドレスバーやダイアログから渡された入力文字列（URL またはローカルファイルパス）を解決します。
/// </summary>
public static class InputTargetResolver
{
    private static readonly HashSet<string> SupportedHtmlExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".html",
        ".htm"
    };

    private static readonly HashSet<string> SupportedMarkdownExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".md"
    };

    private static readonly Regex LineAnchorSuffix = new(
        @"#L\d+(?:-L?\d+)?$",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex MarkdownCandidatePattern = new(
        @"`([^`\r\n]+?\.md(?:#L\d+(?:-L?\d+)?)?)`"
        + @"|\[[^\]]*\]\(([^)\r\n]+?\.md(?:#L\d+(?:-L?\d+)?)?)\)"
        + @"|""([^""\r\n]+?\.md(?:#L\d+(?:-L?\d+)?)?)"""
        + @"|(?<![A-Za-z0-9])([A-Za-z]:[\\/][^\s""'<>|*?`（）「」、。,;\r\n]*?\.md(?:#L\d+(?:-L?\d+)?)?)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// AI の発言テキストから、ローカル Markdown (.md) パス候補を出現順に抽出します（重複排除）。
    /// </summary>
    /// <param name="text">AI の発言本文。</param>
    /// <returns>抽出されたパス候補一覧。</returns>
    public static IReadOnlyList<string> ExtractLocalMarkdownCandidates(string? text)
    {
        var results = new List<string>();
        if (string.IsNullOrWhiteSpace(text))
        {
            return results;
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in MarkdownCandidatePattern.Matches(text))
        {
            string? raw = null;
            for (var i = 1; i < match.Groups.Count; i++)
            {
                if (match.Groups[i].Success)
                {
                    raw = match.Groups[i].Value;
                    break;
                }
            }

            if (string.IsNullOrWhiteSpace(raw))
            {
                continue;
            }

            var candidate = LineAnchorSuffix.Replace(raw.Trim(), string.Empty);
            if (string.IsNullOrWhiteSpace(candidate))
            {
                continue;
            }

            if (seen.Add(candidate))
            {
                results.Add(candidate);
            }
        }

        return results;
    }

    /// <summary>
    /// 会議中の自動投影向けに、許可ルート配下の実在するローカル Markdown (.md) のみを厳格に許可します。
    /// 外部 URL (http/https/file/javascript 等)、HTML、UNC パス、許可ルート外のパスはすべて遮断します。
    /// </summary>
    /// <param name="rawInput">抽出されたパス文字列。</param>
    /// <param name="allowedRootDir">許可されるルートディレクトリ（会議室の WorkDir）。</param>
    /// <param name="fileExists">ファイル存在確認デリゲート（単体テスト用・省略時は <see cref="File.Exists(string?)"/>）。</param>
    /// <returns>解決結果の <see cref="ResolvedTarget"/>。</returns>
    public static ResolvedTarget ResolveForAutoProjection(
        string? rawInput,
        string? allowedRootDir,
        Func<string, bool>? fileExists = null)
    {
        if (string.IsNullOrWhiteSpace(allowedRootDir))
        {
            return ResolvedTarget.Failure("自動投影の許可ルート（作業フォルダ）が設定されていません。");
        }

        var trimmed = TrimSurroundingQuotes(rawInput);
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return ResolvedTarget.Failure("自動投影対象のパスが空です。");
        }

        trimmed = LineAnchorSuffix.Replace(trimmed, string.Empty);

        // http/https/file/javascript 等すべての URI スキームを無条件遮断
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase) ||
            HasUnsupportedUriScheme(trimmed))
        {
            return ResolvedTarget.Failure("外部 URL や URI スキームは自動投影できません。");
        }

        if (IsUncPath(trimmed))
        {
            return ResolvedTarget.Failure("ネットワークパス（UNC パス）は自動投影できません。");
        }

        if (HasInvalidWindowsPathCharacters(trimmed))
        {
            return ResolvedTarget.Failure($"パスに使用できない文字が含まれています: {trimmed}");
        }

        string fullPath;
        string normalizedRoot;
        try
        {
            if (!Path.IsPathFullyQualified(trimmed))
            {
                return ResolvedTarget.Failure("相対パス（ドライブ相対パス含む）は自動投影できません。");
            }

            fullPath = Path.GetFullPath(trimmed);
            normalizedRoot = Path.GetFullPath(allowedRootDir.Trim());
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ResolvedTarget.Failure($"パスの形式が正しくありません: {trimmed}");
        }

        if (IsUncPath(fullPath) || HasInvalidWindowsPathCharacters(fullPath))
        {
            return ResolvedTarget.Failure("不正なパスは自動投影できません。");
        }

        var extension = Path.GetExtension(fullPath);
        if (!SupportedMarkdownExtensions.Contains(extension))
        {
            return ResolvedTarget.Failure("自動投影できるのはローカルの .md ファイルのみです。");
        }

        if (!IsPathUnderRoot(fullPath, normalizedRoot))
        {
            return ResolvedTarget.Failure("作業フォルダ外のファイルは自動投影できません。");
        }

        var exists = fileExists ?? File.Exists;
        if (!exists(fullPath))
        {
            return ResolvedTarget.Failure($"ファイルが見つかりません: {fullPath}");
        }

        var resolvedUri = new Uri(fullPath);
        var fileName = Path.GetFileName(fullPath);
        return ResolvedTarget.Success(TargetKind.LocalMarkdown, resolvedUri, fullPath, fileName);
    }

    private static bool IsPathUnderRoot(string fullPath, string normalizedRoot)
    {
        var rootWithSep = normalizedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;
        return fullPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 入力文字列を解析し、表示対象（Web URL / ローカルHTML / ローカルMarkdown / 不正）を返します。
    /// </summary>
    /// <param name="rawInput">入力された URL またはファイルパス。</param>
    /// <param name="fileExists">ファイル存在確認デリゲート（単体テスト用・省略時は <see cref="File.Exists(string?)"/>）。</param>
    /// <returns>解決結果の <see cref="ResolvedTarget"/>。</returns>
    public static ResolvedTarget Resolve(string? rawInput, Func<string, bool>? fileExists = null)
    {
        var trimmed = TrimSurroundingQuotes(rawInput);
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return ResolvedTarget.Failure("URL またはファイルパスを入力してください。");
        }

        // HTTP / HTTPS URL 判定
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var webUri) &&
                (webUri.Scheme == Uri.UriSchemeHttp || webUri.Scheme == Uri.UriSchemeHttps))
            {
                return ResolvedTarget.Success(
                    TargetKind.WebUrl,
                    webUri,
                    webUri.AbsoluteUri,
                    webUri.Host);
            }

            return ResolvedTarget.Failure($"URL の形式が正しくありません: {trimmed}");
        }

        // file:// URI が入力された場合はローカルパスへ変換して以降の判定に流す
        var candidatePath = trimmed;
        if (trimmed.StartsWith("file://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var fileUri) && fileUri.IsFile)
            {
                if (fileUri.IsUnc)
                {
                    return ResolvedTarget.Failure("ネットワークパス（UNC パス）には対応していません。");
                }

                candidatePath = fileUri.LocalPath;
            }
            else
            {
                return ResolvedTarget.Failure($"file URI の形式が正しくありません: {trimmed}");
            }
        }

        if (IsUncPath(candidatePath))
        {
            return ResolvedTarget.Failure("ネットワークパス（UNC パス）には対応していません。");
        }

        // その他のスキーム（javascript:, ftp: 等）は未対応として弾く
        if (HasUnsupportedUriScheme(candidatePath))
        {
            return ResolvedTarget.Failure($"対応していないスキームです（http / https / ローカルファイルのみ対応）: {trimmed}");
        }

        if (HasInvalidWindowsPathCharacters(candidatePath))
        {
            return ResolvedTarget.Failure($"パスに使用できない文字が含まれています: {trimmed}");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(candidatePath);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return ResolvedTarget.Failure($"パスの形式が正しくありません: {trimmed}");
        }

        if (IsUncPath(fullPath))
        {
            return ResolvedTarget.Failure("ネットワークパス（UNC パス）には対応していません。");
        }

        if (HasInvalidWindowsPathCharacters(fullPath))
        {
            return ResolvedTarget.Failure($"パスに使用できない文字が含まれています: {trimmed}");
        }

        var extension = Path.GetExtension(fullPath);
        TargetKind kind;
        if (SupportedHtmlExtensions.Contains(extension))
        {
            kind = TargetKind.LocalHtml;
        }
        else if (SupportedMarkdownExtensions.Contains(extension))
        {
            kind = TargetKind.LocalMarkdown;
        }
        else
        {
            return ResolvedTarget.Failure("対応していないファイル形式です（.html / .htm / .md のみ対応）。");
        }

        var exists = fileExists ?? File.Exists;
        if (!exists(fullPath))
        {
            return ResolvedTarget.Failure($"ファイルが見つかりません: {fullPath}");
        }

        var resolvedUri = new Uri(fullPath);
        var fileName = Path.GetFileName(fullPath);
        return ResolvedTarget.Success(kind, resolvedUri, fullPath, fileName);
    }

    /// <summary>
    /// 前後の空白およびエクスプローラー「パスのコピー」由来のダブルクォートを除去します。
    /// </summary>
    private static string TrimSurroundingQuotes(string? input)
    {
        if (string.IsNullOrWhiteSpace(input))
        {
            return string.Empty;
        }

        var s = input.Trim();
        if (s.Length >= 2 && s.StartsWith('"') && s.EndsWith('"'))
        {
            s = s[1..^1].Trim();
        }

        return s;
    }

    /// <summary>
    /// Windows ドライブレター以外の URI スキーム（例: ftp://, javascript:）が含まれるかを判定します。
    /// </summary>
    private static bool HasUnsupportedUriScheme(string value)
    {
        var colonIndex = value.IndexOf(':');
        if (colonIndex <= 1)
        {
            return false;
        }

        var schemePart = value[..colonIndex];
        return schemePart.All(c => char.IsLetterOrDigit(c) || c is '+' or '-' or '.');
    }

    /// <summary>
    /// UNC パス（\\server\share や //server/share）かどうかを判定します。
    /// </summary>
    private static bool IsUncPath(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal))
        {
            return true;
        }

        return Uri.TryCreate(path, UriKind.Absolute, out var uri) && uri.IsUnc;
    }

    /// <summary>
    /// Windows パスで禁止されている文字（&lt;, &gt;, &quot;, |, ?, *, 制御文字など）が含まれるかを判定します。
    /// </summary>
    private static bool HasInvalidWindowsPathCharacters(string path)
    {
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return true;
        }

        var invalidFileNameChars = Path.GetInvalidFileNameChars();
        var root = Path.GetPathRoot(path);
        var relativePart = !string.IsNullOrEmpty(root) && path.StartsWith(root, StringComparison.Ordinal)
            ? path[root.Length..]
            : path;

        foreach (var ch in relativePart)
        {
            if (ch == Path.DirectorySeparatorChar || ch == Path.AltDirectorySeparatorChar)
            {
                continue;
            }

            if (Array.IndexOf(invalidFileNameChars, ch) >= 0)
            {
                return true;
            }
        }

        return false;
    }
}
