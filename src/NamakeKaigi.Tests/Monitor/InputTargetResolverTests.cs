using NamakeKaigi.Models;
using NamakeKaigi.Services.Monitor;

namespace NamakeKaigi.Tests.Monitor;

/// <summary>
/// <see cref="InputTargetResolver"/> の単体テスト。
/// </summary>
public sealed class InputTargetResolverTests
{
    [Theory]
    [InlineData("https://example.com/")]
    [InlineData("http://localhost:8080/test?a=1")]
    [InlineData("  \"https://example.com/docs\"  ")]
    public void Resolve_ValidWebUrl_ReturnsWebUrlTarget(string input)
    {
        var result = InputTargetResolver.Resolve(input);

        Assert.True(result.IsValid);
        Assert.Equal(TargetKind.WebUrl, result.Kind);
        Assert.NotNull(result.Uri);
    }

    [Theory]
    [InlineData(@"C:\work\page.html", TargetKind.LocalHtml)]
    [InlineData(@"C:\work\page.HTM", TargetKind.LocalHtml)]
    [InlineData("\"C:\\work\\README.md\"", TargetKind.LocalMarkdown)]
    public void Resolve_ExistingLocalSupportedFile_ReturnsExpectedKind(string input, TargetKind expectedKind)
    {
        var result = InputTargetResolver.Resolve(input, _ => true);

        Assert.True(result.IsValid);
        Assert.Equal(expectedKind, result.Kind);
        Assert.NotNull(result.Uri);
        Assert.True(result.Uri!.IsFile);
    }

    [Fact]
    public void Resolve_MissingLocalFile_ReturnsInvalid()
    {
        var result = InputTargetResolver.Resolve(@"C:\work\not_found.md", _ => false);

        Assert.False(result.IsValid);
        Assert.Equal(TargetKind.Invalid, result.Kind);
        Assert.Contains("見つかりません", result.ErrorMessage);
    }

    [Theory]
    [InlineData(@"C:\work\secret.txt")]
    [InlineData(@"C:\work\app.exe")]
    public void Resolve_UnsupportedExtension_ReturnsInvalid(string input)
    {
        var result = InputTargetResolver.Resolve(input, _ => true);

        Assert.False(result.IsValid);
        Assert.Equal(TargetKind.Invalid, result.Kind);
        Assert.Contains("対応していないファイル形式", result.ErrorMessage);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("ftp://example.com/file.html")]
    [InlineData("javascript:alert(1)")]
    public void Resolve_EmptyOrUnsupportedScheme_ReturnsInvalid(string input)
    {
        var result = InputTargetResolver.Resolve(input, _ => true);

        Assert.False(result.IsValid);
        Assert.Equal(TargetKind.Invalid, result.Kind);
    }

    [Fact]
    public void ResolveForAutoProjection_ValidMarkdownUnderRoot_ReturnsLocalMarkdown()
    {
        var result = InputTargetResolver.ResolveForAutoProjection(
            @"C:\work\docs\SPEC.md#L10-L20",
            @"C:\work",
            _ => true);

        Assert.True(result.IsValid);
        Assert.Equal(TargetKind.LocalMarkdown, result.Kind);
        Assert.Equal(@"C:\work\docs\SPEC.md", result.SourcePathOrUrl);
    }

    [Theory]
    [InlineData("https://example.com/spec.md")]
    [InlineData("http://localhost:8080/spec.md")]
    [InlineData("file:///C:/work/spec.md")]
    [InlineData("javascript:alert(1)")]
    [InlineData(@"\\server\share\spec.md")]
    [InlineData(@"C:\work\index.html")]
    [InlineData(@"C:\work\index.HTM")]
    [InlineData(@"C:\work2\spec.md")]
    [InlineData(@"C:\work\..\other\spec.md")]
    [InlineData(@"relative\spec.md")]
    [InlineData(@"\work\spec.md")]
    [InlineData(@"C:\work\spec.md:stream")]
    [InlineData(@"C:\work\spec.md:Zone.Identifier")]
    public void ResolveForAutoProjection_UnsafeOrOutsideRoot_ReturnsInvalid(string input)
    {
        var result = InputTargetResolver.ResolveForAutoProjection(input, @"C:\work", _ => true);

        Assert.False(result.IsValid);
        Assert.Equal(TargetKind.Invalid, result.Kind);
    }

    [Fact]
    public void ResolveForAutoProjection_EmptyAllowedRoot_ReturnsInvalid()
    {
        var result = InputTargetResolver.ResolveForAutoProjection(@"C:\work\spec.md", "", _ => true);

        Assert.False(result.IsValid);
    }

    [Fact]
    public void ExtractLocalMarkdownCandidates_ExtractsVariousFormatsWithoutDuplicates()
    {
        var text = """
            仕様書は `C:\work\docs\自動 設計\log.md` と [SPEC](C:\work\SPEC.md#L5) です。
            重複 `C:\work\SPEC.md` や URL https://example.com/a.md は除外対象。
            もう一つは C:\work\notes.MD です。
            """;

        var candidates = InputTargetResolver.ExtractLocalMarkdownCandidates(text);

        Assert.Contains(@"C:\work\docs\自動 設計\log.md", candidates);
        Assert.Contains(@"C:\work\SPEC.md", candidates);
        Assert.Contains(@"C:\work\notes.MD", candidates);
        Assert.Equal(1, candidates.Count(c => string.Equals(c, @"C:\work\SPEC.md", StringComparison.OrdinalIgnoreCase)));
    }
}
