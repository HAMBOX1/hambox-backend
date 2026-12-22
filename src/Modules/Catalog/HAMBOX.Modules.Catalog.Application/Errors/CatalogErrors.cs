using HAMBOX.SharedKernel.Errors;

namespace HAMBOX.Modules.Catalog.Application.Errors;

/// <summary>
/// Defines predefined errors for the Catalog module.
/// </summary>
public static class CatalogErrors
{
    /// <summary>
    /// Gets the error for when a category is not found.
    /// </summary>
    public static readonly Error CategoryNotFound = new(
        "Categories.NotFound",
        "The category with the specified identifier was not found.");

    /// <summary>
    /// Gets the error for when a category slug is already in use.
    /// </summary>
    public static readonly Error CategorySlugNotUnique = new(
        "Categories.SlugNotUnique",
        "The provided category slug is already in use.");

    /// <summary>
    /// Gets the error for when a product is not found.
    /// </summary>
    public static readonly Error UsageInstructionsTooLong = new(
        "Products.UsageInstructionsTooLong",
        "The \"How to use\" text is too long. Keep it under 20,000 characters.");

    public static readonly Error ProductNotFound = new(
        "Products.NotFound",
        "The product with the specified identifier was not found.");

    /// <summary>
    /// Gets the error for when a product status transition is not allowed.
    /// </summary>
    public static readonly Error InvalidProductStatusTransition = new(
        "Products.InvalidStatusTransition",
        "The requested product status transition is not allowed.");

    /// <summary>
    /// Gets the error for when a product update loses an optimistic-concurrency race
    /// (its row version no longer matches what was loaded — someone else saved first).
    /// </summary>
    public static readonly Error ProductConcurrencyConflict = new(
        "Products.ConcurrencyConflict",
        "This product was just changed by someone else. Refresh and try again.");

    /// <summary>
    /// Gets the error for when a product does not have sufficient stock.
    /// </summary>
    public static readonly Error InsufficientStock = new(
        "Products.InsufficientStock",
        "The product does not have sufficient stock for the requested quantity.");

    public static readonly Error ProductBulkEmpty = new(
        "Products.BulkEmpty",
        "Select at least one product for bulk actions.");

    public static Error ProductBulkActionNotSupported(string action) => new(
        "Products.BulkActionNotSupported",
        $"Bulk action '{action}' is not supported.");

    public static Error ProductBulkSelectionTooLarge(int maxMatches) => new(
        "Products.BulkSelectionTooLarge",
        $"More than {maxMatches} products match this filter. Narrow the filter before running a bulk action.");

    public static readonly Error InvalidPriceAdjustment = new(
        "Products.InvalidPriceAdjustment",
        "The price adjustment would result in a negative price.");

    public static readonly Error ExportCodesNotPermitted = new(
        "Catalog.ExportCodesNotPermitted",
        "Exporting digital codes requires the permission to reveal inventory codes.");

    public static readonly Error ExportCostsNotPermitted = new(
        "Catalog.ExportCostsNotPermitted",
        "Exporting supplier buying prices requires the permission to view costs.");

    public static readonly Error FilterListsNotPermitted = new(
        "Catalog.FilterListsNotPermitted",
        "Importing filter lists requires the permission to edit categories.");

    public static readonly Error TooManyVariantCombinations = new(
        "Inventory.TooManyVariantCombinations",
        "These option groups would create more than 5,000 variants. Remove some options or groups, then generate again.");

    public static readonly Error ProductNameTooLong = new(
        "Products.NameTooLong",
        "The product name would be longer than 200 characters. Use a shorter suffix.");

    public static readonly Error ProductBadgeTooLong = new(
        "Products.BadgeTooLong",
        "A storefront badge can be at most 60 characters.");

    public static readonly Error ProductPriceTooHigh = new(
        "Products.PriceTooHigh",
        "The price exceeds the maximum allowed amount.");

    public static readonly Error ProductNotPublishablePrice = new(
        "Products.NotPublishablePrice",
        "A product needs a price greater than zero before it can go live.");

    public static readonly Error ProductNotPublishableNoVariant = new(
        "Products.NotPublishableNoVariant",
        "A product needs at least one variant (with stock or delivery set up) before it can go live.");

    public static readonly Error RevealReasonRequired = new(
        "Inventory.RevealReasonRequired",
        "Enter a reason (at least 3 characters) to reveal this code.");

    public static readonly Error FailureReasonRequired = new(
        "Inventory.FailureReasonRequired",
        "Enter the reason this code failed.");

    public static readonly Error ProductMergeRequiresAtLeastTwo = new(
        "Products.MergeRequiresAtLeastTwo",
        "Select at least two products to merge.");

