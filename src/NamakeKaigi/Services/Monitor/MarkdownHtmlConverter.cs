using System.Net;
using Markdig;

namespace NamakeKaigi.Services.Monitor;

/// <summary>
/// Markdown テキストを WebView2 表示用の UTF-8 HTML ドキュメントへ変換します。
/// </summary>
public static class MarkdownHtmlConverter
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .DisableHtml()
        .Build();

    /// <summary>
    /// Markdown 本文を見やすいスタイル付きの完全な HTML ドキュメントに変換します。
    /// </summary>
    /// <param name="markdown">変換元の Markdown テキスト。</param>
    /// <param name="title">HTML の title 要素に設定するタイトル（任意）。</param>
    /// <returns>UTF-8 メタタグ・基本 CSS を含む HTML 文字列。</returns>
    public static string ConvertToHtml(string? markdown, string? title = null)
    {
        var bodyHtml = Markdown.ToHtml(markdown ?? string.Empty, Pipeline);
        var encodedTitle = WebUtility.HtmlEncode(string.IsNullOrWhiteSpace(title) ? "Markdown Preview" : title);

        return $$"""
<!DOCTYPE html>
<html lang="ja">
<head>
  <meta charset="utf-8" />
  <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; img-src https: data:;" />
  <meta name="viewport" content="width=device-width, initial-scale=1.0" />
  <title>{{encodedTitle}}</title>
  <style>
    :root {
      color-scheme: light;
    }
    body {
      font-family: "Yu Gothic UI", "Meiryo", system-ui, -apple-system, sans-serif;
      line-height: 1.7;
      color: #1f2328;
      background-color: #ffffff;
      max-width: 900px;
      margin: 0 auto;
      padding: 24px 32px;
      word-wrap: break-word;
    }
    h1, h2, h3, h4 {
      margin-top: 1.4em;
      margin-bottom: 0.6em;
      font-weight: 600;
      line-height: 1.3;
    }
    h1, h2 {
      border-bottom: 1px solid #d0d7de;
      padding-bottom: 0.3em;
    }
    p, ul, ol, blockquote, table, pre {
      margin-top: 0;
      margin-bottom: 16px;
    }
    code {
      font-family: Consolas, "Cascadia Mono", monospace;
      background-color: #f6f8fa;
      padding: 0.15em 0.4em;
      border-radius: 4px;
      font-size: 0.9em;
    }
    pre {
      background-color: #f6f8fa;
      border: 1px solid #d0d7de;
      border-radius: 6px;
      padding: 14px;
      overflow-x: auto;
    }
    pre code {
      background-color: transparent;
      padding: 0;
    }
    blockquote {
      margin-left: 0;
      padding: 0 1em;
      color: #57606a;
      border-left: 4px solid #d0d7de;
    }
    table {
      border-collapse: collapse;
      width: 100%;
    }
    th, td {
      border: 1px solid #d0d7de;
      padding: 6px 12px;
      text-align: left;
    }
    th {
      background-color: #f6f8fa;
      font-weight: 600;
    }
    img {
      max-width: 100%;
      height: auto;
    }
  </style>
</head>
<body>
{{bodyHtml}}
</body>
</html>
""";
    }
}
