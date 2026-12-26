using NamakeKaigi.Services.Monitor;

namespace NamakeKaigi.Tests.Monitor;

/// <summary>
/// <see cref="PageShareEvaluator"/> の単体テスト。
/// </summary>
public sealed class PageShareEvaluatorTests
{
    [Fact]
    public void BuildInspectionScript_IncludesPasswordAndIframeChecks()
    {
        var script = PageShareEvaluator.BuildInspectionScript();

        Assert.Contains("input[type=\"password\" i]", script);
        Assert.Contains("iframe", script);
        Assert.Contains("shadowRoot", script);
        Assert.Contains("hasInaccessibleIframe", script);
    }

    [Fact]
    public void EvaluateFromScriptResult_WithInaccessibleIframe_SetsWarningFlagWithoutLocking()
    {
        const string json = """
        {"hasPasswordInput":false,"hasInaccessibleIframe":true,"title":"外部埋め込み","url":"https://example.com","visibleText":"本文テキスト"}
        """;

        var snapshot = PageShareEvaluator.EvaluateFromScriptResult(json, 4000);

        Assert.False(snapshot.HasPasswordInput);
        Assert.True(snapshot.HasInaccessibleIframe);
        Assert.Equal("本文テキスト", snapshot.VisibleTextExcerpt);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("null")]
    [InlineData("{ broken json")]
    [InlineData("""{"title":"T","url":"https://a.test","visibleText":"secret"}""")]
    public void EvaluateFromScriptResult_MalformedOrMissingPasswordFlag_FailsSafeToLocked(string? rawJson)
    {
        var snapshot = PageShareEvaluator.EvaluateFromScriptResult(rawJson, 4000);

        Assert.True(snapshot.HasPasswordInput);
        Assert.Equal(string.Empty, snapshot.VisibleTextExcerpt);
    }

    [Fact]
    public void EvaluateFromScriptResult_WhenPasswordDetected_BlocksVisibleText()
    {
        const string json = """
        {"hasPasswordInput":true,"title":"ログイン","url":"https://example.com/login","visibleText":"秘密の本文"}
        """;

        var snapshot = PageShareEvaluator.EvaluateFromScriptResult(json, 4000);

        Assert.True(snapshot.HasPasswordInput);
        Assert.Equal(string.Empty, snapshot.VisibleTextExcerpt);
        Assert.Equal(0, snapshot.OriginalTextLength);
        Assert.False(snapshot.IsTruncated);
        Assert.Equal("ログイン", snapshot.Title);
    }

    [Fact]
    public void EvaluateFromScriptResult_DoubleEncodedJsonString_IsHandledSafely()
    {
        const string doubleEncodedJson = "\"{\\\"hasPasswordInput\\\":true,\\\"title\\\":\\\"Auth\\\",\\\"url\\\":\\\"https://example.com\\\",\\\"visibleText\\\":\\\"secret\\\"}\"";

        var snapshot = PageShareEvaluator.EvaluateFromScriptResult(doubleEncodedJson, 4000);

        Assert.True(snapshot.HasPasswordInput);
        Assert.Equal(string.Empty, snapshot.VisibleTextExcerpt);
    }

    [Fact]
    public void EvaluateFromScriptResult_NormalizesWhitespaceAndTruncatesWhenExceedingLimit()
    {
        const string json = """
        {"hasPasswordInput":false,"title":"記事","url":"https://example.com/post","visibleText":"  Hello   World\r\n\r\n\r\nNextLine  "}
        """;

        var snapshot = PageShareEvaluator.EvaluateFromScriptResult(json, 10);

        Assert.False(snapshot.HasPasswordInput);
        Assert.True(snapshot.IsTruncated);
        Assert.Equal("Hello Worl", snapshot.VisibleTextExcerpt);
        Assert.Equal("Hello World\n\nNextLine".Length, snapshot.OriginalTextLength);
    }

    [Fact]
    public void EvaluateFromScriptResult_UsesOverrideUrlAndTitleForMarkdownPreview()
    {
        const string json = """
        {"hasPasswordInput":false,"title":"","url":"about:blank","visibleText":"Markdown body"}
        """;

        var snapshot = PageShareEvaluator.EvaluateFromScriptResult(
            json,
            4000,
            overrideUrl: @"C:\docs\SPEC.md",
            overrideTitle: "SPEC.md");

        Assert.Equal(@"C:\docs\SPEC.md", snapshot.Url);
        Assert.Equal("SPEC.md", snapshot.Title);
    }

    [Fact]
    public void FormatScriptResult_HandlesSuccessAndFailure()
    {
        var strResult = PageShareEvaluator.FormatScriptResult(true, "\"ok\"", null);
        Assert.True(strResult.IsSuccess);
        Assert.Equal("ok", strResult.FormattedResult);

        var objResult = PageShareEvaluator.FormatScriptResult(true, "{\"a\":1}", null);
        Assert.True(objResult.IsSuccess);
        Assert.Contains("\"a\": 1", objResult.FormattedResult);

        var errResult = PageShareEvaluator.FormatScriptResult(false, null, "ReferenceError: foo is not defined");
        Assert.False(errResult.IsSuccess);
        Assert.Contains("ReferenceError", errResult.ErrorMessage);
    }
}
