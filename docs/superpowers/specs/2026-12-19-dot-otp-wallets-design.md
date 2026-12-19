# DOT OTP Wallets (multi-country) — Design

Date: 2026-12-19 · Status: draft, awaiting approval

## Intent

Let customers pay with local mobile wallets through DOT's **OTP API** (`/otp/send/` + `/otp/check/`).
First market: **Jordan** — Zain Cash, Orange Money, UWallet. The user's explicit goal: build it so
**more countries/wallets can be added later without code changes** ("عشان نربط باقي الدول").

Source: DOT "OTP API" PDF + DOT's Jordan flow notes (Dec 2026). DOT will help test once integrated.

## Goals

- One new gateway, `dototp` ("DOT OTP Wallets"), separate from the existing `dot` (Egypt OTP
  landing page) and `dotfawry` (Egypt Direct Billing). Existing gateways are untouched.
- Wallets are **data, not code**: each wallet = a row in the gateway's config (opId, country,
  currency, rate, minimum, OTP validity). Adding a country = admin adds rows + DOT gives opIds.
- In-page flow: pick wallet → enter mobile → receive SMS PIN → enter PIN → paid.
- Payment confirmed **only** on `/otp/check/` `resultCode "0"`.

## Non-goals

- No JOD (or any new) storefront currency. Prices stay USD; only the wallet charge is converted.
- No changes to the Egyptian DOT gateways.
- No refunds via API (DOT's OTP API has none).

## Anti-goals (failure even if it "works")

- Ever confirming an order without `resultCode "0"` from check.
- Silently failing an order whose check call timed out — the customer may have been charged.
- Hardcoding Jordan anywhere in the flow logic (opIds/currency only live in seed data).

## Constraints (from DOT)

- Basic auth + `PartnerId` header on every call; our server IP must be whitelisted by DOT.
- Staging: `https://dot-jo.biz/lb2/PartnersDirectBilling-Staging/otp/…`, production: `…/PartnersDirectBilling/otp/…`.
- `otpMessage` must contain `##`. `partnerTransId` must be unique per send.
- No webhook, no transaction-status lookup: the check response is the only proof of payment.
- Orange Money: OTP valid 1 minute; min amount 1 JOD; **insufficient balance (1004) comes back on send**, not check.
- opIds: 151 UWallet, 215 Zain Cash, 126 Orange Money.
- Send codes: 0 ok, 1003 too many attempts, 1004 insufficient balance (Orange), 1005 operator error,
  1007 invalid price point, 1008 invalid request, 1009 internal, 1010 blacklisted, 1011 invalid MSISDN.
- Check codes: 0 charged, 1001 wrong PIN, 1002 timed out, 1003 too many attempts, 1004 insufficient
  balance, 1005 operator error, 1008 invalid request, 1009 internal.

## Approaches considered

1. **Hardcode Jordan like Fawry** (enum of opIds, fixed JOD resolver). Fastest, but every new country
   is a code change + deploy. Rejected — contradicts the stated goal.
2. **Full JOD storefront currency** (display, profile, catalog import, rates). Large cross-cutting
   change, not needed to take payments. Rejected by the user in favour of charge-only conversion.
3. **Data-driven wallet table on one generic `dototp` gateway** — chosen. Reuses the existing
   `PaymentGatewayConfiguration` row (`AdditionalConfigJson` holds the wallet table + SMS template),
   so no schema change for config; new country = new rows.

## Design

### Configuration (`dototp` gateway row)

Credential slots, same mapping as the other DOT gateways: `BaseUrl` (default `https://dot-jo.biz`),
`AccountId` = PartnerId, `SecondaryId` = default ServiceId, `ApiKey` = username, `ApiSecret` = password.
`IsTestMode` switches the path between `-Staging` and production.

`AdditionalConfigJson`:

```json
{
  "otpMessage": "Your HAMBOX payment code is ##",
  "otpMessageAr": "رمز الدفع الخاص بك في HAMBOX هو ##",
  "wallets": [
    { "key": "zaincash-jo",    "nameEn": "Zain Cash",    "nameAr": "زين كاش",     "opId": 215, "country": "JO", "currency": "JOD", "currencyPerUsd": 0.709, "minAmount": null, "otpValiditySeconds": 60, "msisdnPrefix": "962", "serviceId": null, "enabled": true },
    { "key": "orangemoney-jo", "nameEn": "Orange Money", "nameAr": "أورنج موني", "opId": 126, "country": "JO", "currency": "JOD", "currencyPerUsd": 0.709, "minAmount": 1.0,  "otpValiditySeconds": 60, "msisdnPrefix": "962", "serviceId": null, "enabled": true },
    { "key": "uwallet-jo",     "nameEn": "UWallet",      "nameAr": "يو والت",     "opId": 151, "country": "JO", "currency": "JOD", "currencyPerUsd": 0.709, "minAmount": null, "otpValiditySeconds": 60, "msisdnPrefix": "962", "serviceId": null, "enabled": true }
  ]
}
```

- `serviceId` per wallet overrides the gateway default (DOT may assign per-country service IDs).
- Saving is validated: `otpMessage` contains `##`, unique keys, opId > 0, rate > 0, 3-letter currency, ISO-2 country.
- Seeded by a migration/SQL script with the Jordan rows above, **disabled** gateway, no credentials.

### Checkout availability

- Checkout configuration returns the enabled `dototp` wallets (key, names, country, currency,
  rate, minAmount, msisdnPrefix) when the gateway is enabled and PartnerId/credentials are set.
- The checkout page shows a wallet only when the **billing country** matches the wallet's `country`.
- Charge amount = order USD total × `currencyPerUsd`, rounded to 3 decimals for JOD
  (fils; rounding precision derived from currency: JOD/KWD/BHD/OMR 3, else 2). Shown on the button:
  "You will be charged 7.090 JOD".
- Below `minAmount` → wallet shown disabled with "Minimum 1 JOD for Orange Money"; server enforces it too.

### Flow & endpoints

1. `POST payments/dot-otp/initiate` `{ wallet, phoneNumber, email, country, … }` (same validations as
   Fawry: auth, blocklist, cart/limits, pricing, coupons, stars, legal acceptance).
   - Normalise MSISDN: strip `+`/spaces/leading `00`; a local `07…` becomes `962 7…` using `msisdnPrefix`; must start with the prefix.
   - Create Pending order + attempt (`Provider = "DotOtp"`, `OperatorId` = opId, expected amount/currency), save, hold stock.
   - Call `/otp/send/`. On `"0"`: store `otpId` (attempt `ProviderReferenceCode`), return
     `{ paymentAttemptId, orderId, maskedMsisdn, otpExpiresOnUtc, resendAvailableOnUtc }`.
   - On any other code: mark attempt Failed with the code, release stock, return a mapped error
     (1004 insufficient balance, 1010 blacklisted, 1011 invalid number, 1003 too many attempts, else generic).
2. `POST payments/dot-otp/{attemptId}/confirm` `{ pin }` — only the order's owner; attempt must be Pending.
   - Attempt → `Verifying`, call `/otp/check/`.
   - `"0"` → finalize through one verification service (same side effects as Fawry success: order
     completed, inventory, promotions, stars, referral, email, cart cleared). Store `dotTransId`.
   - `1001` wrong PIN → back to Pending, return `InvalidPin` (customer retries).
   - `1002` timed out → back to Pending, return `OtpExpired` (customer can resend).
   - `1003/1004/1005/1008` → Failed with mapped message; the 5th wrong PIN also closes the payment.
   - Anything else, `1009` included → Verifying (it does not say whether the wallet was debited); staff are
     alerted and settle it from the order page after asking DOT.
   - A charge is saved before any side effect; if a later step fails the order is held for manual review.
   - **Network error / timeout / 5xx with no body** → attempt stays `Verifying`; customer sees
     "We're confirming your payment — don't pay again; support will contact you"; admin sees it in the
     payments list as needing review. Never auto-failed, never auto-completed.
3. `POST payments/dot-otp/{attemptId}/resend` — new `partnerTransId`, new `otpId`, only after the
   previous OTP's expiry, max 3 sends per attempt.
4. `GET payments/dot-otp/{attemptId}` — status for page reload.

Abandoned attempts: a reconcile job expires Pending attempts past the order reservation timeout and
releases stock (no DOT call possible). `Verifying` attempts are left for admin review.

### Frontend

- Checkout: wallets listed by billing country (from config, not hardcoded), generic wallet icon with
  optional known logos by key.
- After initiate: PIN step on the same page — masked number, 4–6 digit input, countdown from
  `otpExpiresOnUtc`, Resend button when allowed, Change number (cancels back to step 1).
- Success → existing order confirmation page. All messages in EN + AR.
- Admin `dototp` gateway page: standard credentials + staging/production toggle, SMS template
  fields, and an editable wallets table (add/edit/disable rows).

### Logging / security

- Never log full MSISDN, PIN, or credentials; mask MSISDN (existing `MsisdnMasker`).
- Log every DOT request/response code with partnerTransId/otpId into the existing payment events table.
- Confirm endpoint rate-limited per attempt (DOT also returns 1003).

## Calls made by Claude (please check)

- Gateway key `dototp`, provider name `DotOtp`; wallets stored in `AdditionalConfigJson` (no schema change).
- Wallet shown by **billing country**, not geo-IP.
- Rate is per wallet row (`currencyPerUsd`), default 0.709 for JOD.
- JOD rounded to 3 decimals; if DOT rejects 3 decimals during testing we switch to 2.
- OTP validity 60 s for all three wallets until DOT says otherwise for Zain Cash / UWallet.
- Max 3 PIN sends per attempt.
- Timed-out check → admin review, not auto-fail.

## Left to the builder

Exact class/file names, EF config, unit tests per result code, UI styling within the existing checkout.
