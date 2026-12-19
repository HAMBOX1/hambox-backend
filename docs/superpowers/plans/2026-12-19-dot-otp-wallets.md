# DOT OTP Wallets (multi-country) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add a data-driven `dototp` payment gateway (DOT OTP API send/check PIN) with Jordan's Zain Cash, Orange Money and UWallet as the first wallets, addable per country from the admin dashboard.

**Architecture:** A new sibling of the existing `dotfawry` integration in the Commerce module. Wallets live as JSON in the gateway row's `AdditionalConfigJson`. Initiate creates a Pending order + `PaymentAttempt` (provider `DotOtp`) and calls `/otp/send/`. Confirm calls `/otp/check/` and finalizes only on `resultCode "0"`. Angular checkout lists wallets by billing country and opens a PIN page.

**Tech Stack:** .NET 10, EF Core (SQL Server), MediatR, xUnit; Angular 21 + signals, vitest, ngx-translate JSON (`public/assets/i18n/{en,ar}.json`).

**Spec:** `docs/superpowers/specs/2026-12-19-dot-otp-wallets-design.md`

## Global Constraints

- Build/test with `/c/Users/Eng-Loay/dotnet10/dotnet` and `DOTNET_ROOT=/c/Users/Eng-Loay/dotnet10` (system SDK is 8.0).
- `git pull --ff-only` both repos before starting and before every push. Commit by path; never push or deploy without the user's go-ahead.
- Do not modify `dot` / `dotfawry` behaviour. Prices stay USD; only the wallet charge is converted.
- Gateway key `dototp`, display name `DOT OTP Wallets`, provider string `DotOtp`, order payment method `dot-otp`.
- Staging path `/lb2/PartnersDirectBilling-Staging/otp/`, production path `/lb2/PartnersDirectBilling/otp/`, chosen by the row's `IsTestMode`. Default BaseUrl `https://dot-jo.biz`.
- Headers on every call: `Authorization: Basic base64(user:pass)`, `PartnerId`, `Accept: application/json`.
- `otpMessage` must contain `##`. `partnerTransId` is unique per send (40 lowercase hex chars, like Fawry).
- Jordan seed: Zain Cash 215, Orange Money 126 (minAmount 1.0), UWallet 151; all `JO`, `JOD`, `currencyPerUsd` 0.709, `otpValiditySeconds` 60, `msisdnPrefix` "962". Gateway seeded **disabled**, no credentials.
- Payment confirmed only on check `resultCode "0"`. A check call that fails at the transport level leaves the attempt in `Verifying` (never auto-failed, never auto-completed).
- Max 3 sends per attempt. Resend only after the current OTP's expiry.
- Never log full MSISDN, PIN or credentials; use `MsisdnMasker`.
- Currency decimals: JOD, KWD, BHD, OMR → 3; everything else → 2 (`MidpointRounding.AwayFromZero`).

## Review Focus

1. **Admin "Save" on the general form currently sends `additionalConfigJson: null`, which wipes the wallet table.** Saving must preserve it (Task 9 test).
2. **Local Jordanian number formats** (`0791234567`, `+962 79 123 4567`, `00962791234567`, `791234567`) must all normalise to `962791234567`; a number from another country must be rejected before calling DOT (Task 1 tests).
3. **Double-submitting the PIN** (double click, or two tabs) must not call `/otp/check/` twice or finalize twice: the guarded `Pending → Verifying` claim decides (Task 5 test).
4. **Another user's attempt id** on confirm/resend/status returns not-found (Task 5 test).
5. **Malformed or hand-edited wallet JSON** must not break checkout for other gateways: invalid config → the `dototp` wallets are hidden and an error is logged; the admin save is rejected with a message (Task 1 + Task 6 tests).

---

### Task 1: Wallet config, amount conversion, MSISDN normalisation

**Files:**
- Create: `src/Modules/Commerce/HAMBOX.Modules.Commerce.Application/Options/DotOtpConfig.cs`
- Create: `src/Modules/Commerce/HAMBOX.Modules.Commerce.Application/Services/DotOtp/DotOtpMsisdn.cs`
- Test: `tests/HAMBOX.UnitTests/Commerce/DotOtp/DotOtpConfigTests.cs`, `DotOtpMsisdnTests.cs`

