namespace HAMBOX.Modules.Commerce.Application.Options;

/// <summary>
/// Settings for DOT's OTP API (send PIN / check PIN) — gateway key <c>dototp</c>, a distinct DOT
/// product from <see cref="DotSettings"/> (Egypt OTP landing page) and <see cref="DotFawrySettings"/>
/// (Egypt Direct Billing). Credentials come from the admin-managed gateway row (falling back to the
/// untracked <c>DotOtp</c> config section); the wallet table and SMS template come from the row's
/// <see cref="AdditionalConfigJson"/> — see <see cref="DotOtpConfigParser"/>.
/// </summary>
public sealed class DotOtpSettings
{
    public const string SectionName = "DotOtp";

    public string BaseUrl { get; init; } = "https://dot-jo.biz";

    public string PartnerId { get; init; } = string.Empty;

    /// <summary>Default DOT service id; a wallet's own <see cref="DotOtpWallet.ServiceId"/> overrides it.</summary>
    public string ServiceId { get; init; } = string.Empty;

    public string Username { get; init; } = string.Empty;

    public string Password { get; init; } = string.Empty;

    /// <summary>The gateway row's test-mode toggle: true sends to DOT's staging path.</summary>
    public bool IsTestMode { get; init; }

    public int RequestTimeoutSeconds { get; init; } = 15;

    public string? AdditionalConfigJson { get; init; }

    public string OtpPath => IsTestMode ? "/lb2/PartnersDirectBilling-Staging/otp/" : "/lb2/PartnersDirectBilling/otp/";

    public bool HasCredentials =>
        !string.IsNullOrWhiteSpace(PartnerId) && !string.IsNullOrWhiteSpace(Username) && !string.IsNullOrWhiteSpace(Password);
}
