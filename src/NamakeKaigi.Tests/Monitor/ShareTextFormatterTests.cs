using NamakeKaigi.Models;
using NamakeKaigi.Services.Monitor;

namespace NamakeKaigi.Tests.Monitor;

/// <summary>
/// <see cref="ShareTextFormatter"/> の単体テスト。
/// </summary>
public sealed class ShareTextFormatterTests
{
    [Fact]
    public void Format_WhenPasswordInputDetected_ReturnsLockWarningOnly()
    {
        var snapshot = new PageShareSnapshot(
            Url: "https://example.com/login",
            Title: "Login",
            VisibleTextExcerpt: "should not appear",
            IsTruncated: false,
            OriginalTextLength: 0,
            HasPasswordInput: true,
            CapturedAt: DateTimeOffset.UtcNow);

        var formatted = ShareTextFormatter.Format(snapshot);

        Assert.Contains("共有ロック", formatted);
        Assert.DoesNotContain("should not appear", formatted);
    }

    [Fact]
    public void Format_NormalTruncatedSnapshot_IncludesMetadataAndExcerpt()
    {
        var snapshot = new PageShareSnapshot(
            Url: "https://example.com",
            Title: "サンプルページ",
            VisibleTextExcerpt: "先頭テキスト",
            IsTruncated: true,
            OriginalTextLength: 5000,
            HasPasswordInput: false,
            CapturedAt: new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.FromHours(9)));

        var formatted = ShareTextFormatter.Format(snapshot);

        Assert.Contains("タイトル: サンプルページ", formatted);
        Assert.Contains("URL/パス: https://example.com", formatted);
        Assert.Contains("5000 文字", formatted);
        Assert.Contains("先頭テキスト", formatted);
    }
}
