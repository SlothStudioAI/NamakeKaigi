using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using NamakeKaigi.Models;

namespace NamakeKaigi.Services;

/// <summary>
/// 会議の状態(meeting.json)の保存・読み込みと、log.md からの復元を行う。
/// 置き場所は「保存先/起動した時刻/会議名/」(中に log.md・meeting.json・attachments/)。
/// 古い形式「保存先/日時/」(会議フォルダが保存先の直下にある)も、そのまま読める。
/// </summary>
public static class MeetingStore
{
    /// <summary>会議フォルダの中の状態ファイル名。</summary>
    public const string StateFileName = "meeting.json";

    /// <summary>会議フォルダの中のログのファイル名。</summary>
    public const string LogFileName = "log.md";

    /// <summary>会議フォルダの中の要約ファイル名。</summary>
    public const string SummaryFileName = "summary.md";

    /// <summary>古い会議を整理するアーカイブフォルダ名。</summary>
    public const string ArchiveDirName = "_archive";

    private const string TimestampFormat = "yyyyMMdd_HHmmss";

    private static readonly UTF8Encoding Utf8 = new(false);
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    // "## ユーザー → ジェミリー (12:31:00)" または "## Claude (12:30:09)"
    private static readonly Regex HeadingRegex = new(
        @"^##\s+(?<who>[^\s(→]+)(?:\s*→\s*(?<targets>[^\s(]+))?\s*\((?<time>\d{2}:\d{2}:\d{2})\)\s*$",
        RegexOptions.Compiled);

    /// <summary>会議の状態を、状態ファイルに保存する(会議フォルダがなければ作る)。</summary>
    /// <param name="statePath">状態ファイルのパス(MarkdownLogWriter.StatePath)</param>
    /// <param name="state">保存する会議状態</param>
    public static void SaveState(string statePath, MeetingState state)
    {
        var dir = Path.GetDirectoryName(statePath);
        if (string.IsNullOrEmpty(dir)) return;
        Directory.CreateDirectory(dir);
        var json = JsonSerializer.Serialize(state, JsonOptions);
        File.WriteAllText(statePath, json, Utf8);
    }

