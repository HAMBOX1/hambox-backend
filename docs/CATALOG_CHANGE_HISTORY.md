# Catalog change history and restore

## What is recorded
Every save of a product, variant, option, image, instruction, category, internal category, filter or template writes its before and after values in the same transaction (`CatalogHistoryInterceptor`). Saves of one request, or of
one import, form one operation with a user, time, source and file. A save that fails or changes nothing leaves no history.

Never recorded: codes, batches, reservations, stock counts, orders, payments. A new catalog table must be added to
`CatalogHistoryModel` or to the list in `EveryTableIsEitherInTheHistoryOrLeftOutOnPurpose`, or that test fails.

Supplier links are recorded when an import, a move or a merge changes them. Links edited by hand on the Suppliers page
are not recorded yet; a restore still notices such an edit and does not overwrite it.

Changes made directly in the database, and changes from before the deployment, are not in the history.

## Restoring
Check first (`restore/preview`), then run (`restore`) as a background job with the fingerprint of that check. Scopes: one
operation, or everything since a point. `Roots` limits it to chosen products or categories.

- A field edited later is a conflict: that record is blocked. Later edits of other fields stay.
- What the operation created is removed (soft delete, and its SKU or link name is freed), unless customers ordered it, it
  has codes, or something was added to it later.
- Blocked records stop the whole restore unless the admin chose to leave them out.
- One transaction. The result is read back and compared; if it does not match, nothing is kept.
- A restore is recorded too, so it can be undone.

## Permissions
`Catalog.History.View` and `Catalog.History.Restore`. The Owner role gets both when the API starts; other roles need them
granted. Costs show as dots without `Catalog.Inventory.ViewCosts`.

## Retention
History is kept without a limit, and there is no clean-up job. Deleted product and category image files are now kept on
disk so a restore can bring them back. The daily database backup is still the way back from anything outside the catalog.

## Deployment
Run `scripts/deploy-apply-catalog-change-history.sql` before the new API. It adds three tables and changes no existing one.