**Interfaces:**
- Produces:
  - `sealed record DotOtpWallet(string Key, string NameEn, string NameAr, int OpId, string Country, string Currency, decimal CurrencyPerUsd, decimal? MinAmount, int OtpValiditySeconds, string MsisdnPrefix, string? ServiceId, bool Enabled)`
  - `sealed record DotOtpConfig(string OtpMessage, string? OtpMessageAr, IReadOnlyList<DotOtpWallet> Wallets)` with `DotOtpWallet? FindEnabled(string key)` (case-insensitive key match, enabled only).
  - `static class DotOtpConfigParser { Result<DotOtpConfig> Parse(string? json); }` — camelCase JSON as in the spec. Errors: `DotOtp.Config.Missing`, `DotOtp.Config.InvalidJson`, `DotOtp.Config.OtpMessageMissingPlaceholder`, `DotOtp.Config.DuplicateWalletKey`, `DotOtp.Config.InvalidWallet` (description names the key and field).
  - `static class DotOtpConfigDefaults { const string JordanSeedJson; }` — the exact JSON from the spec (also used by the migration in Task 3).
  - `static class DotOtpAmount { decimal ToChargeAmount(decimal usd, DotOtpWallet wallet); int DecimalsFor(string currency); }`
  - `static class DotOtpMsisdn { bool TryNormalize(string? input, string prefix, out string msisdn); }`

- [ ] **Step 1: Write failing tests**

```csharp
[Fact] public void Parse_JordanSeed_ReturnsThreeEnabledWallets() {
    var cfg = DotOtpConfigParser.Parse(DotOtpConfigDefaults.JordanSeedJson).Value;
    Assert.Equal(new[] { 215, 126, 151 }, cfg.Wallets.Select(w => w.OpId));
    Assert.Equal(1.0m, cfg.FindEnabled("ORANGEMONEY-JO")!.MinAmount);
}
[Theory, InlineData(null), InlineData(""), InlineData("{")] public void Parse_MissingOrBadJson_Fails(string? json) => Assert.True(DotOtpConfigParser.Parse(json).IsFailure);
[Fact] public void Parse_MessageWithoutHashes_Fails() { /* otpMessage "code is" → Error.Code == "DotOtp.Config.OtpMessageMissingPlaceholder" */ }
[Fact] public void Parse_DuplicateKeys_Fails() { /* two "zaincash-jo" → "DotOtp.Config.DuplicateWalletKey" */ }
[Theory, InlineData("opId", 0), InlineData("currencyPerUsd", 0), InlineData("currency", "JD"), InlineData("country", "JOR")] public void Parse_InvalidWalletField_Fails(string field, object value) { /* → "DotOtp.Config.InvalidWallet" */ }
[Fact] public void FindEnabled_DisabledWallet_ReturnsNull() { }
[Fact] public void ToChargeAmount_Jod_RoundsTo3Decimals() => Assert.Equal(7.090m, DotOtpAmount.ToChargeAmount(10m, jordanWallet));
[Fact] public void ToChargeAmount_Jod_RoundsAwayFromZero() => Assert.Equal(0.355m, DotOtpAmount.ToChargeAmount(0.5m, jordanWallet)); // 0.3545
[Fact] public void DecimalsFor_Egp_Is2() => Assert.Equal(2, DotOtpAmount.DecimalsFor("EGP"));

[Theory]
[InlineData("0791234567"), InlineData("+962 79 123 4567"), InlineData("00962791234567"), InlineData("791234567"), InlineData("962791234567")]
public void TryNormalize_JordanFormats(string input) { Assert.True(DotOtpMsisdn.TryNormalize(input, "962", out var m)); Assert.Equal("962791234567", m); }
[Theory, InlineData("201001234567"), InlineData("+20 100 123 4567"), InlineData("12"), InlineData(""), InlineData("96279abc")]
public void TryNormalize_RejectsOtherCountriesAndGarbage(string input) => Assert.False(DotOtpMsisdn.TryNormalize(input, "962", out _));
```

- [ ] **Step 2: Run, expect compile failure**
Run: `dotnet test tests/HAMBOX.UnitTests --filter "FullyQualifiedName~Commerce.DotOtp"` → build error (types missing).

- [ ] **Step 3: Implement the types above.** Normalisation: strip spaces, dashes and parentheses; drop a leading `+` or `00`; if the result starts with `0`, replace that `0` with the prefix; if it lacks the prefix, prepend it; then require all digits, starting with the prefix, total length 11–15.

- [ ] **Step 4: Run the filter again → all pass.**

- [ ] **Step 5: Commit** — `git commit -m "feat(dototp): wallet config, amount conversion, msisdn normalisation" -- <files>`

---

### Task 2: Settings provider + DOT OTP HTTP client

