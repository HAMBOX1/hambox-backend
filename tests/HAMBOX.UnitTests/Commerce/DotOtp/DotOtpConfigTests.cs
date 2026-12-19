using HAMBOX.Modules.Commerce.Application.Options;

namespace HAMBOX.UnitTests.Commerce.DotOtp;

public sealed class DotOtpConfigTests
{
    private static DotOtpWallet JordanWallet() =>
        DotOtpConfigParser.Parse(DotOtpConfigDefaults.JordanSeedJson).Value.FindEnabled("zaincash-jo")!;

    private static string WalletJson(string overrides = "") => $$"""
        { "otpMessage": "Code ##", "wallets": [ {
            "key": "zaincash-jo", "nameEn": "Zain Cash", "nameAr": "زين كاش", "opId": 215, "country": "JO",
            "currency": "JOD", "currencyPerUsd": 0.709, "minAmount": null, "otpValiditySeconds": 60,
            "msisdnPrefix": "962", "serviceId": null, "enabled": true {{overrides}} } ] }
        """;

    [Fact]
    public void Parse_JordanSeed_ReturnsThreeEnabledWallets()
    {
        var result = DotOtpConfigParser.Parse(DotOtpConfigDefaults.JordanSeedJson);

        Assert.True(result.IsSuccess, result.IsFailure ? result.Error.Description : null);
        Assert.Equal(new[] { 215, 126, 151 }, result.Value.Wallets.Select(w => w.OpId));
        Assert.All(result.Value.Wallets, w => Assert.Equal("JOD", w.Currency));
        Assert.Equal(1.0m, result.Value.FindEnabled("ORANGEMONEY-JO")!.MinAmount);
        Assert.Contains("##", result.Value.OtpMessage);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("{")]
    [InlineData("[]")]
    public void Parse_MissingOrBadJson_Fails(string? json)
    {
        Assert.True(DotOtpConfigParser.Parse(json).IsFailure);
    }

    [Fact]
    public void Parse_MessageWithoutHashes_Fails()
    {
        var json = WalletJson().Replace("Code ##", "Code is");

        var result = DotOtpConfigParser.Parse(json);

        Assert.Equal("DotOtp.Config.OtpMessageMissingPlaceholder", result.Error.Code);
    }

    [Fact]
    public void Parse_ArabicMessageWithoutHashes_Fails()
    {
        var json = WalletJson().Replace("\"otpMessage\": \"Code ##\"", "\"otpMessage\": \"Code ##\", \"otpMessageAr\": \"رمز\"");

        Assert.Equal("DotOtp.Config.OtpMessageMissingPlaceholder", DotOtpConfigParser.Parse(json).Error.Code);
    }

    [Fact]
    public void Parse_DuplicateKeys_Fails()
    {
        var seed = DotOtpConfigDefaults.JordanSeedJson.Replace("\"uwallet-jo\"", "\"ZAINCASH-JO\"");

        Assert.Equal("DotOtp.Config.DuplicateWalletKey", DotOtpConfigParser.Parse(seed).Error.Code);
    }

    [Theory]
    [InlineData("\"opId\": 215", "\"opId\": 0")]
    [InlineData("\"currencyPerUsd\": 0.709", "\"currencyPerUsd\": 0")]
    [InlineData("\"currency\": \"JOD\"", "\"currency\": \"JD\"")]
    [InlineData("\"country\": \"JO\"", "\"country\": \"JOR\"")]
    [InlineData("\"key\": \"zaincash-jo\"", "\"key\": \"\"")]
    [InlineData("\"msisdnPrefix\": \"962\"", "\"msisdnPrefix\": \"9a\"")]
    [InlineData("\"otpValiditySeconds\": 60", "\"otpValiditySeconds\": 0")]
    [InlineData("\"minAmount\": null", "\"minAmount\": -1")]
    public void Parse_InvalidWalletField_Fails(string original, string replacement)
    {
        var result = DotOtpConfigParser.Parse(WalletJson().Replace(original, replacement));

        Assert.True(result.IsFailure);
        Assert.Equal("DotOtp.Config.InvalidWallet", result.Error.Code);
    }

    [Fact]
    public void FindEnabled_DisabledWallet_ReturnsNull()
    {
        var config = DotOtpConfigParser.Parse(WalletJson().Replace("\"enabled\": true", "\"enabled\": false")).Value;

        Assert.Null(config.FindEnabled("zaincash-jo"));
        Assert.Null(config.FindEnabled("unknown"));
    }

    [Fact]
    public void ToChargeAmount_Jod_RoundsTo3Decimals()
    {
        Assert.Equal(7.090m, DotOtpAmount.ToChargeAmount(10m, JordanWallet()));
    }

    [Fact]
    public void ToChargeAmount_Jod_RoundsAwayFromZero()
    {
        Assert.Equal(0.355m, DotOtpAmount.ToChargeAmount(0.5m, JordanWallet())); // 0.3545
    }

    [Theory]
    [InlineData("EGP", 2)]
    [InlineData("JOD", 3)]
    [InlineData("kwd", 3)]
    [InlineData("BHD", 3)]
    [InlineData("OMR", 3)]
    [InlineData("SAR", 2)]
    public void DecimalsFor_MatchesCurrencyMinorUnits(string currency, int decimals)
    {
        Assert.Equal(decimals, DotOtpAmount.DecimalsFor(currency));
    }
}