    /// <summary>
    /// Gets the error for when a product picked as a merge *source* already has its own variants —
    /// merging it away would silently orphan those variants under a product no longer visible in
    /// the main catalog list, so the merge is blocked until the admin handles it separately.
    /// </summary>
    public static Error ProductMergeSourceHasVariants(Guid productId) => new(
        "Products.MergeSourceHasVariants",
        $"Product {productId} already has its own variants and cannot be merged as a source. Handle it separately first.");

    /// <summary>
    /// Gets the error for when merging would drop a source product's raw stock count — variant
    /// stock is entirely driven by digital inventory codes, so a bare StockQuantity has no
    /// migration path and needs an explicit confirmation before it's discarded.
    /// </summary>
    public static Error ProductMergeStockLossRequiresConfirmation(IReadOnlyList<string> productNames) => new(
        "Products.MergeStockLossRequiresConfirmation",
        $"These products have stock recorded that cannot be carried over automatically and will be lost: {string.Join(", ", productNames)}. Confirm to proceed anyway.");

    /// <summary>
    /// Gets the error for when a product is asked to be parked as a pending merge into itself.
    /// </summary>
    public static readonly Error ProductPendingMergeSelfReference = new(
        "Products.PendingMergeSelfReference",
        "A product cannot be marked as a pending merge into itself.");

    /// <summary>
    /// Gets the error for when the chosen pending-merge target is itself already parked as a
    /// pending merge into another product — chains are blocked so "promote" is always single-hop.
    /// </summary>
    public static readonly Error ProductPendingMergeTargetAlsoPending = new(
        "Products.PendingMergeTargetAlsoPending",
        "The target product is itself pending merge into another product. Resolve that first.");

    /// <summary>
    /// Gets the error for when a product picked to park as a pending-merge source already has its
    /// own variants — same rationale as <see cref="ProductMergeSourceHasVariants"/>.
    /// </summary>
    public static Error ProductPendingMergeSourceHasVariants(Guid productId) => new(
        "Products.PendingMergeSourceHasVariants",
        $"Product {productId} already has its own variants and cannot be marked as a pending merge source. Handle it separately first.");

    /// <summary>
    /// Gets the error for when clearing a pending merge on a product that doesn't have one set.
    /// </summary>
    public static readonly Error ProductNotPendingMerge = new(
        "Products.NotPendingMerge",
        "This product is not currently marked as a pending merge.");

    /// <summary>
    /// Gets the error for when the quick "set as On-Delivery" catalog action is used on a product
    /// that already has more than one variant — which one to reconfigure is ambiguous, so the admin
    /// must use the per-variant controls in the variant manager instead.
    /// </summary>
    public static readonly Error ProductHasMultipleVariantsForQuickAction = new(
        "Products.HasMultipleVariantsForQuickAction",
        "This product has more than one variant — set On-Delivery from the variant manager instead.");

    /// <summary>
    /// Gets the error for when a product is not active.
    /// </summary>
    public static readonly Error ProductNotActive = new(
        "Products.NotActive",
        "The product is not active and cannot be purchased.");

    /// <summary>
    /// Gets the error for when a product has no active, visible variant backed by real
    /// inventory, so it cannot be sold — there is no way to produce a genuine deliverable.
    /// </summary>
    public static readonly Error ProductNotPurchasable = new(
        "Products.NotPurchasable",
        "This product is not available for purchase yet.");

    /// <summary>
    /// Gets the error for when a product image is not found.
    /// </summary>
    public static readonly Error ProductImageNotFound = new(
        "Products.ImageNotFound",
        "The product image with the specified identifier was not found.");

    /// <summary>
    /// Gets the error for when an uploaded image is invalid.
    /// </summary>
    public static readonly Error InvalidProductImage = new(
        "Products.InvalidImage",
        "The uploaded image is invalid.");

    /// <summary>
    /// Gets the error for when a product exceeds the maximum image count.
    /// </summary>
    public static readonly Error ProductImageLimitReached = new(
        "Products.ImageLimitReached",
        "The product has reached the maximum number of images.");

    public static readonly Error VariantSkuExists = new(
        "Inventory.VariantSkuExists",
        "Another variant already uses this SKU. SKUs must be unique.");

    public static readonly Error OptionGroupKeyExists = new(
        "Inventory.OptionGroupKeyExists",
        "This product already has an option group with that key.");

    public static readonly Error OptionValueExists = new(
        "Inventory.OptionValueExists",
        "This option group already has an option with that value.");

    public static readonly Error VariantPriceFieldInvalid = new(
        "Inventory.VariantPriceFieldInvalid",
        "Choose the cost or member price, and enter a value of zero or more.");

    public static readonly Error VariantNotFound = new(
        "Inventory.VariantNotFound",
        "The product variant was not found.");

