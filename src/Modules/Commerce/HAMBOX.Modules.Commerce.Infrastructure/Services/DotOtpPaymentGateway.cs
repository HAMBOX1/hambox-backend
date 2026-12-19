using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json.Serialization;
using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Application.Errors;
using HAMBOX.Modules.Commerce.Application.Options;
using HAMBOX.SharedKernel.Results;
using Microsoft.Extensions.Logging;

namespace HAMBOX.Modules.Commerce.Infrastructure.Services;

/// <summary>
/// HTTP client for DOT's OTP API (send/check PIN). Never logs the Authorization header, MSISDN, PIN or
/// raw bodies — only operation names, HTTP status and result codes. Unlike the Fawry client, a 4xx/5xx
/// response with a JSON <c>resultCode</c> body is a real DOT answer (1008 comes with 400, 1009 with 500)
/// and is returned as such; only transport problems become <see cref="CommerceErrors.DotOtpProviderUnavailable"/>.
/// </summary>
internal sealed class DotOtpPaymentGateway(
    HttpClient httpClient,
    IPaymentGatewayConfigurationProvider settingsProvider,
    ILogger<DotOtpPaymentGateway> logger) : IDotOtpPaymentGateway, IPaymentGateway
{
    public string GatewayKey => "dototp";

    /// <summary>
    /// DOT exposes no ping endpoint; a check call with a made-up otpId exercises reachability, the IP
    /// whitelist and Basic auth. Any parseable DOT answer counts as "reachable".
    /// </summary>
    public async Task<PaymentGatewayTestResult> TestConnectionAsync(CancellationToken cancellationToken = default)
    {
        var result = await CheckPinAsync($"test-{Guid.NewGuid():N}", "0000", cancellationToken);
        return result.IsSuccess
            ? PaymentGatewayTestResult.Success($"DOT responded (resultCode {result.Value.ResultCode}: {result.Value.ResultDesc}).")
            : PaymentGatewayTestResult.Failure(result.Error.Description);
    }

    public async Task<Result<DotOtpSendResult>> SendPinAsync(DotOtpSendRequest request, CancellationToken cancellationToken = default)
    {
        var settings = await settingsProvider.GetDotOtpSettingsAsync(cancellationToken);
        var body = new SendBody
        {
            Msisdn = request.Msisdn,
            OpId = request.OpId,
            ServiceId = request.ServiceId,
            PartnerTransId = request.PartnerTxId,
            Amount = request.Amount,
            OtpMessage = request.OtpMessage,
        };

        var result = await PostAsync(settings, "send", body, cancellationToken);
        if (result.IsFailure)
        {
            return Result.Failure<DotOtpSendResult>(result.Error);
        }

        logger.LogInformation("DOT OTP send returned resultCode {ResultCode} for partnerTransId {PartnerTxId}.", result.Value.ResultCode, request.PartnerTxId);
        return Result.Success(new DotOtpSendResult(result.Value.ResultCode!, result.Value.ResultDesc ?? string.Empty, result.Value.OtpId?.Trim()));
    }

    public async Task<Result<DotOtpCheckResult>> CheckPinAsync(string otpId, string pin, CancellationToken cancellationToken = default)
    {
        var settings = await settingsProvider.GetDotOtpSettingsAsync(cancellationToken);
        var result = await PostAsync(settings, "check", new CheckBody { OtpId = otpId, Pin = pin }, cancellationToken);
        if (result.IsFailure)
        {
            return Result.Failure<DotOtpCheckResult>(result.Error);
        }

        logger.LogInformation("DOT OTP check returned resultCode {ResultCode} for otpId {OtpId}.", result.Value.ResultCode, otpId);
        var dotTransId = string.IsNullOrWhiteSpace(result.Value.DotTransId) ? null : result.Value.DotTransId.Trim();
        return Result.Success(new DotOtpCheckResult(result.Value.ResultCode!, result.Value.ResultDesc ?? string.Empty, dotTransId));
    }

    private async Task<Result<ResponseBody>> PostAsync<TBody>(DotOtpSettings settings, string operation, TBody body, CancellationToken cancellationToken)
    {
        var url = $"{settings.BaseUrl.TrimEnd('/')}/{settings.OtpPath.Trim('/')}/{operation}/";
        using var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Authorization = new AuthenticationHeaderValue(
            "Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{settings.Username}:{settings.Password}")));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Add("PartnerId", settings.PartnerId);

        HttpResponseMessage response;
        try
        {
            response = await httpClient.SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            logger.LogWarning("DOT OTP {Operation} timed out.", operation);
            return Result.Failure<ResponseBody>(CommerceErrors.DotOtpProviderUnavailable);
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "DOT OTP {Operation} request failed.", operation);
            return Result.Failure<ResponseBody>(CommerceErrors.DotOtpProviderUnavailable);
        }

        using (response)
        {
            if (response.StatusCode is HttpStatusCode.Redirect or HttpStatusCode.MovedPermanently or HttpStatusCode.Found)
            {
                logger.LogWarning("DOT OTP {Operation} returned an unexpected redirect.", operation);
                return Result.Failure<ResponseBody>(CommerceErrors.DotOtpProviderUnavailable);
            }

            ResponseBody? parsed;
            try
            {
                parsed = await response.Content.ReadFromJsonAsync<ResponseBody>(cancellationToken);
            }
            catch (Exception ex) when (ex is System.Text.Json.JsonException or NotSupportedException)
            {
                logger.LogWarning("DOT OTP {Operation} returned HTTP {StatusCode} with an unparseable body.", operation, (int)response.StatusCode);
                return Result.Failure<ResponseBody>(CommerceErrors.DotOtpProviderUnavailable);
            }

            if (parsed is null || string.IsNullOrWhiteSpace(parsed.ResultCode))
            {
                logger.LogWarning("DOT OTP {Operation} returned HTTP {StatusCode} without a resultCode.", operation, (int)response.StatusCode);
                return Result.Failure<ResponseBody>(CommerceErrors.DotOtpProviderUnavailable);
            }

            return Result.Success(parsed);
        }
    }

    private sealed class SendBody
    {
        [JsonPropertyName("msisdn")]
        public string Msisdn { get; init; } = string.Empty;

        [JsonPropertyName("opId")]
        public int OpId { get; init; }

        [JsonPropertyName("serviceId")]
        public string ServiceId { get; init; } = string.Empty;

        [JsonPropertyName("partnerTransId")]
        public string PartnerTransId { get; init; } = string.Empty;

        [JsonPropertyName("amount")]
        public decimal Amount { get; init; }

        [JsonPropertyName("otpMessage")]
        public string OtpMessage { get; init; } = string.Empty;
    }

    private sealed class CheckBody
    {
        [JsonPropertyName("otpId")]
        public string OtpId { get; init; } = string.Empty;

        [JsonPropertyName("pin")]
        public string Pin { get; init; } = string.Empty;
    }

    private sealed class ResponseBody
    {
        [JsonPropertyName("resultCode")]
        [JsonConverter(typeof(StringOrNumberConverter))]
        public string? ResultCode { get; init; }

        [JsonPropertyName("resultDesc")]
        public string? ResultDesc { get; init; }

        [JsonPropertyName("otpId")]
        public string? OtpId { get; init; }

        [JsonPropertyName("dotTransId")]
        public string? DotTransId { get; init; }
    }

    /// <summary>DOT documents resultCode as a string, but tolerate a bare number rather than treating it as an unknown outcome.</summary>
    private sealed class StringOrNumberConverter : JsonConverter<string?>
    {
        public override string? Read(ref System.Text.Json.Utf8JsonReader reader, Type typeToConvert, System.Text.Json.JsonSerializerOptions options) =>
            reader.TokenType switch
            {
                System.Text.Json.JsonTokenType.String => reader.GetString(),
                System.Text.Json.JsonTokenType.Number => reader.TryGetInt64(out var n) ? n.ToString(System.Globalization.CultureInfo.InvariantCulture) : reader.GetDecimal().ToString(System.Globalization.CultureInfo.InvariantCulture),
                System.Text.Json.JsonTokenType.Null => null,
                _ => throw new System.Text.Json.JsonException("resultCode must be a string or number."),
            };

        public override void Write(System.Text.Json.Utf8JsonWriter writer, string? value, System.Text.Json.JsonSerializerOptions options) =>
            writer.WriteStringValue(value);
    }
}
