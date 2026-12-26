using System.Text.Json;
using System.Text.RegularExpressions;
using NamakeKaigi.Models;

namespace NamakeKaigi.Services.Monitor;

/// <summary>
/// DOM 検査用スクリプトの生成、戻り値の評価、および JS 実行結果の整形を担当します。
/// </summary>
public static partial class PageShareEvaluator
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static readonly JsonSerializerOptions IndentedJsonOptions = new()
    {
        WriteIndented = true
    };

    /// <summary>
    /// ページ内のパスワード欄有無・タイトル・URL・可視テキスト（および任意の HTML 部品ヒント）を取得する検査用 JavaScript を生成します。
    /// 非表示要素、Shadow DOM、および同一オリジン iframe 内の &lt;input type="password"&gt; も検知します。
    /// パスワード欄を検知した場合、または検査中に例外が発生した場合は安全側（ロック）として本文テキストを返しません。
    /// </summary>
    /// <param name="includeDomHints">JS 作成用の HTML 部品ヒント（主要要素の tag/id/class）も取得するかどうか。</param>
    /// <returns>WebView2 で実行する JavaScript コード。</returns>
    public static string BuildInspectionScript(bool includeDomHints = false)
    {
        var includeDomFlag = includeDomHints ? "true" : "false";
        return $$"""
(() => {
  let hasInaccessibleIframe = false;
  const includeDomHints = {{includeDomFlag}};

  function hasPasswordInRoot(root) {
    if (!root) return true;
    try {
      if (root.querySelector('input[type="password" i]')) {
        return true;
      }
      const elements = root.querySelectorAll('*');
      for (const el of elements) {
        if (el.shadowRoot && hasPasswordInRoot(el.shadowRoot)) {
          return true;
        }
      }
      const frames = root.querySelectorAll('iframe, frame');
      for (const frame of frames) {
        try {
          const childDoc = frame.contentDocument || (frame.contentWindow && frame.contentWindow.document);
          if (!childDoc) {
            hasInaccessibleIframe = true;
            continue;
          }
          if (hasPasswordInRoot(childDoc)) {
            return true;
          }
        } catch (e) {
          // クロスオリジン iframe はアクセス不可のため検知対象外（注意表示フラグのみ立てる）
          hasInaccessibleIframe = true;
        }
      }
    } catch (e) {
      return true;
    }
    return false;
  }

  function collectDomHints() {
    if (!includeDomHints || !document.body) return '';
    try {
      const selector = 'h1, h2, h3, button, a[href], input:not([type="password" i]), select, textarea, [id]';
      const nodes = document.body.querySelectorAll(selector);
      const lines = [];
      for (const el of nodes) {
        if (lines.length >= 35) break;
        const tag = (el.tagName || '').toLowerCase();
        if (!tag || tag === 'script' || tag === 'style' || tag === 'svg' || tag === 'path') continue;
        const id = el.id ? '#' + el.id : '';
        let cls = '';
        if (typeof el.className === 'string' && el.className.trim()) {
          const parts = el.className.trim().split(/\s+/).slice(0, 3);
          if (parts.length > 0) cls = '.' + parts.join('.');
        }
        if (!id && !cls && tag !== 'h1' && tag !== 'h2' && tag !== 'button' && tag !== 'input') continue;
        const rawText = tag === 'input'
          ? (el.getAttribute('placeholder') || el.getAttribute('aria-label') || el.getAttribute('name') || el.getAttribute('type') || '')
          : (el.innerText || el.getAttribute('aria-label') || '');
        const text = rawText.replace(/\s+/g, ' ').trim().slice(0, 40);
        lines.push(text ? `${tag}${id}${cls} "${text}"` : `${tag}${id}${cls}`);
      }
      return lines.join('\n');
    } catch (e) {
      return '';
    }
  }

  const hasPassword = hasPasswordInRoot(document);
  const title = document.title || '';
  const url = window.location ? window.location.href : '';
  const visibleText = hasPassword
    ? ''
    : (document.body ? (document.body.innerText || document.body.textContent || '') : '');
  const domStructure = hasPassword ? '' : collectDomHints();

  return {
    hasPasswordInput: hasPassword,
    hasInaccessibleIframe: hasInaccessibleIframe,
    title: title,
    url: url,
    visibleText: visibleText,
    domStructure: domStructure
  };
})();
""";
    }

    /// <summary>
    /// 検査用スクリプトが返した JSON 文字列を評価し、<see cref="PageShareSnapshot"/> を生成します。
    /// </summary>
    /// <param name="rawScriptJson">WebView2 の ExecuteScriptAsync が返した JSON 文字列。</param>
    /// <param name="maxVisibleTextLength">可視テキストの最大文字数。</param>
    /// <param name="overrideUrl">Markdown 表示等で WebView2 の URL を上書きしたい場合の正本 URL（任意）。</param>
    /// <param name="overrideTitle">WebView2 のタイトルが空または上書きしたい場合のタイトル（任意）。</param>
    /// <param name="capturedAt">取得日時（テスト用・省略時は現在時刻）。</param>
    /// <returns>評価された <see cref="PageShareSnapshot"/>。</returns>
    public static PageShareSnapshot EvaluateFromScriptResult(
        string? rawScriptJson,
        int maxVisibleTextLength,
        string? overrideUrl = null,
        string? overrideTitle = null,
        DateTimeOffset? capturedAt = null)
    {
        var timestamp = capturedAt ?? DateTimeOffset.Now;
        var limit = maxVisibleTextLength > 0 ? maxVisibleTextLength : MonitorSettings.DefaultMaxVisibleTextLength;

        var payload = DeserializePayload(rawScriptJson);
        var url = !string.IsNullOrWhiteSpace(overrideUrl) ? overrideUrl : (payload.Url ?? string.Empty);
        var title = !string.IsNullOrWhiteSpace(payload.Title)
            ? payload.Title
            : (!string.IsNullOrWhiteSpace(overrideTitle) ? overrideTitle : string.Empty);

        if (payload.HasPasswordInput ?? true)
        {
            return new PageShareSnapshot(
                Url: url,
                Title: title,
                VisibleTextExcerpt: string.Empty,
                IsTruncated: false,
                OriginalTextLength: 0,
                HasPasswordInput: true,
                CapturedAt: timestamp,
                HasInaccessibleIframe: payload.HasInaccessibleIframe);
        }

        var normalized = NormalizeWhitespace(payload.VisibleText);
        var originalLength = normalized.Length;
        var isTruncated = originalLength > limit;
        var excerpt = isTruncated ? TruncateSafely(normalized, limit) : normalized;
        var domHints = string.IsNullOrWhiteSpace(payload.DomStructure)
            ? string.Empty
            : TruncateSafely(payload.DomStructure.Trim(), 1500);

        return new PageShareSnapshot(
            Url: url,
            Title: title,
            VisibleTextExcerpt: excerpt,
            IsTruncated: isTruncated,
            OriginalTextLength: originalLength,
            HasPasswordInput: false,
            CapturedAt: timestamp,
            HasInaccessibleIframe: payload.HasInaccessibleIframe,
            DomStructureExcerpt: domHints);
    }

    /// <summary>
    /// JS 実行結果を画面表示用の <see cref="ScriptExecutionResult"/> に整形します。
    /// </summary>
    /// <param name="succeeded">WebView2 側で例外なく実行できたか。</param>
    /// <param name="resultAsJson">戻り値の JSON 文字列。</param>
    /// <param name="exceptionMessage">失敗時の例外メッセージ。</param>
    /// <returns>整形済みの <see cref="ScriptExecutionResult"/>。</returns>
    public static ScriptExecutionResult FormatScriptResult(
        bool succeeded,
        string? resultAsJson,
        string? exceptionMessage)
    {
        if (!succeeded)
        {
            var message = string.IsNullOrWhiteSpace(exceptionMessage)
                ? "JavaScript の実行中に不明なエラーが発生しました。"
                : exceptionMessage.Trim();
            return ScriptExecutionResult.Failure(message);
        }

        if (string.IsNullOrWhiteSpace(resultAsJson))
        {
            return ScriptExecutionResult.Success("(undefined)");
        }

        try
        {
            using var doc = JsonDocument.Parse(resultAsJson);
            var root = doc.RootElement;
            var formatted = root.ValueKind switch
            {
                JsonValueKind.Undefined => "(undefined)",
                JsonValueKind.Null => "null",
                JsonValueKind.String => root.GetString() ?? string.Empty,
                _ => JsonSerializer.Serialize(root, IndentedJsonOptions)
            };

            return ScriptExecutionResult.Success(formatted);
        }
        catch (JsonException)
        {
            return ScriptExecutionResult.Success(resultAsJson);
        }
    }

    /// <summary>
    /// 連続する空白・タブ・改行を正規化します。
    /// </summary>
    /// <param name="text">入力テキスト。</param>
    /// <returns>正規化されたテキスト。</returns>
    public static string NormalizeWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return string.Empty;
        }

        var unifiedNewLines = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var collapsedSpaces = HorizontalSpacesRegex().Replace(unifiedNewLines, " ");
        var collapsedBlankLines = MultipleNewLinesRegex().Replace(collapsedSpaces, "\n\n");
        return collapsedBlankLines.Trim();
    }

    private static string TruncateSafely(string text, int maxLength)
    {
        if (text.Length <= maxLength)
        {
            return text;
        }

        var cutLength = maxLength;
        if (cutLength > 0 && char.IsHighSurrogate(text[cutLength - 1]))
        {
            cutLength--;
        }

        return text[..cutLength];
    }

    private static InspectionPayload DeserializePayload(string? rawScriptJson)
    {
        if (string.IsNullOrWhiteSpace(rawScriptJson) || rawScriptJson == "null")
        {
            return new InspectionPayload { HasPasswordInput = true };
        }

        try
        {
            using var doc = JsonDocument.Parse(rawScriptJson);
            if (doc.RootElement.ValueKind == JsonValueKind.String)
            {
                var innerJson = doc.RootElement.GetString();
                if (!string.IsNullOrWhiteSpace(innerJson))
                {
                    return JsonSerializer.Deserialize<InspectionPayload>(innerJson, JsonOptions)
                        ?? new InspectionPayload { HasPasswordInput = true };
                }
            }
            else if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return doc.RootElement.Deserialize<InspectionPayload>(JsonOptions)
                    ?? new InspectionPayload { HasPasswordInput = true };
            }
        }
        catch (JsonException)
        {
            // パース失敗時はフェイルセーフとしてロック側へ倒す
        }

        return new InspectionPayload { HasPasswordInput = true };
    }

    [GeneratedRegex(@"[ \t]+")]
    private static partial Regex HorizontalSpacesRegex();

    [GeneratedRegex(@"\n{3,}")]
    private static partial Regex MultipleNewLinesRegex();

    private sealed class InspectionPayload
    {
        public bool? HasPasswordInput { get; set; }
        public bool HasInaccessibleIframe { get; set; }
        public string? Title { get; set; }
        public string? Url { get; set; }
        public string? VisibleText { get; set; }
        public string? DomStructure { get; set; }
    }
}