    public static readonly Error VariantRequired = new(
        "Inventory.VariantRequired",
        "A product variant must be selected for this product.");

    /// <summary>
    /// Gets the error for when inventory (a batch or codes) is created against a variant that
    /// is not Active — e.g. Draft, Inactive, or Archived. Archived variants must never receive
    /// new stock, since they are meant to be wound down, not restocked.
    /// </summary>
    public static readonly Error VariantNotActive = new(
        "Inventory.VariantNotActive",
        "The variant is not active and cannot receive new inventory.");

    public static readonly Error SupplierNotFound = new(
        "Inventory.SupplierNotFound",
        "The inventory supplier was not found.");

    public static readonly Error BatchNotFound = new(
        "Inventory.BatchNotFound",
        "The inventory batch was not found.");

    public static readonly Error CodeNotFound = new(
        "Inventory.CodeNotFound",
        "The inventory code was not found.");

    public static readonly Error DuplicateCode = new(
        "Inventory.DuplicateCode",
        "The digital code already exists in inventory.");

    public static readonly Error InsufficientInventory = new(
        "Inventory.InsufficientInventory",
        "Insufficient digital codes available for this variant.");

    public static Error InsufficientInventoryQuantity(int available, int requested, int alreadyInCart) =>
        new(
            "Inventory.InsufficientInventory",
            alreadyInCart > 0
                ? $"Only {available} code(s) in stock. Your cart already has {alreadyInCart}; cannot reach quantity {requested}."
                : $"Only {available} code(s) in stock; requested quantity is {requested}.");

    public static readonly Error DuplicateVariantCombination = new(
        "Inventory.DuplicateVariantCombination",
        "A variant with this option combination already exists.");

    public static Error IncompleteVariantCombination(IReadOnlyList<string> missingGroupNames) =>
        new(
            "Inventory.IncompleteVariantCombination",
            $"This variant is missing a selection for: {string.Join(", ", missingGroupNames)}.");

    public static readonly Error VariantIncomplete = new(
        "Inventory.VariantIncomplete",
        "This variant is missing a selection from one of the product's option groups, so it cannot be sold or receive stock. Complete its options first.");

    public static readonly Error VariantBulkEmpty = new(
        "Inventory.VariantBulkEmpty",
        "Select at least one variant for bulk actions.");

    public static readonly Error OptionGroupNotFound = new(
        "Inventory.OptionGroupNotFound",
        "The option group was not found.");

    public static readonly Error OptionNotFound = new(
        "Inventory.OptionNotFound",
        "The product option was not found.");

    public static readonly Error OptionInUse = new(
        "Inventory.OptionInUse",
        "The option is used by one or more variants and cannot be removed.");

    public static readonly Error OptionGroupInUse = new(
        "Inventory.OptionGroupInUse",
        "The option group is used by one or more variants and cannot be removed.");

    public static readonly Error NoOptionGroups = new(
        "Inventory.NoOptionGroups",
        "Create at least one option group with values before generating variants.");

    public static readonly Error EmptyOptionGroup = new(
        "Inventory.EmptyOptionGroup",
        "Every option group must contain at least one option value.");

    public static readonly Error NoPictureStock = new(
        "Inventory.NoPictureStock",
        "This variant has no picture stock in that status to download.");

    public static readonly Error InvalidCodeStatus = new(
        "Inventory.InvalidCodeStatus",
        "The inventory code status does not allow this operation.");

    public static readonly Error OptionGroupTemplateNotFound = new(
        "Inventory.OptionGroupTemplateNotFound",
        "The saved option group was not found.");

    public static readonly Error DuplicateOptionGroupTemplateName = new(
        "Inventory.DuplicateOptionGroupTemplateName",
        "A saved option group with this name already exists.");

    public static readonly Error OptionGroupHasChildGroups = new(
        "Inventory.OptionGroupHasChildGroups",
        "This option group has follow-up option groups and can't be saved as a reusable template yet.");

    public static readonly Error OptionDescriptionTemplateNotFound = new(
        "Inventory.OptionDescriptionTemplateNotFound",
        "The saved description was not found.");

    public static readonly Error DuplicateOptionDescriptionTemplateName = new(
        "Inventory.DuplicateOptionDescriptionTemplateName",
        "A saved description with this name already exists.");

    public static readonly Error OptionDescriptionTemplateContentRequired = new(
        "Inventory.OptionDescriptionTemplateContentRequired",
        "The saved description must contain content after sanitization.");