    /// <summary>名前が日時(yyyyMMdd_HHmmss)の形ならtrue。</summary>
    /// <param name="text">フォルダ名など</param>
    public static bool IsStamp(string? text) =>
        text is not null &&
        DateTime.TryParseExact(text, TimestampFormat, CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>そのフォルダが会議フォルダ(log.md か meeting.json がある)ならtrue。</summary>
    /// <param name="dir">フォルダのパス</param>
    public static bool IsMeetingFolder(string dir) =>
        File.Exists(Path.Combine(dir, LogFileName)) || File.Exists(Path.Combine(dir, StateFileName));

    /// <summary>会議フォルダから状態を復元する。meeting.json がなければ log.md から発言を読み取る。</summary>
    /// <param name="folderPath">会議フォルダのパス(新しい形式は 保存先/起動時刻/会議名、古い形式は 保存先/日時)</param>
    /// <returns>復元した会議状態</returns>
    public static MeetingState LoadState(string folderPath)
    {
        var statePath = Path.Combine(folderPath, StateFileName);
        if (File.Exists(statePath))
        {
            try
            {
                var loaded = JsonSerializer.Deserialize<MeetingState>(File.ReadAllText(statePath), JsonOptions);
                if (loaded is not null) return loaded;
            }
            catch (Exception)
            {
                // 壊れていた場合は下の log.md からの復元にフォールバックする
            }
        }

        var startedAt = FolderTime(folderPath);
        var logPath = Path.Combine(folderPath, LogFileName);
        var entries = File.Exists(logPath) ? ParseMarkdownLog(logPath, startedAt) : new List<ChatEntry>();
        return new MeetingState
        {
            StartedAt = startedAt,
            Entries = entries,
        };
    }

    /// <summary>
    /// 保存先フォルダから、過去の会議一覧(発言が1件以上あるもの、新しい順)を返す。
    /// 新しい形式(起動時刻のフォルダの中の会議フォルダ)と、古い形式(保存先の直下の会議フォルダ)の両方を拾う。
    /// </summary>
    /// <param name="meetingsDir">meetings フォルダのパス</param>
    public static IReadOnlyList<SavedMeetingSummary> ListMeetings(string meetingsDir)
    {
        if (string.IsNullOrWhiteSpace(meetingsDir) || !Directory.Exists(meetingsDir))
            return Array.Empty<SavedMeetingSummary>();

        var candidates = SafeSubDirs(meetingsDir)
            .Where(dir => !string.Equals(Path.GetFileName(dir), ArchiveDirName, StringComparison.OrdinalIgnoreCase))
            .SelectMany(dir => IsMeetingFolder(dir) ? new[] { dir } : SafeSubDirs(dir).Where(IsMeetingFolder));

        var items = new List<(SavedMeetingSummary Summary, bool HasInitialSummary, bool SuppressAutoHandoverHide)>();
        foreach (var dir in candidates)
        {
            var state = LoadState(dir);
            var hasInitialSummary = !string.IsNullOrWhiteSpace(state.InitialSummary);
            if (state.Entries.Count == 0 && !hasInitialSummary) continue; // 空の会議は一覧に出さない(引き継ぎ要約ありは未発言でも表示する)

            var lastUser = state.Entries.Count > 0
                ? state.Entries.LastOrDefault(e => e.SpeakerId == Participants.UserId)?.Text ?? state.Entries[^1].Text
                : "（引き継ぎ済み・未発言）";
            var oneLine = lastUser.Replace("\r", " ").Replace("\n", " ").Trim();
            if (oneLine.Length > 42) oneLine = oneLine[..42] + "…";

            // 例: 20261031_173243/名簿づくり(古い形式は 20261025_013000)
            var folderName = Path.GetRelativePath(meetingsDir, dir).Replace('\\', '/');
            var hasConvId = state.ConversationIds.Values.Any(v => !string.IsNullOrWhiteSpace(v));
            var isScheduled = IsScheduledMeeting(dir, state);
            var hasSummary = File.Exists(Path.Combine(dir, SummaryFileName));
            var summary = new SavedMeetingSummary(
                folderName,
                dir,
                Path.Combine(dir, LogFileName),
                state.StartedAt,
                oneLine,
                state.Entries.Count,
                hasConvId,
                isScheduled,
                hasSummary,
                state.IsHandedOver,
                state.IsStarred);
            items.Add((summary, hasInitialSummary, state.SuppressAutoHandoverHide));
        }

        // 新しい順に並べてから、引き継ぎ元になっている旧世代を判定する
        var ordered = items
            .OrderByDescending(x => x.Summary.StartedAt)
            .ThenByDescending(x => x.Summary.FolderName)
            .ToList();

        var handedOverBases = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<SavedMeetingSummary>(ordered.Count);
        foreach (var (item, hasInitialSummary, suppressAutoHandoverHide) in ordered)
        {
            var baseName = ExtractBaseRoomName(item.MeetingName, out var hasDateSuffix);
            var isHandedOver = item.IsHandedOver
                || (!suppressAutoHandoverHide && baseName.Length > 0 && handedOverBases.Contains(baseName));
            result.Add(isHandedOver == item.IsHandedOver ? item : item with { IsHandedOver = true });

            if (hasInitialSummary && hasDateSuffix && baseName.Length > 0)
            {
                handedOverBases.Add(baseName);
                // 例: 「なまけ会議」から「【開発】なまけ会議_20261205」へタグを付けて移行した場合も旧世代を隠す
                var withoutTag = StripCategoryTag(baseName);
                if (withoutTag.Length > 0 && !string.Equals(withoutTag, baseName, StringComparison.Ordinal))
                    handedOverBases.Add(withoutTag);
            }
        }

        return result;
    }

    /// <summary>会議を「別の新しい会議へ要約を引き継ぎ済み」として記録する。</summary>
    /// <param name="folderPath">元の会議フォルダのパス</param>
    public static void MarkHandedOver(string? folderPath) => SetHandedOver(folderPath, true);

    /// <summary>会議の引き継ぎ済みフラグを変更する(一覧から隠す / 一覧に戻す用)。</summary>
    /// <param name="folderPath">会議フォルダのパス</param>
    /// <param name="isHandedOver">隠すならtrue、一覧に戻すならfalse</param>
    public static void SetHandedOver(string? folderPath, bool isHandedOver)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        var statePath = Path.Combine(folderPath, StateFileName);
        if (!File.Exists(statePath)) return;
        var state = LoadState(folderPath);
        // 手動で一覧に戻した(false)場合は自動判定で再び隠れないよう抑止フラグを立てる
        var suppressAutoHide = !isHandedOver;
        if (state.IsHandedOver == isHandedOver && state.SuppressAutoHandoverHide == suppressAutoHide) return;
        SaveState(statePath, state with
        {
            IsHandedOver = isHandedOver,
            SuppressAutoHandoverHide = suppressAutoHide,
        });
    }

