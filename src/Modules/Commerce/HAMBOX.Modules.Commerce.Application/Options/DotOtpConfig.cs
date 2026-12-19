using System.Text.Json;
using System.Text.RegularExpressions;
using HAMBOX.SharedKernel.Errors;
using HAMBOX.SharedKernel.Results;

namespace HAMBOX.Modules.Commerce.Application.Options;

/// <summary>
/// One mobile wallet offered through DOT's OTP API (<c>/otp/send/</c> + <c>/otp/check/</c>). Wallets are
/// data, not code: they live in the <c>dototp</c> gateway row's <c>AdditionalConfigJson</c>, so adding a
/// country only needs DOT-issued opIds and an admin edit — see the design doc
/// <c>docs/superpowers/specs/2026-12-19-dot-otp-wallets-design.md</c>.
/// </summary>
/// <param name="CurrencyPerUsd">How many units of <paramref name="Currency"/> one USD buys; HAMBOX prices stay USD and only the wallet charge is converted.</param>
/// <param name="ServiceId">Overrides the gateway's default ServiceId for this wallet when DOT assigns one per country/operator.</param>
public sealed record DotOtpWallet(
    string Key,
    string NameEn,
    string NameAr,
    int OpId,
    string Country,
    string Currency,
    decimal CurrencyPerUsd,
    decimal? MinAmount,
    int OtpValiditySeconds,
    string MsisdnPrefix,
    string? ServiceId,
    bool Enabled);

public sealed record DotOtpConfig(string OtpMessage, string? OtpMessageAr, IReadOnlyList<DotOtpWallet> Wallets)
{
    public DotOtpWallet? FindEnabled(string? key) =>
        string.IsNullOrWhiteSpace(key)
            ? null
            : Wallets.FirstOrDefault(w => w.Enabled && string.Equals(w.Key, key.Trim(), StringComparison.OrdinalIgnoreCase));

    public DotOtpWallet? FindByOpId(string? operatorId) =>
        int.TryParse(operatorId, out var opId) ? Wallets.FirstOrDefault(w => w.OpId == opId) : null;
}

public static partial class DotOtpConfigParser
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
    };

    public static Result<DotOtpConfig> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return Result.Failure<DotOtpConfig>(new Error("DotOtp.Config.Missing", "The DOT OTP wallet configuration is empty."));
        }

        RawConfig? raw;
        try
        {
            raw = JsonSerializer.Deserialize<RawConfig>(json, JsonOptions);
        }
        catch (JsonException ex)
        {
            return Result.Failure<DotOtpConfig>(new Error("DotOtp.Config.InvalidJson", $"The DOT OTP wallet configuration is not valid JSON: {ex.Message}"));
        }

        if (raw is null)
        {
            return Result.Failure<DotOtpConfig>(new Error("DotOtp.Config.InvalidJson", "The DOT OTP wallet configuration is not a JSON object."));
        }

        if (string.IsNullOrWhiteSpace(raw.OtpMessage) || !raw.OtpMessage.Contains("##", StringComparison.Ordinal)
            || (!string.IsNullOrWhiteSpace(raw.OtpMessageAr) && !raw.OtpMessageAr.Contains("##", StringComparison.Ordinal)))
        {
            return Result.Failure<DotOtpConfig>(new Error(
                "DotOtp.Config.OtpMessageMissingPlaceholder",
                "The SMS text must contain ## where DOT inserts the PIN code."));
        }

        var wallets = new List<DotOtpWallet>();
        var seenKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var w in raw.Wallets ?? [])
        {
            if (w is null)
            {
                return Result.Failure<DotOtpConfig>(new Error("DotOtp.Config.InvalidWallet", "The wallet list contains an empty entry."));
            }

            var key = w.Key?.Trim() ?? string.Empty;
            var problem =
                key.Length == 0 ? "key is required"
                : string.IsNullOrWhiteSpace(w.NameEn) ? "nameEn is required"
                : w.OpId <= 0 ? "opId must be a positive number"
                : !CountryPattern().IsMatch(w.Country ?? string.Empty) ? "country must be a 2-letter ISO code"
                : !CurrencyPattern().IsMatch(w.Currency ?? string.Empty) ? "currency must be a 3-letter ISO code"
                : w.CurrencyPerUsd <= 0 ? "currencyPerUsd must be greater than 0"
                : w.MinAmount is < 0 ? "minAmount cannot be negative"
                : w.OtpValiditySeconds <= 0 ? "otpValiditySeconds must be greater than 0"
                : !PrefixPattern().IsMatch(w.MsisdnPrefix ?? string.Empty) ? "msisdnPrefix must be 1-4 digits"
                : null;

            if (problem is not null)
            {
                return Result.Failure<DotOtpConfig>(new Error(
                    "DotOtp.Config.InvalidWallet",
                    $"Wallet '{(key.Length == 0 ? "(no key)" : key)}': {problem}."));
            }

            if (!seenKeys.Add(key))
            {
                return Result.Failure<DotOtpConfig>(new Error(
                    "DotOtp.Config.DuplicateWalletKey",
                    $"Wallet key '{key}' is used more than once."));
            }

            wallets.Add(new DotOtpWallet(
                key,
                w.NameEn!.Trim(),
                string.IsNullOrWhiteSpace(w.NameAr) ? w.NameEn!.Trim() : w.NameAr.Trim(),
                w.OpId,
                w.Country!.ToUpperInvariant(),
                w.Currency!.ToUpperInvariant(),
                w.CurrencyPerUsd,
                w.MinAmount,
                w.OtpValiditySeconds,
                w.MsisdnPrefix!,
                string.IsNullOrWhiteSpace(w.ServiceId) ? null : w.ServiceId.Trim(),
                w.Enabled ?? true));
        }

        return Result.Success(new DotOtpConfig(
            raw.OtpMessage,
            string.IsNullOrWhiteSpace(raw.OtpMessageAr) ? null : raw.OtpMessageAr,
            wallets));
    }

    [GeneratedRegex("^[A-Za-z]{2}$")]
    private static partial Regex CountryPattern();

    [GeneratedRegex("^[A-Za-z]{3}$")]
    private static partial Regex CurrencyPattern();

    [GeneratedRegex("^[0-9]{1,4}$")]
    private static partial Regex PrefixPattern();

    private sealed class RawConfig
    {
        public string? OtpMessage { get; init; }
        public string? OtpMessageAr { get; init; }
        public List<RawWallet>? Wallets { get; init; }
    }

    private sealed class RawWallet
    {
        public string? Key { get; init; }
        public string? NameEn { get; init; }
        public string? NameAr { get; init; }
        public int OpId { get; init; }
        public string? Country { get; init; }
        public string? Currency { get; init; }
        public decimal CurrencyPerUsd { get; init; }
        public decimal? MinAmount { get; init; }
        public int OtpValiditySeconds { get; init; }
        public string? MsisdnPrefix { get; init; }
        public string? ServiceId { get; init; }
        public bool? Enabled { get; init; }
    }
}