    /// <summary>
    /// Gets the error for when permanent variant deletion is blocked because usage inspection
    /// (re-run fresh, inside the same transaction as the delete attempt — never trusting counts
    /// the frontend already saw) found either protected history or removable data that has not
    /// been cleaned up yet. The frontend should reopen the usage-inspection dialog rather than
    /// retry the delete.
    /// </summary>
    public static readonly Error VariantHasProtectedUsage = new(
        "Inventory.VariantHasProtectedUsage",
        "This variant is still in use and cannot be permanently deleted. Clean up removable data or archive it instead.");

    public static readonly Error CategoryHasChildren = new(
        "Categories.HasChildren",
        "The category has child categories and cannot be deleted.");

    public static readonly Error CategoryCycle = new(
        "Categories.Cycle",
        "The parent assignment would create a category cycle.");

    /// <summary>
    /// Gets the error for when an uploaded category image is invalid.
    /// </summary>
    public static readonly Error InvalidCategoryImage = new(
        "Categories.InvalidImage",
        "The uploaded image is invalid.");

    /// <summary>
    /// Gets the error for when a category has no image to remove.
    /// </summary>
    public static readonly Error CategoryImageNotFound = new(
        "Categories.ImageNotFound",
        "The category does not have an image to remove.");

    public static readonly Error CollectionNotFound = new(
        "Collections.NotFound",
        "The collection with the specified identifier was not found.");

    public static readonly Error CollectionHasChildren = new(
        "Collections.HasChildren",
        "The collection has child collections and cannot be deleted.");

    public static readonly Error CollectionCycle = new(
        "Collections.Cycle",
        "The parent assignment would create a collection cycle.");

    public static readonly Error CollectionIsSystem = new(
        "Collections.IsSystem",
        "System-defined collections cannot be deleted.");

    public static readonly Error HistoryOperationNotFound = new("History.NotFound", "This change was not found in the history.");

    public static readonly Error HistoryRecordInvalid = new("History.RecordInvalid", "One of the chosen records is not valid.");

    public static readonly Error HistoryPreviewRequired = new("History.PreviewRequired", "Check what the restore will do before running it.");

    public static readonly Error HistoryRestoreRunning = new("History.RestoreRunning", "Another restore is running. Wait for it to finish.");

    public static readonly Error BulkEditPreviewRequired = new("BulkEdit.PreviewRequired", "Check what the edit will do before running it.");

    public static readonly Error BulkEditRunning = new("BulkEdit.Running", "Another bulk edit is running. Wait for it to finish.");

    public static readonly Error BulkEditNotFound = new("BulkEdit.NotFound", "This bulk edit was not found, or has not finished.");

    public static readonly Error BulkEditNotPermitted = new("BulkEdit.NotPermitted", "You don't have permission to change one of these fields.");

    public static Error ProductNotPublishableFreeVariant(string sku) => new(
        "Catalog.ProductNotPublishableFreeVariant", $"The variant {sku} is switched on but has no price, so it would sell for nothing. Give it a price or switch it off first.");

    public static readonly Error VariantNeedsPrice = new("Inventory.VariantNeedsPrice", "This variant has no price, so it can't be put on sale.");

    public static readonly Error PackageJobNotFound = new(
        "ImportExport.PackageJobNotFound",
        "The import/export job was not found.");

    public static readonly Error PackageNotUploaded = new(
        "ImportExport.PackageNotUploaded",
        "Upload a package before validating or executing an import.");

    public static readonly Error PackageAlreadyExecuted = new(
        "ImportExport.PackageAlreadyExecuted",
        "This import has already been executed.");

    public static readonly Error UnsupportedPackageFormat = new(
        "ImportExport.UnsupportedFormat",
        "Only .hambox, .xlsx, .xlsm, and .csv files are supported.");

    public static readonly Error PackagePasswordRequired = new(
        "ImportExport.PasswordRequired",
        "This package is password-protected. Provide the password to continue.");

    public static readonly Error InvalidPackagePassword = new(
        "ImportExport.InvalidPassword",
        "The package password is incorrect or the file is corrupted.");

    public static readonly Error PackageParsingFailed = new(
        "ImportExport.ParsingFailed",
        "The file could not be read. Check that it matches the expected template.");

    public static readonly Error ExportScopeEmpty = new(
        "ImportExport.ExportScopeEmpty",
        "Select at least one product, a filter, or the entire catalog to export.");

    public static readonly Error ExportSheetNotSupported = new(
        "ImportExport.ExportSheetNotSupported",
        "This kind of data has no sheet of its own to export.");

    public static readonly Error InvalidInstructionsImage = new(
        "Instructions.InvalidImage",
        "The uploaded image is invalid.");

    public static readonly Error InstructionsNotFound = new(
        "Instructions.NotFound",
        "Save instructions content before publishing.");

    public static readonly Error InvalidPurchaseLimit = new(
        "Catalog.InvalidPurchaseLimit",
        "Purchase limits must be greater than zero (or left empty for no limit).");
}