    /// <summary>会議のスター(お気に入り)状態を変更する。</summary>
    /// <param name="folderPath">会議フォルダのパス</param>
    /// <param name="isStarred">スターを付けるならtrue、外すならfalse</param>
    public static void SetStarred(string? folderPath, bool isStarred)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        var statePath = Path.Combine(folderPath, StateFileName);
        if (!File.Exists(statePath)) return;
        var state = LoadState(folderPath);
        if (state.IsStarred == isStarred) return;
        SaveState(statePath, state with { IsStarred = isStarred });
    }

    /// <summary>
    /// 要約引き継ぎ時に、元の会議がスター付きなら新しい会議へスターを引き継ぎ、元の会議のスターを消す。
    /// </summary>
    /// <param name="fromFolderPath">引き継ぎ元の会議フォルダ</param>
    /// <param name="toFolderPath">引き継ぎ先の新しい会議フォルダ</param>
    /// <returns>スターを引き継いだ場合はtrue</returns>
    public static bool TransferStar(string? fromFolderPath, string? toFolderPath)
    {
        if (string.IsNullOrWhiteSpace(fromFolderPath) || string.IsNullOrWhiteSpace(toFolderPath)) return false;
        if (!Directory.Exists(fromFolderPath) || !Directory.Exists(toFolderPath)) return false;
        var normalizedFrom = Path.GetFullPath(fromFolderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        var normalizedTo = Path.GetFullPath(toFolderPath).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.Equals(normalizedFrom, normalizedTo, StringComparison.OrdinalIgnoreCase)) return false;
        var fromStatePath = Path.Combine(normalizedFrom, StateFileName);
        var toStatePath = Path.Combine(normalizedTo, StateFileName);
        if (!File.Exists(fromStatePath) || !File.Exists(toStatePath)) return false;

        var fromState = LoadState(normalizedFrom);
        if (!fromState.IsStarred) return false;

        var toState = LoadState(normalizedTo);
        if (!toState.IsStarred) SaveState(toStatePath, toState with { IsStarred = true });
        SaveState(fromStatePath, fromState with { IsStarred = false });
        return true;
    }

    /// <summary>検索用に会議フォルダ内のテキスト(会議名・要約・ログ)をまとめて読み取る。</summary>
    /// <param name="item">過去の会議サマリー</param>
    /// <returns>検索対象テキスト</returns>
    public static string ReadSearchableText(SavedMeetingSummary item)
    {
        var sb = new System.Text.StringBuilder();
        if (!string.IsNullOrWhiteSpace(item.MeetingName)) sb.AppendLine(item.MeetingName);
        if (!string.IsNullOrWhiteSpace(item.Title)) sb.AppendLine(item.Title);
        var summaryPath = Path.Combine(item.FolderPath, SummaryFileName);
        if (File.Exists(summaryPath))
        {
            try { sb.AppendLine(File.ReadAllText(summaryPath, Utf8)); } catch { }
        }
        if (File.Exists(item.LogPath))
        {
            try { sb.AppendLine(File.ReadAllText(item.LogPath, Utf8)); } catch { }
        }
        return sb.ToString();
    }

    private static string ExtractBaseRoomName(string meetingName, out bool hasDateSuffix)
    {
        hasDateSuffix = false;
        if (string.IsNullOrWhiteSpace(meetingName)) return "";
        var trimmed = meetingName.Trim();
        var stripped = System.Text.RegularExpressions.Regex.Replace(trimmed, @"_\d{8}(?:_\d+)?$", "");
        hasDateSuffix = stripped.Length != trimmed.Length && stripped.Length > 0;
        return stripped.Length > 0 ? stripped : trimmed;
    }

    /// <summary>部屋名先頭の【〇〇】分類タグを取り除いた名前を返す。</summary>
    private static string StripCategoryTag(string roomName) =>
        System.Text.RegularExpressions.Regex.Replace(roomName, @"^【[^】]+】\s*", "").Trim();

    /// <summary>その会議が自動実行(スケジュール)によるものかを判定する。</summary>
    /// <param name="folderPath">会議フォルダのパス</param>
    /// <param name="state">読み込んだ会議状態</param>
    /// <returns>自動実行ならtrue</returns>
    public static bool IsScheduledMeeting(string folderPath, MeetingState state)
    {
        if (state.IsScheduled) return true;
        var leaf = Path.GetFileName(folderPath.TrimEnd('/', '\\'));
        if (leaf.StartsWith("自動 ", StringComparison.Ordinal)) return true;
        var first = state.Entries.FirstOrDefault()?.Text ?? "";
        return first.StartsWith("⏰ 予約「", StringComparison.Ordinal);
    }

    /// <summary>会議フォルダの summary.md を読み取る(なければnull)。</summary>
    /// <param name="folderPath">会議フォルダのパス</param>
    public static string? ReadSummary(string folderPath)
    {
        var path = Path.Combine(folderPath, SummaryFileName);
        if (!File.Exists(path)) return null;
        try
        {
            var text = File.ReadAllText(path, Utf8).Trim();
            return text.Length > 0 ? text : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    /// <summary>会議フォルダに summary.md を保存する。</summary>
    /// <param name="folderPath">会議フォルダのパス</param>
    /// <param name="summary">保存する要約テキスト</param>
    public static void SaveSummary(string folderPath, string summary)
    {
        if (string.IsNullOrWhiteSpace(folderPath) || !Directory.Exists(folderPath)) return;
        var path = Path.Combine(folderPath, SummaryFileName);
        File.WriteAllText(path, summary.Trim() + "\n", Utf8);
    }

    /// <summary>会議フォルダの開始時刻。フォルダ名が日時ならそれ、そうでなければ1つ上(起動した時刻)のフォルダ名。どちらでもなければ現在時刻。</summary>
    private static DateTime FolderTime(string folderPath)
    {
        var trimmed = folderPath.TrimEnd('/', '\\');
        var name = Path.GetFileName(trimmed);
        return IsStamp(name) ? ParseFolderTime(name) : ParseFolderTime(Path.GetFileName(Path.GetDirectoryName(trimmed) ?? ""));
    }

    /// <summary>直下のフォルダの一覧(読めなければ空)。</summary>
    private static IEnumerable<string> SafeSubDirs(string dir)
    {
        try { return Directory.EnumerateDirectories(dir).ToList(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Array.Empty<string>(); }
    }

    /// <summary>log.md の見出しと本文から発言一覧を復元する(meeting.json がない既存の会議用)。</summary>
    public static List<ChatEntry> ParseMarkdownLog(string logPath, DateTime baseDate)
    {
        var entries = new List<ChatEntry>();
        if (!File.Exists(logPath)) return entries;

        var lines = File.ReadAllLines(logPath);
        string? currentSpeaker = null;
        IReadOnlyList<string>? currentTargets = null;
        DateTime currentTime = baseDate;
        var body = new StringBuilder();

        void Flush()
        {
            if (currentSpeaker is null) return;
            var text = body.ToString().Trim();
            if (text.Length > 0)
            {
                entries.Add(new ChatEntry(currentSpeaker, text, currentTime, currentTargets));
            }
            currentSpeaker = null;
            currentTargets = null;
            body.Clear();
        }

        foreach (var line in lines)
        {
            var m = HeadingRegex.Match(line);
            if (m.Success)
            {
                Flush();
                currentSpeaker = ResolveSpeakerId(m.Groups["who"].Value);
                currentTargets = ResolveTargets(m.Groups["targets"].Value, currentSpeaker);
                if (TimeSpan.TryParseExact(m.Groups["time"].Value, @"hh\:mm\:ss", CultureInfo.InvariantCulture, out var ts))
                {
                    currentTime = baseDate.Date + ts;
                }
                continue;
            }

            if (currentSpeaker is not null)
            {
                body.AppendLine(line);
            }
        }
        Flush();
        return entries;
    }

    private static string ResolveSpeakerId(string logName) => logName switch
    {
        "Claude" or "クローディ" => Participants.ClaudeId,
        "Gemini" or "ジェミリー" => Participants.GeminiId,
        "ChatGPT" or "チャッピー" => Participants.ChappyId,
        "Claude(agy)" or "クローディ(agy)" or "クローディ (agy)" or "Claude (agy)" => Participants.AgyClaudeId,
        "ChatGPT(agy)" or "チャッピー(agy)" or "チャッピー (agy)" or "ChatGPT (agy)" => Participants.AgyChappyId,
        _ => Participants.UserId,
    };

    private static IReadOnlyList<string>? ResolveTargets(string rawTargets, string speakerId)
    {
        if (speakerId != Participants.UserId) return null;
        if (string.IsNullOrWhiteSpace(rawTargets))
            return new[] { Participants.ClaudeId, Participants.GeminiId };

        var list = new List<string>();
        foreach (var part in rawTargets.Split('・', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var id = ResolveSpeakerId(part);
            if (id != Participants.UserId && !list.Contains(id)) list.Add(id);
        }
        return list.Count > 0 ? list : new[] { Participants.ClaudeId, Participants.GeminiId };
    }

    private static DateTime ParseFolderTime(string stamp)
    {
        if (DateTime.TryParseExact(stamp, TimestampFormat, CultureInfo.InvariantCulture,
                DateTimeStyles.None, out var dt))
        {
            return dt;
        }
        return DateTime.Now;
    }
}
