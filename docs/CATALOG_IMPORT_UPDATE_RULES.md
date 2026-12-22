# Catalog import update rules

These rules apply to the client Products sheet (`SKU`, `ParentSKU`, `VariantOptions`, `Operation`,
`GroupRules`, `SortOrder`, `ClearFields`, `ReplaceOptions`) and to the equivalent `.hambox` package fields.
They require the `20261129120000_ProductParentSkuAndSortOrder` migration.

## Stable parent identity

- The parent row's `SKU` is a stable external code, also copied to `ParentSKU`. Variant rows keep their own
  commercial SKU and point at the parent with `ParentSKU`.
- Export writes that stable code back into both columns; a legacy product without one gets a generated code.
  Option groups and options carry their group key, value, sort order and Arabic label when available.
- Matching an existing parent uses `ParentSku` first (case-insensitive), then the product id, then the `P-XXXXXXXX`
  short code our export writes for a product without a SKU. A row with no SKU is matched by category + English name.
  Duplicate parent SKUs in one file are invalid.
- A variant row may name a parent of the same file (in any row order) or any existing product. When it updates an existing
  variant, `ParentSKU` may be blank: the variant stays where it is.
- A SKU or category slug that belongs to a deleted record is reported (`DeletedSku` / `DeletedSlug`), never renamed or reused.
- Renaming a parent (or a variant) is an update, not a move. Reparenting requires a different `ParentSKU` or an
  explicit `Move`.

## Safe updates and blank cells

- A blank cell means "not provided": the current value is preserved. Blank prices, descriptions, status, sort order
  and option cells never clear stored data.
- `ClearFields` is the only explicit way to empty named fields (for example `Description;AdditionalDescription`).
  A field is cleared only when it is named there.
- `ReplaceOptions` (or `Operation=Replace`) is the only explicit way to replace a variant's whole option set.
  `VariantOptions` (and `GroupRules` on the parent) are read as `group=value` pairs; Arabic labels are used in
  generated names when present, and repeated option labels appear only once in a generated variant name.
- Existing variants keep their internal id, SKU, cost price and member price on update and move. `MoveToProduct`
  only changes the owning product (and inherits the old base price when the variant had no price of its own).
- Import never auto-deletes products, variants, options or inventory codes absent from the file. Group sheets no
  longer auto-generate Cartesian variants: only rows written as variants are imported.

- `VariantOptions` without `ReplaceOptions` changes only the groups it names.
- A Products sheet never changes stock, pricing-sheet fields or supplier mappings of an existing product.
- `ClearFields` accepts `Description`, `AdditionalDescription`, `AdditionalCategories` and `InternalCategories` on a parent,
  and `Description`, `AdditionalDescription` and `VariantOptions` on a variant. Any other name is an error.

## Sheets of their own: Categories, Internal Categories, Pricing

Each page (Categories, Internal Categories, Products → "Prices (Excel)") has Download template, Export and Import. The template
and the export have the same columns, and importing an untouched export changes nothing.

- **Categories.** `FilterGroups` and `ExcludedFilterGroups` only change what is different: labels, conditions and order of the
  filters that stay are kept, and a filter taken out is hidden, not deleted. A blank cell keeps the list; `ClearFields` empties it.
- **Internal Categories.** `Key` (`INT-xxxxxxxx`) names the record, so a rename or a move is an update. `Color` is a colour name
  (Blue, Green, …) or `#rrggbb`. `SortOrder` must be a number. The old `Collections` sheet is still read.
- **Pricing.** One row per variant SKU.
  - Only a price that differs from the stored one is checked and saved. A variant without a price of its own is written with the
    product's price, and stays without one unless that cell is changed.
  - `Normal`, `Sale`, `Elite` and `Compare-at` must be above zero, also after conversion to USD. `Sale` must be below `Normal`, and
    `Normal` cannot be lowered to or below a sale that has not ended.
  - `Currency` is required next to an amount. The check shows the USD price that will be saved: `25.00 (100.00 SAR)`.
  - Dates are UTC. A `Sale End` without a time means the whole day. A blank date keeps the current one; naming it in
    `ClearFields` leaves that side open. A new `Sale Price` on a sale that has ended needs a new `Sale End`.
  - `ClearFields`: `Sale Price` (ends the sale), `Sale Start`, `Sale End`, `Elite Price`, `Compare-at Price`, `Cost Price`. `Normal Price` cannot be cleared.
  - The cost column needs `Catalog.Inventory.ViewCosts`: without it the export leaves it empty and the import refuses it.
- An export from the products page covers the ticked products, else everything the filters match on every page, else the catalog.

## References and new records

- An unknown category, internal category, option group or parent is reported on its row. It is created only when the admin
  approves it in the wizard; approved categories are created Inactive.
- A category created by a Categories sheet is Inactive unless its row says `Active`.
- A new product is always Draft. An existing product may become Active when, after the whole file is applied, it has an
  Active variant with a price above zero.
- `GroupRules` names the option that reveals a conditional group: `Region:Region:Optional:Type=Key`.

## Preview and execution

- Validation and execution call the same planner (`CatalogImportPlanner`) with the same corrections, mode, strategy and row
  overrides. The report carries a `Fingerprint`; if the catalog changed in between, execution stops and nothing is saved.
- `Mode` is `Upsert`, `CreateOnly` or `UpdateOnly`.
- A file with row errors is not imported at all unless the admin approves importing only the valid rows (`AllowPartial`).
- Row numbers are the Excel row numbers. When rows come from several category tabs they are numbered in one run.
- The whole import is one transaction, and a job that already completed is not run twice.

## Explicit operations

`Operation` is per row and overrides the wizard's duplicate strategy:

| Operation | Meaning |
|---|---|
| `Auto` / blank | Follow the global duplicate strategy. |
| `Create` | Only create; an existing SKU is invalid. |
| `Update` | Only update an existing row; a missing SKU is invalid. |
| `Move` | Reparent an existing variant to the row's `ParentSKU`. |
| `Replace` | Replace the existing variant's options; optional `VariantOptions` may be empty to clear them. |
| `Skip` | Leave the existing row untouched. |
| anything else | An error on that row. |

Conflicting selections (for example `Create` against an existing SKU, duplicate parent SKUs, or two variants with
the same option combination for one product) are rejected as `Invalid` before execution.

## Preview status and counts

The validation step is read-only. It reports each row as `New`, `Updated`, `Duplicate`, `Invalid`, `Move`, `Replace`
or `Skip`, and the summary carries `NewCount`, `UpdatedCount`, `DuplicateCount`, `InvalidCount`, `MoveCount`,
`ReplaceCount` and `SkipCount`. Rows that would change data include before/after `Changes` entries (for example
`ParentSku: PARENT-A → PARENT-B`, `Options`, `SortOrder`), so an operator can confirm the exact effect before
executing. A no-op is `Duplicate`; it is not an error and is not rewritten.

## Permissions and audit expectations

- Templates, upload, validation, lookup and execution require `Catalog.Products.Import`; export requires
  `Catalog.Products.Export`.
- The catalog package job records its creator and execution summary. Before executing, review the preview counts
  and changes for every `Move`, `Replace` and `ClearFields` row, especially when the file came from an external
  supplier. Keep the uploaded file and validation result with the change record for audit.
