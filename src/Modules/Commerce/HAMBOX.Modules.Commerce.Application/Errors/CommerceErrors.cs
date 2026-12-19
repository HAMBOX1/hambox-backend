using HAMBOX.SharedKernel.Errors;

namespace HAMBOX.Modules.Commerce.Application.Errors;

/// <summary>
/// Defines predefined errors for the Commerce module.
/// </summary>
public static class CommerceErrors
{
    /// <summary>
    /// Gets the error for when a cart is not found.
    /// </summary>
    public static readonly Error CartNotFound = new(
        "Cart.NotFound",
        "The shopping cart was not found.");

    /// <summary>
    /// Gets the error for when a cart item is not found.
    /// </summary>
    public static readonly Error CartItemNotFound = new(
        "Cart.ItemNotFound",
        "The specified product was not found in the cart.");

    /// <summary>
    /// Gets the error for when the cart is empty.
    /// </summary>
    public static readonly Error PhoneNumberNotAllowed = new(
        "Commerce.PhoneNumberNotAllowed",
        "This phone number cannot be used for payment.");

    public static readonly Error RevealReasonRequired = new(
        "Commerce.RevealReasonRequired",
        "Enter a reason (at least 3 characters) to reveal this license key.");

    public static readonly Error RevealOtpRequired = new(
        "Commerce.RevealOtpRequired",
        "Enter the code we e-mailed you to show this license key.");

    public static readonly Error RevealOtpInvalid = new(
        "Commerce.RevealOtpInvalid",
        "That code is not correct.");

    public static readonly Error RevealOtpExpired = new(
        "Commerce.RevealOtpExpired",
        "That code has expired. Request a new one.");

    public static readonly Error RevealOtpLocked = new(
        "Commerce.RevealOtpLocked",
        "Too many wrong codes. Please wait a few minutes and request a new code.");

    public static readonly Error RevealOtpCooldown = new(
        "Commerce.RevealOtpCooldown",
        "A code was sent a moment ago. Please wait before requesting another.");

    public static readonly Error RevealOtpDeliveryFailed = new(
        "Commerce.RevealOtpDeliveryFailed",
        "We could not send the code right now. Please try again shortly.");

    public static readonly Error CartEmpty = new(
        "Cart.Empty",
        "The shopping cart is empty.");

    /// <summary>
    /// Gets the error for when a product is not found in the catalog.
    /// </summary>
    public static readonly Error ProductNotFound = new(
        "Cart.ProductNotFound",
        "The specified product was not found.");

    /// <summary>
    /// Gets the error for when checkout requires authentication.
    /// </summary>
    public static readonly Error AuthenticationRequired = new(
        "Checkout.AuthenticationRequired",
        "Authentication is required to complete checkout.");

    /// <summary>
    /// Gets the error for when an order is not found.
    /// </summary>
    public static readonly Error OrderNotFound = new(
        "Orders.NotFound",
        "The order with the specified identifier was not found.");

    /// <summary>
    /// Gets the error for when a guest session identifier is required.
    /// </summary>
    public static readonly Error GuestSessionRequired = new(
        "Cart.GuestSessionRequired",
        "A guest session identifier is required for this operation.");

    /// <summary>
    /// Gets the error for when a wishlist item is not found.
    /// </summary>
    public static readonly Error WishlistItemNotFound = new(
        "Wishlist.NotFound",
        "The specified product was not found in the wishlist.");

    /// <summary>
    /// Gets the error for when a wishlist item already exists.
    /// </summary>
    public static readonly Error WishlistItemExists = new(
        "Wishlist.AlreadyExists",
        "The specified product is already in the wishlist.");

    /// <summary>
    /// Gets the error for when an alert subscription is not found (or does not belong to the caller —
    /// deliberately the same error either way, matching the Wishlist ownership idiom of never
    /// revealing that a differently-owned row exists).
    /// </summary>
    public static readonly Error AlertSubscriptionNotFound = new(
        "CustomerAlerts.NotFound",
        "The specified alert subscription was not found.");

    /// <summary>
    /// Gets the error for when an identical active alert subscription already exists.
    /// </summary>
    public static readonly Error AlertSubscriptionExists = new(
        "CustomerAlerts.AlreadyExists",
        "You already have an active alert for this product and variant.");

