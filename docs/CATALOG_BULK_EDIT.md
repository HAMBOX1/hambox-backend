# Catalog bulk edit

Change many products and variants at once: choose the fields, preview every change, run. Page: `/admin/products/bulk-edit`,
opened from the selection bar of the products list (products, all their variants, or both) or of the variants inside a product.

## How it works

- One code path. `CatalogBulkEditor` loads the records, edits them with their own domain methods and reads the changes the way
  the history does. The preview throws the edits away; a run saves them.
- A run needs the fingerprint of its preview. If the result would differ in any value, nothing is changed and the admin previews again.
  During the run the products and variants are locked against other writers, so nothing can change between the check and the save.
- A run is a background job (`Catalog.BulkEdit`). Its row in `catalog.CatalogBulkEditRuns` is completed in the same transaction as
  the changes, so a job that is retried can't raise a price twice.
- One blocked record stops the run until the admin ticks "leave out what can't be changed". A blocked record gets none of its changes.
- Every run is one entry in the change history (source Bulk) and can be undone there.
- Up to 30,000 records per edit. Archived records are left out unless asked for.

## Rules worth knowing

- Percentages work from the current value. A variant without its own price follows its product: when both are edited it is not raised
  twice; when only variants are edited it gets its own price, and the preview says so.
- A running or coming sale has to stay below the normal price, also on variants that only follow a changed product.
- Going live needs a price. The same rule (`CatalogLifecycle`) now applies to publishing a product, activating one, all or chosen
  variants, and showing an option again. No edit may leave a live variant without a price, and a product can't be published while one
  of its variants is switched on without a price. Variants delivered by a supplier are exempt: their price can come from the supplier.
- No stock, no delivery or an unpublished product are warnings, not blocks.
- Permissions: product fields `Catalog.Products.Edit`, variant fields `Catalog.Inventory.Edit`, cost and margin also
  `Catalog.Inventory.ViewCosts`. Checked at the preview and at the start.

## Not covered

Variant-level names, categories, filters, images and purchase limits (variants have no storage for them yet), options and
restructuring, images, supplier links, promotions (they keep their own quick action on the products list), inheriting categories or
filters from a parent, restoring an archived variant as a draft.

## Deploy

Back up, run `scripts/deploy-apply-catalog-bulk-edit.sql` (one new table), then deploy the API and the dashboard.
