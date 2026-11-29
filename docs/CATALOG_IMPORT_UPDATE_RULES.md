# Catalog import update rules

These rules apply to the client Products sheet (`SKU`, `ParentSKU`, `VariantOptions`, `Operation`,
`GroupRules`, `SortOrder`, `ClearFields`, `ReplaceOptions`) and to the equivalent `.hambox` package fields.
They require the `20261129120000_ProductParentSkuAndSortOrder` migration.

## Stable parent identity

- The parent row's `SKU` is a stable external code, also copied to `ParentSKU`. Variant rows keep their own
  commercial SKU and point at the parent with `ParentSKU`.
- Export writes that stable code back into both columns; a legacy product without one gets a generated code.
  Option groups and options carry their group key, value, sort order and Arabic label when available.
- Matching an existing parent uses `ParentSku` first (case-insensitive), then a Guid id fallback, then the legacy
  category + English name key. Duplicate parent SKUs in one file are invalid.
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