**Files:**
- Create: `src/Modules/Commerce/HAMBOX.Modules.Commerce.Application/Options/DotOtpSettings.cs`
- Create: `src/Modules/Commerce/HAMBOX.Modules.Commerce.Application/Abstractions/IDotOtpPaymentGateway.cs`
- Create: `src/Modules/Commerce/HAMBOX.Modules.Commerce.Infrastructure/Services/DotOtpPaymentGateway.cs`
- Modify: `IPaymentGatewayConfigurationProvider` + `Infrastructure/Services/PaymentGatewayConfigurationProvider.cs` (add `GetDotOtpSettingsAsync`)
- Modify: `Infrastructure/Extensions/CommerceInfrastructureExtensions.cs` (typed HttpClient, register as `IPaymentGateway` like Fawry at lines 118–125; `services.Configure<DotOtpSettings>` section `"DotOtp"`)
- Test: `tests/HAMBOX.UnitTests/Commerce/DotOtp/DotOtpPaymentGatewayTests.cs` (+ `TestDoubles/StubHttpMessageHandler.cs` if the test project has none)

**Interfaces:**
- Consumes: `DotOtpConfigParser`, `DotOtpConfig` (Task 1).
- Produces:
  - `sealed class DotOtpSettings { BaseUrl; PartnerId; ServiceId; Username; Password; bool IsTestMode; int RequestTimeoutSeconds = 15; string? AdditionalConfigJson; string OtpPath => IsTestMode ? "/lb2/PartnersDirectBilling-Staging/otp/" : "/lb2/PartnersDirectBilling/otp/"; }`. Row mapping is the same as `GetDotFawrySettingsAsync` plus `IsTestMode` and `AdditionalConfigJson` from the row.
  - `interface IDotOtpPaymentGateway { Task<Result<DotOtpSendResult>> SendPinAsync(DotOtpSendRequest r, CancellationToken ct); Task<Result<DotOtpCheckResult>> CheckPinAsync(string otpId, string pin, CancellationToken ct); }`
  - `record DotOtpSendRequest(string PartnerTxId, int OpId, string ServiceId, string Msisdn, decimal Amount, string OtpMessage)`
  - `record DotOtpSendResult(string ResultCode, string ResultDesc, string? OtpId) { bool IsSuccess => ResultCode == "0" && !string.IsNullOrWhiteSpace(OtpId); }`
  - `record DotOtpCheckResult(string ResultCode, string ResultDesc, string? DotTransId) { bool IsCharged => ResultCode == "0"; }`
  - A transport failure (timeout, HttpRequestException, redirect, unparseable/empty body) → `Result.Failure(CommerceErrors.DotOtpProviderUnavailable)`. **Any parseable JSON body with a `resultCode` is a success Result**, including HTTP 400/500 bodies (DOT returns 1008 with 400 and 1009 with 500).

- [ ] **Step 1: Write failing tests** (stub handler records the request and returns a canned response)

```csharp
[Fact] SendPin_PostsSpecBody_ToStagingPathWhenTestMode() {
    // IsTestMode=true → URL "https://dot-jo.biz/lb2/PartnersDirectBilling-Staging/otp/send/"
    // body JSON: msisdn "962791234567", opId 215 (number), serviceId "svc", partnerTransId "p1", amount 7.09 (number), otpMessage contains "##"
    // headers: Authorization "Basic " + base64("u:p"), PartnerId "partner-1"
}
[Fact] SendPin_ProductionPath_WhenNotTestMode() { /* ".../PartnersDirectBilling/otp/send/" */ }
[Fact] SendPin_201WithOtpId_IsSuccess() { /* {"resultCode":"0","resultDesc":"...","otpId":"otp-1"} → IsSuccess, OtpId "otp-1" */ }
[Fact] SendPin_200InsufficientBalance_ReturnsCode1004() { /* Orange Money case from DOT's note */ }
[Fact] SendPin_400WithBody1008_ReturnsCode1008NotFailure() { }
[Fact] CheckPin_PostsOtpIdAndPin_ToCheckPath() { /* ".../otp/check/" body {"otpId":"otp-1","pin":"12345"} */ }
[Fact] CheckPin_Charged_ReturnsDotTransId() { }
[Fact] CheckPin_Timeout_ReturnsProviderUnavailable() { /* handler throws TaskCanceledException */ }
[Fact] CheckPin_HtmlBody_ReturnsProviderUnavailable() { }
```

- [ ] **Step 2: Run** `dotnet test tests/HAMBOX.UnitTests --filter "FullyQualifiedName~DotOtpPaymentGatewayTests"` → fails to compile.
- [ ] **Step 3: Implement**, modelled on `DotFawryPaymentGateway` (same `SendAsync` shape, but read the body for 4xx/5xx too). `GatewayKey => "dototp"`. `TestConnectionAsync` calls `CheckPinAsync("test-" + Guid, "0000")`: any parseable result → success ("DOT responded"), transport failure → failure. Add `CommerceErrors.DotOtpProviderUnavailable` and `DotOtpGatewayMisconfigured` following the existing DotFawry errors.
- [ ] **Step 4: Run → pass.**
- [ ] **Step 5: Commit** `feat(dototp): DOT OTP send/check HTTP client`