    /// <summary>
    /// Gets the error for when neither an authenticated user nor a guest session identifier is
    /// available to own a new alert subscription.
    /// </summary>
    public static readonly Error AlertSubscriptionOwnerRequired = new(
        "CustomerAlerts.OwnerRequired",
        "Sign in or provide a guest session to create an alert.");

    /// <summary>
    /// Gets the error for subscribing to a back-in-stock alert on a variant that is already
    /// purchasable — there is no "became available" transition left to notify on.
    /// </summary>
    public static readonly Error VariantAlreadyAvailable = new(
        "CustomerAlerts.VariantAlreadyAvailable",
        "This variant is already available to purchase.");

    /// <summary>
    /// Gets the error for when a review is not found.
    /// </summary>
    public static readonly Error ReviewNotFound = new(
        "Reviews.NotFound",
        "The review with the specified identifier was not found.");

    /// <summary>
    /// Gets the error for when a review already exists.
    /// </summary>
    public static readonly Error SupportChannelInvalid = new(
        "Support.ChannelInvalid",
        "Unknown support channel.");

    public static readonly Error CannotVoteOnOwnReview = new(
        "Reviews.CannotVoteOnOwnReview",
        "You cannot vote on your own review.");

    public static readonly Error ReviewVoteInvalid = new(
        "Reviews.VoteInvalid",
        "Vote must be 'helpful' or 'not_helpful'.");

    public static readonly Error ReviewAlreadyExists = new(
        "Reviews.AlreadyExists",
        "You have already reviewed this product.");

    /// <summary>
    /// Gets the error for when a review cannot be created without a verified purchase.
    /// </summary>
    public static readonly Error ReviewNotVerifiedPurchase = new(
        "Reviews.NotVerifiedPurchase",
        "You must purchase this product in a completed order before leaving a review.");

    /// <summary>
    /// Gets the error for when a notification is not found.
    /// </summary>
    public static readonly Error NotificationNotFound = new(
        "Notifications.NotFound",
        "The notification with the specified identifier was not found.");

    public static Error InvalidCoupon(string message) => new("Promotions.InvalidCoupon", message);

    public static readonly Error PromotionNotFound = new(
        "Promotions.NotFound",
        "The promotion was not found.");

    public static readonly Error PromotionTargetsEmpty = new(
        "Promotions.TargetsEmpty",
        "Choose at least one product or category.");

    public static readonly Error PromotionTargetsTooMany = new(
        "Promotions.TargetsTooMany",
        "Too many products at once. Apply the promo code to at most 5,000 products per request.");

    public static readonly Error CouponNotFound = new(
        "Coupons.NotFound",
        "The coupon code was not found.");

    public static readonly Error VaultMembersOnly = new("Memberships.VaultMembersOnly", "The ELITE Vault is for active ELITE members.");

    public static readonly Error MembershipPlanNotFound = new("Memberships.PlanNotFound", "Membership plan was not found.");
    public static readonly Error MembershipUserNotFound = new("Memberships.UserNotFound", "One or more of the selected users do not exist.");
    public static readonly Error MembershipTooManyUsers = new("Memberships.TooManyUsers", "Assign to at most 500 users at a time.");
    public static Error MembershipOperationRejected(string reason) => new("Memberships.OperationRejected", reason);
    public static readonly Error MembershipSubscriptionNotFound = new("Memberships.SubscriptionNotFound", "Membership subscription was not found.");
    public static readonly Error MembershipSubscriptionAlreadyActive = new("Memberships.SubscriptionAlreadyActive", "You already have an active membership. Use upgrade or downgrade instead.");
    public static readonly Error MembershipPlanSlugExists = new("Memberships.SlugExists", "A plan with this slug already exists.");
    public static readonly Error MembershipCheckoutRequired = new("Memberships.CheckoutRequired", "Complete membership purchase through checkout.");
    public static readonly Error MembershipCheckoutActionInvalid = new("Memberships.CheckoutActionInvalid", "The membership checkout action is not supported.");
    public static readonly Error MembershipCheckoutPending = new("Memberships.CheckoutPending", "A membership checkout is already pending. Complete or retry payment.");
    public static readonly Error MembershipPlanUnchanged = new("Memberships.PlanUnchanged", "You are already on this membership plan.");

    public static Error ProductMembersOnly(IReadOnlyCollection<string> requiredPlanNames) => new(
        "Cart.ProductMembersOnly",
        requiredPlanNames.Count > 0
            ? $"This product is exclusive to {string.Join(" or ", requiredPlanNames)} members."
            : "This product is exclusive to members.");

