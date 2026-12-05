using System.Globalization;
using AccountManager.Core.Quota;
using Xunit;

namespace AccountManager.Core.Tests;

public class QuotaFormatTests
{
    [Theory]
    [InlineData("2026-12-05T01:00:00Z", "2026-12-05T09:38:00+08:00", "38m · 09:38")]
    [InlineData("2026-12-05T23:30:00Z", "2026-12-06T01:47:00Z", "2h17m · 09:47")]
    [InlineData("2026-12-05T15:59:00Z", "2026-12-05T16:00:00Z", "1m · 12-06 00:00")]
    [InlineData("2026-12-05T16:00:00Z", "2026-12-05T16:00:00Z", "即将重置 · 00:00")]
    [InlineData("2026-12-05T16:00:00Z", "2026-12-05T15:59:00Z", "即将重置 · 12-05 23:59")]
    [InlineData("2026-12-30T14:00:00Z", "2027-01-02T18:00:00Z", "3d4h · 01-03 02:00")]
    [InlineData("2026-12-05T16:00:00Z", null, "重置未知")]
    public void FormatsResetAgainstTheBeijingCalendar(string now, string? reset, string expected)
        => Assert.Equal(expected, QuotaService.FormatResetShort(reset is null ? null : Parse(reset), Parse(now)));

    [Fact]
    public void FormatsBeijingTooltipAcrossTheYearBoundary()
        => Assert.Equal("2027-01-01 00:27", QuotaService.FormatBeijing(Parse("2026-12-31T09:27:00-07:00")));

    private static DateTimeOffset Parse(string value) => DateTimeOffset.Parse(value, CultureInfo.InvariantCulture);
}