---

### Task 3: PaymentAttempt support, migration, seed row, deploy SQL

**Files:**
- Modify: `src/Modules/Commerce/HAMBOX.Modules.Commerce.Domain/Orders/PaymentAttempt.cs`
- Modify: the PaymentAttempt EF configuration in `Infrastructure/Configurations/` (two new columns)
- Create: migration `AddDotOtpGateway` (generate with the dotnet-ef command in memory/`reference_ef_migrations_tooling`), hand-edit `Up` to also `InsertData` the gateway row
- Create: `scripts/deploy-apply-dot-otp-gateway.sql`
- Test: `tests/HAMBOX.UnitTests/Commerce/DotOtp/PaymentAttemptDotOtpTests.cs`

**Interfaces:**
- Produces on `PaymentAttempt`:
  - `DateTimeOffset? OtpExpiresOnUtc { get; private set; }`, `int OtpSendCount { get; private set; }` (columns `OtpExpiresOnUtc datetimeoffset NULL`, `OtpSendCount int NOT NULL DEFAULT 0`)
  - `static PaymentAttempt CreatePendingDotOtp(Guid orderId, string partnerTxId, string operatorId, string serviceId, decimal expectedAmount, string expectedCurrency, string maskedMsisdn, DateTimeOffset expiresOnUtc, string? pendingPromotionsJson)` → `Provider = "DotOtp"`
  - `void RecordOtpSent(string partnerTxId, string otpId, DateTimeOffset otpExpiresOnUtc)` — sets `PartnerTxId`, `ProviderReferenceCode = otpId`, `OtpExpiresOnUtc`, increments `OtpSendCount`; throws unless `Status == Pending`.
- Seed row: id `40000000-0000-0000-0000-000000000005` (confirm 4 is not already taken by the cryptomus/oxapay rows; use the next free id), key `dototp`, name `DOT OTP Wallets`, `IsEnabled=0`, `IsTestMode=1`, `BaseUrl='https://dot-jo.biz'`, `AdditionalConfigJson = DotOtpConfigDefaults.JordanSeedJson`.

- [ ] **Step 1: Failing tests:** `CreatePendingDotOtp_SetsProviderDotOtp`, `RecordOtpSent_IncrementsCountAndReplacesPartnerTxId` (twice → count 2, latest otpId kept), `RecordOtpSent_WhenNotPending_Throws`.
- [ ] **Step 2: Run → fail.**  **Step 3: Implement the domain members + EF config.**  **Step 4: Run → pass.**
- [ ] **Step 5:** `dotnet build src/API/HAMBOX.API`, then generate the migration; add `InsertData` for the row; confirm the snapshot diff only touches PaymentAttempts.
- [ ] **Step 6:** Write the idempotent SQL: `IF COL_LENGTH(...) IS NULL ALTER TABLE ... ADD` for both columns; `IF NOT EXISTS (SELECT 1 FROM ...PaymentGatewayConfigurations WHERE GatewayKey='dototp') INSERT ...`; insert the migration id into `[<commerce schema>].__EFMigrationsHistory` with ProductVersion `10.0.9`. Copy the schema and table names from an existing `scripts/deploy-apply-*.sql`.
- [ ] **Step 7: Commit** `feat(dototp): payment attempt OTP fields, gateway seed migration and deploy SQL`

---

### Task 4: Initiate checkout (send PIN)

**Files:**
- Create: `Application/Features/Checkout/DotOtp/InitiateDotOtpCheckoutCommand.cs`, `...Handler.cs`, `...Validator.cs`
- Create: `Application/Contracts/DotOtpCheckoutDtos.cs`
- Create: `Application/Services/DotOtp/DotOtpResultCodes.cs`
- Test: `tests/HAMBOX.UnitTests/Commerce/DotOtp/InitiateDotOtpCheckoutCommandHandlerTests.cs` + `TestDoubles/DotOtpTestHarness.cs`, `FakeDotOtpPaymentGateway.cs` (clone the DotFawry harness/fakes)

