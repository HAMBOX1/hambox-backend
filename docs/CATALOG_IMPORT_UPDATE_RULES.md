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
- `VariantGroups` on a product that exists also sets the order of the groups it lists; groups it leaves out stay where they are,
  and a group's own name, Arabic name and rules are not touched.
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
  and `Description`, `AdditionalDescription` and `VariantOptions` on a variant. `PurchaseLimits` works on both. Any other name is an error.
- `MaxPerOrder`, `MaxPerDay`, `ManualReview` and `EliteExempt` are the purchase limits. A blank cell keeps, `(none)` means no maximum.
  The first own limit of a variant that follows its product takes the other three from the product. `PurchaseLimits` in `ClearFields`
  makes a variant follow its product again, and leaves a product without limits.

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
- **Filter Lists** (Filters page). One row per filter of a category's list; `(default)` is the store's default list.
  - `Operation`: blank adds the filter or changes what the row fills in, `Remove`, `Exclude` (stays, hidden), `Replace` (the file's
    rows are the whole list), `Inherit` (drop the own list). The first change to a category that inherits starts from the list it follows.
  - `ShowWhenFilter` + `ShowWhenValues` show a filter only when another one has one of these values.
  - `SearchBox` (yes/no) puts a search box inside the filter on the store. It is off unless asked for; a file without the column keeps it.
  - Unknown categories, filters and values are errors. The file runs whole or not at all, and needs `Catalog.Categories.Edit` as well.
- An export from the products page covers the ticked products, else everything the filters match on every page, else the catalog.

## Filter values and the filter library (Filters page → Import / export)

- **Products and variants.** `RecordType` says whose values a row holds; without it the row is a product. One column per filter key,
  values separated by `|`, matched by key or label (EN or AR). A column that is not in the sheet is left alone.
  - Variant rows: a blank cell changes nothing in any mode, `(none)` leaves the variant without a value, `(inherit)` makes it follow its product.
  - Merge adds to what the record has now, inherited values included, so adding a value the product already has changes nothing. Use
    Replace to give a variant only some of its product's values.
  - Undo is in the page's import history; it skips what was edited since.
- **Library.** Creates filters and values or changes the filled-in fields. Blank keeps, `(none)` empties an Arabic name or
  `OnlyInCategories`, nothing is deleted. Undo is in Change History.
- Both check first and apply only what was checked: if the data changed in between, the file has to be checked again.
- The counts beside a filter cover the category and those below it, products of any status, themselves or through a variant; the published ones are shown apart.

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

The validation step is read-only. It reports each row as `New`, `Updated`, `Duplicate`, `Invalid`, `Move`, `Replace`,
`Skip` or `Removed` (filter lists), and the summary carries `NewCount`, `UpdatedCount`, `DuplicateCount`, `InvalidCount`, `MoveCount`,
`ReplaceCount`, `SkipCount` and `RemovedCount`. Rows that would change data include before/after `Changes` entries (for example
`ParentSku: PARENT-A → PARENT-B`, `Options`, `SortOrder`), so an operator can confirm the exact effect before
executing. A no-op is `Duplicate`; it is not an error and is not rewritten.

## Result of every row

A completed import keeps one line per row of the file: `Created`, `Updated`, `Moved`, `Replaced`, `Removed`, `Unchanged`,
`Skipped`, `Failed` or `NotIncluded`, with the reasons and what the record is called now (a product's or variant's SKU as saved,
the short code of a product without one, a category's slug). Option groups and values read out of a product or variant row have no
line of their own unless they failed. Row 0 is a record the import added itself, such as Uncategorized.

- `GET /catalog/import-export/jobs/{id}/rows?outcome=&page=&pageSize=` reads them; the job's download is the same list as Excel.
- They are stored as a file in the private uploads folder, not in the job row. If they can't be stored the import still completes.
- Codes are masked, and values and costs are not repeated there. Imports from before this have no rows.

## Language

Whatever the admin reads follows the language of their screen (`Accept-Language`; the saved one only without it); what they type in a sheet (columns, statuses, operations) stays English. Put both
texts at the call site with `AdminLanguage.Say(english, arabic)`; a refused request's text is in `SharedResources*.resx` under
`Errors.{code}`. `ImportMessagesTests` fails when either is missing. The job runs in the language of whoever started it. Numbers and
dates in the plan are always formatted the same way, and a change whose text is a sentence carries a neutral `Stamp`, because the
plan's fingerprint is compared between the check and the run.

## Permissions and audit expectations

- Templates, upload, validation, lookup and execution require `Catalog.Products.Import`; export requires
  `Catalog.Products.Export`.
- The catalog package job records its creator and execution summary. Before executing, review the preview counts
  and changes for every `Move`, `Replace` and `ClearFields` row, especially when the file came from an external
  supplier. Keep the uploaded file and validation result with the change record for audit.
