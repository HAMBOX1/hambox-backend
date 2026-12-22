# Variants as records of their own (spec section 02)

## Own values and inherited values

A variant can have its own value for anything its product describes. What it doesn't have, it takes from the product, live: nothing is copied.

| Field | Own value stored in | Inherits when |
|---|---|---|
| Name EN / AR | `ProductVariants.NameEn`, `NameAr` | null: *computed* from product name + ordered option labels |
| Description EN / AR | `DescriptionEn`, `DescriptionAr` | null |
| Additional description EN / AR | `DescriptionHtml` (already there), `AdditionalDescriptionAr` | null |
| Main picture | `ImageUrl` | null |
| Primary category | `CategoryId` | null |
| Additional categories | `VariantCategories` | `HasOwnCategories = 0` |
| Internal categories | `VariantCollectionItems` | `HasOwnCollections = 0` |
| Filter values | `VariantFilterValues`, per filter | no row for that filter. A row without a value means "its own, and empty" |
| Purchase limits, manual review | `MaxQuantityPerOrder`, ... | `HasOwnLimits = 0` |

`VariantContent` is the only place that works out the effective value. New tables only and nullable/defaulted columns, so the
previous version of the site keeps working on the new schema.

## Structure

Detach, attach, move, split and consolidate are one operation: *these variants go to this parent, with these options*.
`CatalogStructureEditor` previews and runs it with the same code, like bulk edit does (fingerprint, row locks, one transaction,
one history entry that can be restored).

- The variant row is moved, never recreated: id, SKU, price, codes, suppliers, delivery, instructions stay.
- What it inherited from the old product is kept as its own value when the new parent would give it something else (`KeepContent`).
- A detached variant gets a new Draft product that carries its content. Going live is a separate, explicit choice.
- Empty parents stay unless the admin asks to archive them.
- Blocked: a combination another variant of the target already has, an incomplete combination, a deleted/archived target, a
  product without any variant (there is no sellable record to move).
- Orders are never rewritten. Delivery and customer instructions look the variant up where it lives now.

## Excel

Variant rows use the same columns as parents. A blank cell changes nothing. `ClearFields` makes the field inherit again.
A name cell is only taken as an own name when the `OwnFields` column names it, because older files carry a computed name there.
`OwnFields` lists what the variant doesn't inherit.

Purchase limits have columns in the same sheet. A variant's own filter values are in the Filters page's sheet, in rows with `RecordType` Variant.
Both are described in CATALOG_IMPORT_UPDATE_RULES.md.

Moving variants with a sheet points the old link of an emptied product to the new one, like the dashboard does. It does not keep what
a variant took from its old product: the sheet says what the variant is, and the rest follows the new parent.
