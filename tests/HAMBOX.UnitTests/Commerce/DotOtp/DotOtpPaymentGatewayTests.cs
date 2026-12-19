using System.Net;
using System.Text;
using System.Text.Json;
using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Options;
using HAMBOX.Modules.Commerce.Infrastructure.Services;
using HAMBOX.UnitTests.Commerce.DotOtp.TestDoubles;
using HAMBOX.UnitTests.Commerce.TestDoubles;
using Microsoft.Extensions.Logging.Abstractions;

namespace HAMBOX.UnitTests.Commerce.DotOtp;

public sealed class DotOtpPaymentGatewayTests
{
    private readonly RecordingHttpMessageHandler handler = new();
    private readonly FakePaymentGatewayConfigurationProvider settings = new()
    {
        DotOtp = new DotOtpSettings
        {
            BaseUrl = "https://dot-jo.biz",
            PartnerId = "partner-1",
            ServiceId = "svc",
            Username = "u",
            Password = "p",
            IsTestMode = true,
        },
    };

    private DotOtpPaymentGateway CreateGateway() =>
        new(new HttpClient(handler), settings, NullLogger<DotOtpPaymentGateway>.Instance);

    private static DotOtpSendRequest SendRequest() =>
        new("p1", 215, "svc", "962791234567", 7.09m, "Your code is ##");

    [Fact]
    public async Task SendPin_PostsSpecBody_ToStagingPathWhenTestMode()
    {
        handler.StatusCode = HttpStatusCode.Created;
        handler.ResponseBody = """{"resultCode":"0","resultDesc":"ok","otpId":"otp-1"}""";

        await CreateGateway().SendPinAsync(SendRequest(), CancellationToken.None);

        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal(HttpMethod.Post, request.Method);
        Assert.Equal("https://dot-jo.biz/lb2/PartnersDirectBilling-Staging/otp/send/", request.RequestUri!.ToString());
        Assert.Equal("Basic", request.Headers.Authorization!.Scheme);
        Assert.Equal(Convert.ToBase64String(Encoding.UTF8.GetBytes("u:p")), request.Headers.Authorization.Parameter);
        Assert.Equal("partner-1", Assert.Single(request.Headers.GetValues("PartnerId")));

        using var json = JsonDocument.Parse(body);
        var root = json.RootElement;
        Assert.Equal("962791234567", root.GetProperty("msisdn").GetString());
        Assert.Equal(JsonValueKind.Number, root.GetProperty("opId").ValueKind);
        Assert.Equal(215, root.GetProperty("opId").GetInt32());
        Assert.Equal("svc", root.GetProperty("serviceId").GetString());
        Assert.Equal("p1", root.GetProperty("partnerTransId").GetString());
        Assert.Equal(JsonValueKind.Number, root.GetProperty("amount").ValueKind);
        Assert.Equal(7.09m, root.GetProperty("amount").GetDecimal());
        Assert.Equal("Your code is ##", root.GetProperty("otpMessage").GetString());
    }

    [Fact]
    public async Task SendPin_ProductionPath_WhenNotTestMode()
    {
        settings.DotOtp = new DotOtpSettings { BaseUrl = "https://dot-jo.biz/", PartnerId = "x", Username = "u", Password = "p", IsTestMode = false };
        handler.ResponseBody = """{"resultCode":"0","resultDesc":"ok","otpId":"otp-1"}""";

        await CreateGateway().SendPinAsync(SendRequest(), CancellationToken.None);

        Assert.Equal("https://dot-jo.biz/lb2/PartnersDirectBilling/otp/send/", handler.Requests[0].Request.RequestUri!.ToString());
    }

    [Fact]
    public async Task SendPin_201WithOtpId_IsSuccess()
    {
        handler.StatusCode = HttpStatusCode.Created;
        handler.ResponseBody = """{"resultCode":"0","resultDesc":"The request has been processed","otpId":"otp-1501376308333-e1f6d79d"}""";

        var result = await CreateGateway().SendPinAsync(SendRequest(), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.True(result.Value.IsSuccess);
        Assert.Equal("otp-1501376308333-e1f6d79d", result.Value.OtpId);
    }

    [Fact]
    public async Task SendPin_200InsufficientBalance_ReturnsCode1004()
    {
        handler.ResponseBody = """{"otpId":"otp-1789996483613-c96f1ed1","resultCode":"1004","resultDesc":"Insufficient balance"}""";

        var result = await CreateGateway().SendPinAsync(SendRequest(), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.False(result.Value.IsSuccess);
        Assert.Equal("1004", result.Value.ResultCode);
    }

    [Fact]
    public async Task SendPin_400WithBody1008_ReturnsCode1008NotFailure()
    {
        handler.StatusCode = HttpStatusCode.BadRequest;
        handler.ResponseBody = """{"resultCode":"1008","resultDesc":"Invalid request"}""";

        var result = await CreateGateway().SendPinAsync(SendRequest(), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("1008", result.Value.ResultCode);
    }

    [Fact]
    public async Task CheckPin_PostsOtpIdAndPin_ToCheckPath()
    {
        handler.ResponseBody = """{"resultCode":"0","resultDesc":"successfully charged","dotTransId":"otp-1"}""";

        await CreateGateway().CheckPinAsync("otp-1", "12345", CancellationToken.None);

        var (request, body) = Assert.Single(handler.Requests);
        Assert.Equal("https://dot-jo.biz/lb2/PartnersDirectBilling-Staging/otp/check/", request.RequestUri!.ToString());
        using var json = JsonDocument.Parse(body);
        Assert.Equal("otp-1", json.RootElement.GetProperty("otpId").GetString());
        Assert.Equal("12345", json.RootElement.GetProperty("pin").GetString());
    }

    [Fact]
    public async Task CheckPin_Charged_ReturnsTrimmedDotTransId()
    {
        handler.ResponseBody = """{"resultCode":"0","resultDesc":"successfully charged","dotTransId":" otp-1501376308333-e1f6d79d"}""";

        var result = await CreateGateway().CheckPinAsync("otp-1", "12345", CancellationToken.None);

        Assert.True(result.Value.IsCharged);
        Assert.Equal("otp-1501376308333-e1f6d79d", result.Value.DotTransId);
    }

    [Fact]
    public async Task CheckPin_Timeout_ReturnsProviderUnavailable()
    {
        handler.ThrowOnSend = new TaskCanceledException("timeout");

        var result = await CreateGateway().CheckPinAsync("otp-1", "12345", CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal("DotOtp.ProviderUnavailable", result.Error.Code);
    }

    [Fact]
    public async Task CheckPin_HtmlBody_ReturnsProviderUnavailable()
    {
        handler.StatusCode = HttpStatusCode.BadGateway;
        handler.ResponseBody = "<html>bad gateway</html>";

        var result = await CreateGateway().CheckPinAsync("otp-1", "12345", CancellationToken.None);

        Assert.True(result.IsFailure);
        Assert.Equal("DotOtp.ProviderUnavailable", result.Error.Code);
    }

    [Fact]
    public async Task CheckPin_JsonWithoutResultCode_ReturnsProviderUnavailable()
    {
        handler.ResponseBody = """{"error":"forbidden"}""";

        var result = await CreateGateway().CheckPinAsync("otp-1", "12345", CancellationToken.None);

        Assert.True(result.IsFailure);
    }
}