**Interfaces:**
- Consumes: Tasks 1–3.
- Produces:
  - `record InitiateDotOtpCheckoutCommand(string Email, string Country, string PhoneNumber, string? CustomerName, string Wallet, string IpAddress, string UserAgent, string Language) : IRequest<Result<DotOtpPaymentStatusDto>>`
  - `record DotOtpPaymentStatusDto(Guid PaymentAttemptId, Guid OrderId, string Status, string WalletKey, string MaskedMsisdn, decimal ChargeAmount, string Currency, DateTimeOffset? OtpExpiresOnUtc, int SendsRemaining, string? FailureCode, Guid? CompletedOrderId)`, where `Status ∈ { "AwaitingPin", "Verifying", "Succeeded", "Failed", "Expired" }`. `WalletKey` is resolved from the attempt's `OperatorId` against the current config.
  - `static class DotOtpResultCodes { Error ToSendError(string code); Error ToCheckError(string code); }` → `CommerceErrors.DotOtp*`, codes: `DotOtp.InsufficientBalance` (1004), `DotOtp.TooManyAttempts` (1003), `DotOtp.Blacklisted` (1010), `DotOtp.InvalidMsisdn` (1011), `DotOtp.InvalidPin` (1001), `DotOtp.OtpExpired` (1002), `DotOtp.OperatorError` (everything else).

The handler follows `InitiateDotFawryCheckoutCommandHandler` step for step (auth, blocklist, cart, membership limit, line validation, purchase control, `BuildOrderAmountsAsync(cart, country, ct, "dototp")`, coupons, stars reserve, order `"dot-otp"`, persist before calling DOT, stock hold, legal acceptance). It differs in these places:
1. Load settings and parse config. Unknown or disabled wallet → `DotOtp.WalletUnavailable`. Wallet `Country` ≠ request country (case-insensitive) → `DotOtp.WalletNotAvailableInCountry`. Missing PartnerId/Username/Password → `DotOtpGatewayMisconfigured`. All of these happen **before** creating the order.
2. `DotOtpMsisdn.TryNormalize` fails → `DotOtp.InvalidMsisdn`, before creating the order.
3. `amount = DotOtpAmount.ToChargeAmount(totalUsd, wallet)`. Below `MinAmount` → `DotOtp.BelowMinimumAmount` (description includes the minimum and the currency), before creating the order.
4. ServiceId = `wallet.ServiceId ?? settings.ServiceId`. OtpMessage = `Language` starts with "ar" and `OtpMessageAr` is set ? `OtpMessageAr` : `OtpMessage`.
5. Send result `IsSuccess` → `RecordOtpSent(partnerTxId, otpId, now + OtpValiditySeconds)` and save; return AwaitingPin. Non-success code → `attempt.MarkFailed(code, desc)`, `order.MarkFailed()`, release the stock hold, audit row, save, return `ToSendError(code)`. Transport failure → the same, with reason `"TRANSPORT"` (nothing was charged at send time, so failing is safe).

- [ ] **Step 1: Failing tests**

```csharp
Handle_SendOk_CreatesPendingAttemptWithOtpIdAndExpiry()      // Provider "DotOtp", OperatorId "215", ProviderReferenceCode "otp-1", ExpectedAmount 7.090, ExpectedCurrency "JOD", OtpSendCount 1, Status "AwaitingPin", SendsRemaining 2
Handle_SendsNormalizedMsisdnAndArabicMessage()                // "0791234567" + Language "ar" → gateway got "962791234567" and the Arabic template
Handle_OrangeMoneyInsufficientBalanceOnSend_FailsOrderAndReturnsInsufficientBalance() // send 1004 → attempt Failed, order Failed, error DotOtp.InsufficientBalance, stock released
Handle_OrangeMoneyBelowMinimum_RejectsWithoutCallingDot()     // total $1 → 0.709 JOD < 1 → DotOtp.BelowMinimumAmount, no order, no SendPin call
Handle_WalletCountryMismatch_Rejects()                        // country "EG" with zaincash-jo
Handle_DisabledWallet_Rejects()
Handle_InvalidConfigJson_ReturnsMisconfigured()
Handle_EgyptianNumber_ReturnsInvalidMsisdnWithoutOrder()
Handle_SendTransportFailure_FailsAttempt()
```

- [ ] **Step 2: Run → fail.**  **Step 3: Implement.** Validator: Email, Country (2 letters), PhoneNumber, Wallet required.  **Step 4: Run → pass.**
- [ ] **Step 5: Commit** `feat(dototp): initiate checkout and send PIN`

---

### Task 5: Confirm PIN, resend, status (one service)

**Files:**
- Create: `Application/Services/DotOtp/DotOtpPaymentService.cs` (register as scoped in `CommerceApplicationExtensions`)
- Create: `Application/Features/Checkout/DotOtp/ConfirmDotOtpPinCommand.cs` (+Handler, Validator), `ResendDotOtpPinCommand.cs` (+Handler), `GetDotOtpPaymentStatusQuery.cs` (+Handler)
- Test: `tests/HAMBOX.UnitTests/Commerce/DotOtp/DotOtpPaymentServiceTests.cs`