    public static Error ProductNotYetReleased(DateTime publicReleaseOnUtc) => new(
        "Cart.ProductNotYetReleased",
        $"This product is not yet available. It releases on {publicReleaseOnUtc:yyyy-MM-dd}.");

    public static Error MembershipPurchaseLimitExceeded(int limit) => new(
        "Checkout.MembershipPurchaseLimitExceeded",
        $"Your membership plan allows up to {limit} purchase(s) per month. You've reached that limit for this month.");

    public static Error PurchaseLimitPerOrderExceeded(string productName, int limit) => new(
        "Checkout.PurchaseLimitPerOrderExceeded",
        $"You can buy at most {limit} of \"{productName}\" in one order.");

    public static Error PurchaseLimitPerDayExceeded(string productName, int limit, int alreadyBought) => new(
        "Checkout.PurchaseLimitPerDayExceeded",
        $"You can buy at most {limit} of \"{productName}\" every 24 hours (you already bought {alreadyBought}).");

    public static readonly Error ReferralNotHeldForReview = new(
        "Referral.NotHeldForReview",
        "This referral is not waiting for review.");

    public static readonly Error ActionReasonRequired = new(
        "Commerce.ActionReasonRequired",
        "Enter a reason (at least 3 characters) for this action — it is recorded in the order's audit trail.");

    public static readonly Error DeliveryEvidenceRequired = new(
        "Commerce.DeliveryEvidenceRequired",
        "Describe how and where the order was delivered (a reference, a chat link, a screenshot id).");

    public static readonly Error OrderNotPaidForDelivery = new(
        "Commerce.OrderNotPaidForDelivery",
        "Only a paid, open order can be marked as delivered.");

    public static readonly Error RefundReferenceRequired = new(
        "Commerce.RefundReferenceRequired",
        "Enter the gateway / wallet reference of the refund you made.");

    public static readonly Error OrderHasNoRefundToSettle = new(
        "Commerce.OrderHasNoRefundToSettle",
        "This order has no outstanding refund.");

    public static readonly Error OrderNotOnHold = new(
        "Commerce.OrderNotOnHold",
        "This order is not on hold.");

    public static readonly Error HoldReasonRequired = new(
        "Commerce.HoldReasonRequired",
        "Enter a reason for holding this order.");

    public static readonly Error OrderAlreadyOnHold = new(
        "Commerce.OrderAlreadyOnHold",
        "This order is already on hold. Release the hold first.");

    public static readonly Error OrderCannotBeHeld = new(
        "Commerce.OrderCannotBeHeld",
        "Only open orders can be placed on hold.");

    public static readonly Error PaymentMethodNotSupported = new(
        "Checkout.PaymentMethodNotSupported",
        "The selected payment method is not supported.");

    public static readonly Error PaymentFailed = new(
        "Checkout.PaymentFailed",
        "Payment could not be processed.");

    public static Error InvalidOrderStatus(string status) => new(
        "Orders.InvalidStatus",
        $"The order status '{status}' is not supported.");

    public static Error OrderStatusTransitionFailed(string message) => new(
        "Orders.StatusTransitionFailed",
        message);

    public static readonly Error OrderNoteNotFound = new(
        "Orders.NoteNotFound",
        "The admin note was not found.");

    public static readonly Error OrderLicenseKeyNotFound = new(
        "Orders.LicenseKeyNotFound",
        "The license key was not found.");

    public static readonly Error OrderRefundNotSupported = new(
        "Orders.RefundNotSupported",
        "This order cannot be refunded.");

    public static readonly Error OrderItemNotFound = new(
        "Orders.ItemNotFound",
        "The order line item was not found.");

    public static readonly Error ReferralNotFound = new(
        "Referrals.NotFound",
        "The referral was not found.");

    public static readonly Error ReferralAlreadyResolved = new(
        "Referrals.AlreadyResolved",
        "This referral has already reached a final state and cannot be reversed again.");

    public static readonly Error OrderFulfillmentFailed = new(
        "Orders.FulfillmentFailed",
        "Fulfillment could not be completed.");

    public static readonly Error OrderFulfillmentNothingToRetry = new(
        "Orders.FulfillmentNothingToRetry",
        "All line items already have the required digital codes.");

    public static readonly Error OrderBulkEmpty = new(
        "Orders.BulkEmpty",
        "Select at least one order for bulk actions.");

