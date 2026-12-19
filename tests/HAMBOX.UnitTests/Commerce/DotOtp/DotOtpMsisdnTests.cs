using HAMBOX.Modules.Commerce.Application.Services.DotOtp;

namespace HAMBOX.UnitTests.Commerce.DotOtp;

public sealed class DotOtpMsisdnTests
{
    [Theory]
    [InlineData("0791234567")]
    [InlineData("+962 79 123 4567")]
    [InlineData("00962791234567")]
    [InlineData("791234567")]
    [InlineData("962791234567")]
    [InlineData("(079) 123-4567")]
    [InlineData("٠٧٩١٢٣٤٥٦٧")]
    [InlineData("+٩٦٢ ۷۹ ١٢٣ ٤٥٦٧")]
    public void TryNormalize_JordanFormats(string input)
    {
        Assert.True(DotOtpMsisdn.TryNormalize(input, "962", out var msisdn));
        Assert.Equal("962791234567", msisdn);
    }

    [Theory]
    [InlineData("201001234567")]
    [InlineData("+20 100 123 4567")]
    [InlineData("0020 100 123 4567")]
    [InlineData("12")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("96279abc")]
    public void TryNormalize_RejectsOtherCountriesAndGarbage(string? input)
    {
        Assert.False(DotOtpMsisdn.TryNormalize(input, "962", out _));
    }
}
