using NamakeKaigi.Services.Monitor;

namespace NamakeKaigi.Tests.Monitor;

/// <summary>
/// <see cref="MarkdownHtmlConverter"/> の単体テスト。
/// </summary>
public sealed class MarkdownHtmlConverterTests
{
    [Fact]
    public void ConvertToHtml_MarkdownWithGfmTableAndCode_RendersExpectedHtmlElements()
    {
        var markdown = """
# 見出し1

| 列A | 列B |
| --- | --- |
| 値1 | 値2 |

```csharp
var x = 1;
```
""";

        var html = MarkdownHtmlConverter.ConvertToHtml(markdown, "テスト文書");

        Assert.Contains("<meta charset=\"utf-8\" />", html);
        Assert.Contains("<title>テスト文書</title>", html);
        Assert.Contains("<h1", html);
        Assert.Contains("<table>", html);
        Assert.Contains("<pre><code", html);
    }

    [Fact]
    public void ConvertToHtml_TitleWithSpecialCharacters_IsHtmlEncoded()
    {
        var html = MarkdownHtmlConverter.ConvertToHtml("本文", "<script>alert(1)</script>");

        Assert.Contains("<title>&lt;script&gt;alert(1)&lt;/script&gt;</title>", html);
        Assert.DoesNotContain("<title><script>", html);
    }

    [Fact]
    public void ConvertToHtml_EmptyInput_ReturnsValidDocument()
    {
        var html = MarkdownHtmlConverter.ConvertToHtml(null);

        Assert.Contains("<!DOCTYPE html>", html);
        Assert.Contains("<title>Markdown Preview</title>", html);
    }

    [Fact]
    public void ConvertToHtml_RawHtmlAndScript_AreDisabledAndCspIsIncluded()
    {
        var markdown = """
# タイトル

<script>alert('xss')</script>
<img src="x" onerror="alert(1)" />
""";

        var html = MarkdownHtmlConverter.ConvertToHtml(markdown, "XSS Test");

        Assert.Contains("Content-Security-Policy", html);
        Assert.DoesNotContain("<script>alert", html);
        Assert.Contains("&lt;script&gt;alert", html);
        Assert.DoesNotContain("onerror=\"alert(1)\"", html);
    }
}