    public static Error OrderBulkActionNotSupported(string action) => new(
        "Orders.BulkActionNotSupported",
        $"Bulk action '{action}' is not supported.");

    public static Error OrderManualCodeInvalid(string message) => new(
        "Orders.ManualCodeInvalid",
        message);

    /// <summary>
    /// Gets the single, deliberately non-specific error for every reason a customer may not view a
    /// product's instructions (order not found, not theirs, not completed, or instructions not
    /// published) — collapsed to one code so the 403 response never reveals which check failed.
    /// </summary>
    public static readonly Error InstructionsNotAccessible = new(
        "Library.InstructionsNotAccessible",
        "These instructions are not available.");

    /// <summary>
    /// Gets the error returned when DOT checkout is attempted before the client has confirmed
    /// DOT's pricing model (fixed price point vs. arbitrary amount) for the configured service_id.
    /// See <c>IDotPricePointResolver</c>.
    /// </summary>
    public static readonly Error DotPricingNotConfigured = new(
        "Dot.PricingNotConfigured",
        "This payment method is not yet available.");

    public static readonly Error DotGatewayMisconfigured = new(
        "Dot.GatewayMisconfigured",
        "This payment method is not yet available.");

    public static readonly Error DotPaymentAttemptNotFound = new(
        "Dot.PaymentAttemptNotFound",
        "The payment attempt was not found.");

    /// <summary>
    /// Gets the single, deliberately non-specific error for every way a DOT callback/notification
    /// fails to correspond to a known, still-open payment attempt (unknown partner_txid, wrong
    /// operator/service context, already-finalized attempt) — collapsed to one code so the response
    /// never reveals which check failed to an unauthenticated caller.
    /// </summary>
    public static readonly Error DotCallbackInvalid = new(
        "Dot.CallbackInvalid",
        "The payment callback could not be processed.");

    public static readonly Error DotVerificationFailed = new(
        "Dot.VerificationFailed",
        "The payment could not be verified.");

    public static readonly Error DotProviderUnavailable = new(
        "Dot.ProviderUnavailable",
        "The payment provider is temporarily unavailable. Please try again shortly.");

    /// <summary>
    /// Gets the error returned when DOT Fawry checkout is attempted before the client has confirmed
    /// the currency DOT expects for the configured Fawry service_id. See
    /// <c>IDotFawryChargeAmountResolver</c>. A distinct DOT product from carrier-billing OTP
    /// (<see cref="DotPricingNotConfigured"/>) — do not conflate the two.
    /// </summary>
    public static readonly Error DotFawryPricingNotConfigured = new(
        "DotFawry.PricingNotConfigured",
        "This payment method is not yet available.");

    public static readonly Error CryptomusGatewayMisconfigured = new(
        "Cryptomus.GatewayMisconfigured",
        "This payment method is not yet available.");

    public static readonly Error PaymentGatewayNotFound = new(
        "PaymentGateway.NotFound",
        "The payment gateway was not found.");

    public static readonly Error CryptomusPaymentAttemptNotFound = new(
        "Cryptomus.PaymentAttemptNotFound",
        "The payment attempt was not found.");

    /// <summary>Single, non-specific error for a Cryptomus webhook that fails signature
    /// verification or does not correspond to a known, still-open payment attempt — same
    /// information-hiding rationale as <see cref="DotCallbackInvalid"/>.</summary>
    public static readonly Error CryptomusWebhookInvalid = new(
        "Cryptomus.WebhookInvalid",
        "The payment callback could not be processed.");

    public static readonly Error CryptomusVerificationFailed = new(
        "Cryptomus.VerificationFailed",
        "The payment could not be verified.");

    public static readonly Error CryptomusProviderUnavailable = new(
        "Cryptomus.ProviderUnavailable",
        "The payment provider is temporarily unavailable. Please try again shortly.");

    public static readonly Error OxaPayGatewayMisconfigured = new(
        "OxaPay.GatewayMisconfigured",
        "This payment method is not yet available.");

    public static readonly Error OxaPayPaymentAttemptNotFound = new(
        "OxaPay.PaymentAttemptNotFound",
        "The payment attempt was not found.");

    /// <summary>Single, non-specific error for an OxaPay webhook that fails signature verification
    /// or does not correspond to a known, still-open payment attempt — same information-hiding
    /// rationale as <see cref="CryptomusWebhookInvalid"/>.</summary>
    public static readonly Error OxaPayWebhookInvalid = new(
        "OxaPay.WebhookInvalid",
        "The payment callback could not be processed.");