**Interfaces:**
- Produces:
  - `Task<Result<DotOtpPaymentStatusDto>> ConfirmPinAsync(Guid attemptId, string userId, string pin, CancellationToken ct)`
  - `Task<Result<DotOtpPaymentStatusDto>> ResendPinAsync(Guid attemptId, string userId, CancellationToken ct)`
  - `Task<Result<DotOtpPaymentStatusDto>> GetStatusAsync(Guid attemptId, string userId, CancellationToken ct)`
  - Commands: `ConfirmDotOtpPinCommand(Guid PaymentAttemptId, string Pin)`, `ResendDotOtpPinCommand(Guid PaymentAttemptId)`, `GetDotOtpPaymentStatusQuery(Guid PaymentAttemptId)`. Handlers read the user id from `ICurrentUserService`.
- Ownership: an attempt whose order belongs to another user, or whose provider is not `DotOtp` → `CommerceErrors.PaymentAttemptNotFound` (reuse the existing error, or add one with that name).
- Validator: PIN is 4–8 digits.

Confirm rules:
- Not Pending → return the current status (idempotent, no DOT call).
- `OtpExpiresOnUtc < now` → `DotOtp.OtpExpired`, no DOT call.
- `BeginVerification()` + save. On `DbUpdateConcurrencyException`, return the current status.
- Transport failure → stay **Verifying**; `LogError` with the attempt id; audit row `CheckPinUnknown`; return status `"Verifying"`.
- `"0"` → finalize. Copy the success block of `DotFawryPaymentVerificationService` (lines ~193–257: MarkSucceeded with expected amount/currency, `order.RecordPayment("DotOtp", dotTransId ?? partnerTxId)`, clear cart, redeem promotions, referral, MarkProcessing, fulfillment job, OrderConfirmation communication) into a private `FinalizeSuccessAsync`. Leave the Fawry service untouched.
- `1001`/`1002` → `ReleaseForRetry()`, return `ToCheckError`.
- Any other code → `MarkFailed`, `order.MarkFailed()`, release the stock hold, audit, return `ToCheckError`.

Resend rules: must be Pending; `OtpSendCount >= 3` → `DotOtp.TooManyAttempts`; `now < OtpExpiresOnUtc` → `DotOtp.ResendTooSoon`. Otherwise send with a fresh partnerTxId, the same amount, `opId`, and the MSISDN. **The full MSISDN is not stored**, so `ResendDotOtpPinCommand` also takes `string PhoneNumber`. The page keeps the number in memory and offers "change number" when the page was reloaded. A send failure follows the same rules as Task 4.

- [ ] **Step 1: Failing tests**

```csharp
Confirm_Charged_SucceedsOrderClearsCartQueuesFulfillment()     // order PaymentStatus Paid, attempt Succeeded, ProviderTransactionId = dotTransId
Confirm_WrongPin_KeepsPendingAndReturnsInvalidPin()
Confirm_Timeout1002_KeepsPendingAndReturnsOtpExpired()
Confirm_InsufficientBalance1004_FailsOrder()
Confirm_TransportFailure_LeavesVerifyingAndDoesNotFail()      // anti-goal: never silent fail
Confirm_Twice_CallsDotOnce()                                  // second call sees non-Pending → no CheckPin call
Confirm_OtherUsersAttempt_ReturnsNotFound()
Confirm_ExpiredOtp_DoesNotCallDot()
Resend_AfterExpiry_SendsNewOtpAndIncrementsCount()
Resend_BeforeExpiry_ReturnsResendTooSoon()
Resend_FourthSend_ReturnsTooManyAttempts()
GetStatus_MapsVerifyingAndSucceeded()
```

- [ ] **Step 2: Run → fail.**  **Step 3: Implement.**  **Step 4: Run → pass.**
- [ ] **Step 5: Commit** `feat(dototp): confirm PIN, resend and status`

---

### Task 6: Checkout configuration, endpoints, expiry job

**Files:**
- Modify: `Application/Abstractions/ICheckoutConfigurationProvider.cs` (add `IReadOnlyList<DotOtpWalletOptionDto> DotOtpWallets { get; }`)
- Modify: `Infrastructure/Services/CheckoutConfigurationProvider.cs`
- Modify: `Application/Features/Checkout/GetCheckoutConfigurationQuery.cs` (add `DotOtpWallets` to the DTO)
- Create: `Presentation/Endpoints/DotOtpPaymentEndpoints.cs`; Modify: `Presentation/Extensions/CommerceEndpointExtensions.cs`
- Create: `Infrastructure/BackgroundJobs/Handlers/ExpireDotOtpPaymentsJobHandler.cs` (register like `ReconcileDotFawryPaymentsJobHandler`, line 151, with the same schedule)
- Test: `tests/HAMBOX.UnitTests/Commerce/DotOtp/DotOtpCheckoutConfigurationTests.cs`, `ExpireDotOtpPaymentsJobHandlerTests.cs`