public static class DotOtpConfigDefaults
{
    /// <summary>
    /// Jordan seed (DOT, Dec 2026): opIds 215 Zain Cash, 126 Orange Money, 151 UWallet. Orange Money
    /// minimum 1 JOD and 1-minute OTP validity are DOT-confirmed; the 60 s validity for the other two
    /// is assumed until DOT says otherwise. 0.709 JOD per USD is the JOD peg.
    /// </summary>
    public const string JordanSeedJson = """
        {
          "otpMessage": "Your HAMBOX payment code is ##",
          "otpMessageAr": "رمز الدفع الخاص بك في HAMBOX هو ##",
          "wallets": [
            { "key": "zaincash-jo", "nameEn": "Zain Cash", "nameAr": "زين كاش", "opId": 215, "country": "JO", "currency": "JOD", "currencyPerUsd": 0.709, "minAmount": null, "otpValiditySeconds": 60, "msisdnPrefix": "962", "serviceId": null, "enabled": true },
            { "key": "orangemoney-jo", "nameEn": "Orange Money", "nameAr": "أورنج موني", "opId": 126, "country": "JO", "currency": "JOD", "currencyPerUsd": 0.709, "minAmount": 1.0, "otpValiditySeconds": 60, "msisdnPrefix": "962", "serviceId": null, "enabled": true },
            { "key": "uwallet-jo", "nameEn": "UWallet", "nameAr": "يو والت", "opId": 151, "country": "JO", "currency": "JOD", "currencyPerUsd": 0.709, "minAmount": null, "otpValiditySeconds": 60, "msisdnPrefix": "962", "serviceId": null, "enabled": true }
          ]
        }
        """;
}

public static class DotOtpAmount
{
    private static readonly HashSet<string> ThreeDecimalCurrencies = new(StringComparer.OrdinalIgnoreCase) { "JOD", "KWD", "BHD", "OMR" };

    public static int DecimalsFor(string currency) => ThreeDecimalCurrencies.Contains(currency) ? 3 : 2;

    public static decimal ToChargeAmount(decimal usd, DotOtpWallet wallet) =>
        Math.Round(usd * wallet.CurrencyPerUsd, DecimalsFor(wallet.Currency), MidpointRounding.AwayFromZero);
}
