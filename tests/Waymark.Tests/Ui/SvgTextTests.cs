using System.Globalization;
using Waymark.Host.Ui;

namespace Waymark.Tests.Ui;

public sealed class SvgTextTests
{
    [Theory]
    [InlineData(0d, "0")]
    [InlineData(35d, "35")]
    [InlineData(12.3456, "12.346")]
    [InlineData(-4d, "0")]
    [InlineData(140d, "100")]
    [InlineData(double.NaN, "0")]
    [InlineData(double.PositiveInfinity, "0")]
    public void APercentIsClampedAndWrittenWithADot(double value, string expected) =>
        Assert.Equal(expected, SvgText.Percent(value));

    [Fact]
    public void TheCultureNeverTurnsTheDotIntoAComma()
    {
        var before = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            Assert.Equal("12.5", SvgText.Percent(12.5));
        }
        finally
        {
            CultureInfo.CurrentCulture = before;
        }
    }
}
