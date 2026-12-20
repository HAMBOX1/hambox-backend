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
        Assert.Equal(new[] { 132, 126, 151 }, result.Value.Wallets.Select(w => w.OpId));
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

    // DOT (Dec 2026): "kindly send the amount as 2 decimals", JOD included.
    [Fact]
    public void ToChargeAmount_Jod_RoundsTo2Decimals()
    {
        Assert.Equal(0.89m, DotOtpAmount.ToChargeAmount(1.25m, JordanWallet())); // 0.88625
        Assert.Equal(7.09m, DotOtpAmount.ToChargeAmount(10m, JordanWallet()));
    }

    [Fact]
    public void ToChargeAmount_Jod_RoundsAwayFromZero()
    {
        Assert.Equal(3.55m, DotOtpAmount.ToChargeAmount(5m, JordanWallet())); // 3.545; banker's rounding would give 3.54
    }

    [Theory]
    [InlineData("EGP")]
    [InlineData("JOD")]
    [InlineData("kwd")]
    public void DecimalsFor_IsAlways2_AsDotRequires(string currency)
    {
        Assert.Equal(2, DotOtpAmount.DecimalsFor(currency));
    }

    [Fact]
    public void JordanSeed_UsesDotConfirmedOpIdsAndOtpValidity()
    {
        var config = DotOtpConfigParser.Parse(DotOtpConfigDefaults.JordanSeedJson).Value;
        Assert.Equal(132, config.FindEnabled("zaincash-jo")!.OpId);
        Assert.Equal(126, config.FindEnabled("orangemoney-jo")!.OpId);
        Assert.Equal(151, config.FindEnabled("uwallet-jo")!.OpId);
        Assert.Equal(60, config.FindEnabled("orangemoney-jo")!.OtpValiditySeconds);
        Assert.Equal(300, config.FindEnabled("uwallet-jo")!.OtpValiditySeconds);
    }
}
