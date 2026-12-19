using HAMBOX.Modules.Commerce.Application.Contracts;
using HAMBOX.Modules.Commerce.Application.Features.PaymentGateways;
using HAMBOX.Modules.Commerce.Application.Options;
using HAMBOX.Modules.Commerce.Domain.PaymentGateways;
using HAMBOX.UnitTests.Commerce.DotOtp.TestDoubles;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.UnitTests.Commerce.DotOtp;

public sealed class UpdateDotOtpGatewayTests
{
    private static async Task<(DotOtpTestHarness Harness, HAMBOX.SharedKernel.Results.Result Result)> SaveAsync(string key, string? json)
    {
        var h = DotOtpTestHarness.Create();
        h.CommerceDb.PaymentGatewayConfigurations.Add(PaymentGatewayConfiguration.Create(key, "Gateway"));
        await h.CommerceDb.SaveChangesAsync();

        var handler = new UpdatePaymentGatewayGeneralCommandHandler(h.CommerceDb, h.CurrentUser, h.GatewaySettings);
        var request = new UpdatePaymentGatewayGeneralRequest("Renamed", true, null, null, null, null, null, json);
        return (h, await handler.Handle(new UpdatePaymentGatewayGeneralCommand(key, request), CancellationToken.None));
    }

    [Theory]
    [InlineData("{ not json")]
    [InlineData("""{ "otpMessage": "no placeholder", "wallets": [] }""")]
    [InlineData(null)]
    public async Task UpdateGeneral_DotOtpInvalidConfig_Rejected(string? json)
    {
        var (h, result) = await SaveAsync("dototp", json);

        Assert.StartsWith("DotOtp.Config.", result.Error.Code);
        Assert.Equal("Gateway", (await h.CommerceDb.PaymentGatewayConfigurations.AsNoTracking().SingleAsync()).DisplayName);
    }

    [Fact]
    public async Task UpdateGeneral_DotOtpValidConfig_Saved()
    {
        var (h, result) = await SaveAsync("dototp", DotOtpConfigDefaults.JordanSeedJson);

        Assert.True(result.IsSuccess);
        Assert.NotNull((await h.CommerceDb.PaymentGatewayConfigurations.AsNoTracking().SingleAsync()).AdditionalConfigJson);
    }

    [Fact]
    public async Task UpdateGeneral_OtherGateway_ConfigNotValidated()
    {
        var (_, result) = await SaveAsync("dotfawry", null);

        Assert.True(result.IsSuccess);
    }
}