    public static readonly Error OxaPayVerificationFailed = new(
        "OxaPay.VerificationFailed",
        "The payment could not be verified.");

    public static readonly Error OxaPayProviderUnavailable = new(
        "OxaPay.ProviderUnavailable",
        "The payment provider is temporarily unavailable. Please try again shortly.");

    public static readonly Error DotOtpProviderUnavailable = new(
        "DotOtp.ProviderUnavailable",
        "The wallet payment service is temporarily unavailable. Please try again shortly.");

    public static readonly Error DotOtpGatewayMisconfigured = new(
        "DotOtp.GatewayMisconfigured",
        "This payment method is not yet available.");

    public static readonly Error DotOtpWalletUnavailable = new(
        "DotOtp.WalletUnavailable",
        "This wallet is not available right now. Please choose another payment method.");

    public static readonly Error DotOtpWalletNotAvailableInCountry = new(
        "DotOtp.WalletNotAvailableInCountry",
        "This wallet is not available for the selected billing country.");

    public static readonly Error DotOtpInvalidMsisdn = new(
        "DotOtp.InvalidMsisdn",
        "Enter a valid mobile number registered with this wallet.");

    public static Error DotOtpBelowMinimumAmount(decimal minimum, string currency) => new(
        "DotOtp.BelowMinimumAmount",
        $"The minimum amount for this wallet is {minimum.ToString("0.###", System.Globalization.CultureInfo.InvariantCulture)} {currency}.");

    public static readonly Error DotOtpInsufficientBalance = new(
        "DotOtp.InsufficientBalance",
        "Your wallet balance is not enough for this payment.");

    public static readonly Error DotOtpTooManyAttempts = new(
        "DotOtp.TooManyAttempts",
        "Too many attempts. Please try again later.");

    public static readonly Error DotOtpBlacklisted = new(
        "DotOtp.Blacklisted",
        "This mobile number cannot be used for wallet payments.");

    public static readonly Error DotOtpInvalidPin = new(
        "DotOtp.InvalidPin",
        "The code you entered is incorrect. Please try again.");

    public static readonly Error DotOtpOtpExpired = new(
        "DotOtp.OtpExpired",
        "The code has expired. Request a new code.");

    public static readonly Error DotOtpResendTooSoon = new(
        "DotOtp.ResendTooSoon",
        "Please wait until the current code expires before requesting a new one.");

    public static readonly Error DotOtpOperatorError = new(
        "DotOtp.OperatorError",
        "The wallet could not process this payment. Please try again or choose another payment method.");

    public static readonly Error DotOtpNothingToReview = new(
        "DotOtp.NothingToReview",
        "This order has no wallet payment waiting for review.");

    public static readonly Error DotOtpStillProcessing = new(
        "DotOtp.StillProcessing",
        "The wallet may still be answering. Wait two minutes, refresh the order and try again.");

    public static readonly Error DotOtpReviewReferenceRequired = new(
        "DotOtp.ReviewReferenceRequired",
        "Enter the DOT transaction reference (up to 128 characters).");

    public static readonly Error DotOtpReviewReferenceUsed = new(
        "DotOtp.ReviewReferenceUsed",
        "This DOT reference already belongs to another order.");

    public static readonly Error DotOtpPaymentAttemptNotFound = new(
        "DotOtp.PaymentAttemptNotFound",
        "The payment attempt was not found.");

    public static readonly Error DotFawryGatewayMisconfigured = new(
        "DotFawry.GatewayMisconfigured",
        "This payment method is not yet available.");

    public static readonly Error DotFawryPaymentAttemptNotFound = new(
        "DotFawry.PaymentAttemptNotFound",
        "The payment attempt was not found.");

    /// <summary>
    /// Gets the single, deliberately non-specific error for every way a DOT Fawry notification
    /// fails to correspond to a known, still-open payment attempt — collapsed to one code so the
    /// response never reveals which check failed to an unauthenticated caller.
    /// </summary>
    public static readonly Error DotFawryNotificationInvalid = new(
        "DotFawry.NotificationInvalid",
        "The payment notification could not be processed.");

    public static readonly Error DotFawryVerificationFailed = new(
        "DotFawry.VerificationFailed",
        "The payment could not be verified.");

    public static readonly Error DotFawryProviderUnavailable = new(
        "DotFawry.ProviderUnavailable",
        "The payment provider is temporarily unavailable. Please try again shortly.");
}
