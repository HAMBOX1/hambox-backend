namespace HAMBOX.Modules.Commerce.Application.Services.DotOtp;

/// <summary>
/// Normalises a customer-typed mobile number into the international digits-only form DOT expects
/// (e.g. <c>962791234567</c>) for a wallet's <c>msisdnPrefix</c>, and rejects numbers from other countries
/// before anything is sent to DOT.
/// </summary>
public static class DotOtpMsisdn
{
    private const int MaxNationalLength = 10;

    public static bool TryNormalize(string? input, string prefix, out string msisdn)
    {
        msisdn = string.Empty;
        if (string.IsNullOrWhiteSpace(input) || string.IsNullOrWhiteSpace(prefix))
        {
            return false;
        }

        var value = new string(input.Where(c => !char.IsWhiteSpace(c) && c is not '-' and not '(' and not ')' and not '.').Select(ToAsciiDigit).ToArray());
        var international = false;
        if (value.StartsWith('+'))
        {
            value = value[1..];
            international = true;
        }
        else if (value.StartsWith("00", StringComparison.Ordinal))
        {
            value = value[2..];
            international = true;
        }

        if (value.Length == 0 || !value.All(char.IsAsciiDigit))
        {
            return false;
        }

        if (!value.StartsWith(prefix, StringComparison.Ordinal))
        {
            if (international)
            {
                return false; // an explicit international number for another country
            }

            if (value.StartsWith('0'))
            {
                value = value[1..];
            }

            if (value.Length > MaxNationalLength)
            {
                return false; // too long to be a national number: another country's international form
            }

            value = prefix + value;
        }

        if (value.StartsWith(prefix + "0", StringComparison.Ordinal))
        {
            value = prefix + value[(prefix.Length + 1)..]; // "+962 079…": the local 0 is not part of the international number
        }

        if (value.Length is < 11 or > 15)
        {
            return false;
        }

        msisdn = value;
        return true;
    }

    /// <summary>Arabic keyboards type ٠-٩ (or ۰-۹); DOT only understands 0-9.</summary>
    private static char ToAsciiDigit(char c) => char.IsDigit(c) ? (char)('0' + (int)char.GetNumericValue(c)) : c;
}
