using HAMBOX.Modules.Commerce.Application.Features.Checkout.DotOtp;

namespace HAMBOX.UnitTests.Commerce.DotOtp;

public sealed class DotOtpCommandValidatorTests
{
    [Theory]
    [InlineData("1234", true)]
    [InlineData("12345678", true)]
    [InlineData("123", false)]
    [InlineData("123456789", false)]
    [InlineData("12a4", false)]
    [InlineData("", false)]
    public void ConfirmPin_ValidatesFourToEightDigits(string pin, bool valid)
    {
        var result = new ConfirmDotOtpPinCommandValidator().Validate(new ConfirmDotOtpPinCommand(Guid.NewGuid(), pin));

        Assert.Equal(valid, result.IsValid);
    }

    [Fact]
    public void Resend_RequiresPhoneNumber()
    {
        Assert.False(new ResendDotOtpPinCommandValidator().Validate(new ResendDotOtpPinCommand(Guid.NewGuid(), "")).IsValid);
    }
}