**Interfaces:**
- Produces: `record DotOtpWalletOptionDto(string Key, string NameEn, string NameAr, string Country, string Currency, decimal CurrencyPerUsd, decimal? MinAmount, string MsisdnPrefix)`.
- Endpoints (same ProblemDetails shape as Fawry; all `RequireAuthorization().RequireCustomerContext()`):
  - `POST api/v1/checkout/dot-otp` body `{ email, country, phoneNumber, customerName?, wallet }` → `DotOtpPaymentStatusDto`, rate limit `CheckoutInitiation`
  - `POST api/v1/payments/dot-otp/{id:guid}/confirm` body `{ pin }`, rate limit `CheckoutInitiation`
  - `POST api/v1/payments/dot-otp/{id:guid}/resend` body `{ phoneNumber }`
  - `GET api/v1/payments/dot-otp/{id:guid}/status`
- The wallet list is empty unless the gateway is enabled, PartnerId/Username/Password are set, and the config parses. A parse failure is logged once at Error level per call.
- Expiry job: Pending `DotOtp` attempts with `ExpiresOnUtc < now` → `MarkExpired`, order failed, stock hold released (mirror the Fawry handler's expiry query). **Do not touch Verifying attempts.**

- [ ] **Step 1: Failing tests:** `Wallets_EmptyWhenGatewayDisabled`, `Wallets_EmptyWhenCredentialsMissing`, `Wallets_EmptyAndLoggedWhenConfigInvalid`, `Wallets_ReturnsOnlyEnabledWallets`, `ExpireJob_ExpiresPendingPastReservation`, `ExpireJob_LeavesVerifyingAlone`.
- [ ] **Step 2: Run → fail.**  **Step 3: Implement.**  **Step 4:** run the full `dotnet test tests/HAMBOX.UnitTests` → all green (existing tests that construct `CheckoutConfigurationDto` / `ICheckoutConfigurationProvider` fakes need the new member).
- [ ] **Step 5: Commit** `feat(dototp): checkout config, endpoints and expiry job`

---

### Task 7 (frontend): Checkout wallet selection by country

Repo: `hambox-frontend`.

**Files:**
- Modify: `src/app/features/checkout/models/checkout.ts`, `services/checkout.service.ts`, `services/checkout.facade.ts`, `src/app/core/api/api-endpoints.ts`
- Modify: `components/payment-method-selector/*`, `pages/checkout-page/checkout-page.component.ts`
- Test: `services/checkout.spec.ts`

**Interfaces:**
- Produces:
  - `type DotOtpMethodId = \`dototp:${string}\``, added to the `PaymentMethodId` union; `isDotOtpMethod(m): m is DotOtpMethodId`; `dotOtpWalletKey(m: DotOtpMethodId): string`
  - `interface DotOtpWalletOption { key; nameEn; nameAr; country; currency; currencyPerUsd: number; minAmount: number | null; msisdnPrefix }`; `CheckoutConfiguration.dotOtpWallets: DotOtpWalletOption[]`
  - `DotOtpPaymentStatusDto` (mirrors backend)
  - api endpoints `checkoutDotOtp`, `dotOtpConfirm(id)`, `dotOtpResend(id)`, `dotOtpStatus(id)`
  - Facade: `dotOtpWallets` signal; `availablePaymentMethods` adds `dototp:<key>` for each wallet whose `country === billingDetails().country`; `dotOtpChargePreview = computed(() => { amount, currency, belowMinimum })` from the cart total, using the same rounding rule (3 decimals for JOD/KWD/BHD/OMR); `initiateDotOtpCheckout(): Promise<DotOtpPaymentStatusDto>`; `confirmDotOtpPin(id, pin)`, `resendDotOtpPin(id, phone)`, `getDotOtpStatus(id)`.
- Checkout submit for a `dototp:` method → `initiateDotOtpCheckout()` → navigate to `/checkout/dot-otp/:paymentAttemptId`, passing the phone number in router `state`.
- If the selected `dototp:` method disappears because the billing country changed, selection falls back to the first available method.

- [ ] **Step 1: Failing specs:** `lists Jordan wallets only when billing country is JO`; `charge preview is 7.090 JOD for $10`; `orange money below 1 JOD is flagged belowMinimum`; `switching country away from JO clears a dototp selection`.
- [ ] **Step 2:** `npx ng test --watch=false` → fail.  **Step 3: Implement.** The selector shows the wallet name in the current language, "You will be charged {{amount}} {{currency}}" under the selected wallet, and a disabled state with the minimum message.  **Step 4:** run → pass.
- [ ] **Step 5: Commit** `feat(dototp): list OTP wallets by billing country at checkout`

---

### Task 8 (frontend): PIN page + translations

**Files:**
- Create: `src/app/features/checkout/pages/dot-otp-payment-page/dot-otp-payment-page.component.{ts,html}`
- Modify: `checkout.routes.ts` (path `dot-otp/:paymentAttemptId`), `public/assets/i18n/en.json`, `ar.json` (`CHECKOUT.DOT_OTP.*`)
- Test: `dot-otp-payment-page.component.spec.ts`

Behaviour: on load, `getDotOtpStatus`. AwaitingPin → masked number, PIN input (`inputmode="numeric"`, `autocomplete="one-time-code"`, 4–8 digits), countdown to `otpExpiresOnUtc`, Confirm (disabled while submitting), and Resend (enabled after expiry while `sendsRemaining > 0`; it needs the phone number from router state, otherwise the page shows "Change number", which returns to `/checkout`). Succeeded → navigate to the existing order success route with `completedOrderId` (reuse whatever `dot-fawry-payment-result-page` navigates to). Verifying → static "We're confirming your payment with your wallet. Don't pay again — our support team will contact you." Failed/Expired → the mapped message + "Back to checkout". The API error `type` (e.g. `DotOtp.InvalidPin`) maps to `CHECKOUT.DOT_OTP.ERRORS.<CODE>` keys: INVALID_PIN, OTP_EXPIRED, TOO_MANY_ATTEMPTS, INSUFFICIENT_BALANCE, BLACKLISTED, INVALID_MSISDN, BELOW_MINIMUM_AMOUNT, RESEND_TOO_SOON, OPERATOR_ERROR, GENERIC. Write the Arabic copy for every key.

- [ ] **Step 1: Failing specs:** `shows PIN form for AwaitingPin`; `invalid PIN error keeps form and shows INVALID_PIN`; `succeeded navigates to order success`; `verifying shows do-not-pay-again notice and no form`; `resend disabled before expiry`.
- [ ] **Step 2: Run → fail.**  **Step 3: Implement.**  **Step 4: Run → pass**, plus `npx ng build` succeeds.
- [ ] **Step 5: Commit** `feat(dototp): PIN entry page with EN/AR copy`

---

### Task 9 (frontend): Admin wallets & SMS template editor

**Files:**
- Modify: `src/app/features/admin/payment-gateways/pages/payment-gateway-detail-page/payment-gateway-detail-page.component.{ts,html}`, `en.json`/`ar.json` (`ADMIN.PAYMENT_GATEWAYS.DOT_OTP.*`)
- Backend Modify: `Application/Features/PaymentGateways/PaymentGatewayHandlers.cs` — when the key is `dototp`, validate `AdditionalConfigJson` with `DotOtpConfigParser` and return its error on failure (backend test `UpdateGeneral_DotOtpInvalidConfig_Rejected` in `tests/HAMBOX.UnitTests/Commerce/DotOtp/`)
- Test: `payment-gateway-detail-page.component.spec.ts`

Behaviour:
- **All gateways:** `saveGeneral` sends the loaded `additionalConfigJson` instead of `null` (Review Focus 1).
- **For `dototp` only:**
  - A "Staging mode" label on the existing `isTestMode` toggle.
  - SMS template inputs (EN + AR, `##` required).
  - An editable wallets table with the columns from `DotOtpWallet`, add-row and enable toggle. It serialises into `additionalConfigJson` on save.
  - Show the DOT operator dashboard link (extend the existing `dot`/`dotfawry` check).

- [ ] **Step 1: Failing tests:** frontend `saveGeneral preserves additionalConfigJson for non-dototp gateways`; `dototp wallet edits serialize into additionalConfigJson`; `template without ## blocks save`; plus the backend test above.
- [ ] **Step 2: Run → fail.**  **Step 3: Implement.**  **Step 4: Run both suites → pass.**
- [ ] **Step 5: Commit** in each repo `feat(dototp): admin wallets and SMS template editor`

---

### Task 10: Whole-feature verification

- [ ] `dotnet build` the solution and run `dotnet test tests/HAMBOX.UnitTests` → 0 failures. `npx ng test --watch=false` and `npx ng build` → green.
- [ ] Run the API + frontend locally. With the gateway enabled and a dummy PartnerId, a JO billing country shows the three wallets and EG shows none. Submitting reaches DOT staging (expect a transport/auth failure until DOT whitelists the server IP — confirm the failure renders cleanly, with no stack trace).
- [ ] Report to the user: what's done, the deploy steps (SQL script first, then `deploy.sh`), and what DOT must provide: credentials, server IP whitelist (168.231.85.6), OTP validity for Zain Cash/UWallet, whether 3-decimal amounts are accepted. Don't push or deploy without a yes.
