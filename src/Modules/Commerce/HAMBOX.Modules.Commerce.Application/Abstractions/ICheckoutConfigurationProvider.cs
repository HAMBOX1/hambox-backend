namespace HAMBOX.Modules.Commerce.Application.Abstractions;

public interface ICheckoutConfigurationProvider
{
    bool IsDevelopmentCheckoutEnabled { get; }

    /// <summary>Whether DOT checkout has its required non-secret/secret settings populated. Does not guarantee <see cref="IDotPricePointResolver"/> is configured — see that interface for why pricing is a separate, still-unresolved question.</summary>
    bool IsDotCheckoutEnabled { get; }

    /// <summary>Whether DOT Fawry checkout has its required non-secret/secret settings populated. Does not guarantee <see cref="IDotFawryChargeAmountResolver"/> is configured — see that interface for why the charge currency is a separate, still-unresolved question. A distinct DOT product from <see cref="IsDotCheckoutEnabled"/>.</summary>
    bool IsDotFawryCheckoutEnabled { get; }

    /// <summary>Whether Cryptomus checkout has its required non-secret/secret settings populated.</summary>
    bool IsCryptomusCheckoutEnabled { get; }

    /// <summary>Whether OxaPay checkout has its required settings populated. A second, independent crypto gateway alongside Cryptomus.</summary>
    bool IsOxaPayCheckoutEnabled { get; }

    /// <summary>Enabled DOT OTP wallets (gateway <c>dototp</c>); empty unless the gateway is enabled, has credentials and a valid wallet config.</summary>
    IReadOnlyList<HAMBOX.Modules.Commerce.Application.Contracts.DotOtpWalletOptionDto> DotOtpWallets { get; }
}
