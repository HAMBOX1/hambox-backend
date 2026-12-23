# HAMBOX specification v2.0 (29 Nov 2026) — implementation status

Status of each section on branch `feat/catalog-spec-v2`. "Done" means implemented and covered by a passing automated test;
nothing here is deployed until it says so.

| § | Requirement | Status |
|---|---|---|
| 3 | Re-importing products with saved categories, internal categories or options | Done |
| 3 | Preview and execution use one plan; changed catalog stops the run | Done |
| 3 | Create only / Update only / Upsert modes | Done |
| 3 | Status-only, variant-only and price-independent rows; blank keeps, ClearFields clears | Done |
| 3 | Unknown references reported, created only on approval (Inactive) | Done |
| 3 | Deleted SKU / slug conflicts reported on the row | Done (restore from the wizard: not started) |
| 3 | No silent partial import; explicit approval | Done |
| 3 | Unchanged re-import is a no-op; 10,000 rows | Done |
| 3 | A product is never identified by its name alone; a copy ("Rename") obeys the rules of a new product; a skipped row has no effect | Done |
| 3 | Return the persisted SKU and an outcome per row in the import result | Not started (counts, errors and new groups are returned) |
| 3 | Conditional option groups, same value in two groups, labels round trip | Done |
| 2 | Move variants to a new or existing parent through Excel, keeping codes, prices, instructions, supplier links and carts | Done |
| 2 | A name typed on a Variant row counts when `OwnFields` lists it; otherwise the import says it was not saved | Done, deployed 2026-12-22 |
| 2 | Variant's own names, descriptions, main picture, categories, internal categories, filters and limits; inherit, override, inherit again (dialog, Excel, Bulk Edit) | Mostly done, deployed 2026-12-22. See CATALOG_VARIANTS.md. Missing: a gallery per variant, own promotions, showing the affected variants before a product is edited |
| 2 | Detach / Attach / Move / Split / Consolidate with preview, collisions, one history entry and undo; old links lead to the new product | Done, deployed 2026-12-22 |
| 4 | Bulk Edit for Products and Variants with preview | Mostly done, deployed 2026-12-22. See CATALOG_BULK_EDIT.md. Variants' own names, descriptions, categories, filters and limits, and inheriting them again: done with section 2, deployed 2026-12-22. Missing: images, supplier links, promotions, restoring an archived variant as a draft |
| 4 | Change History, Import History, undo and restore | Mostly done, deployed 2026-12-22. See CATALOG_CHANGE_HISTORY.md. Missing: supplier links edited by hand, a history link on the filter and internal category pages, comparing the previous and current workbook |
| 3 | Warn when a sheet has a column that is not used (a price column in the Products sheet is ignored; prices go in the Pricing sheet) | Done for the client's sheets, deployed 2026-12-22 |
| 5 | Category / internal category / pricing round trips, page buttons, View Products, colour and sort order | Mostly done, deployed 2026-12-22. See CATALOG_IMPORT_UPDATE_RULES.md. A category's products do not include those of its sub-categories. Missing: sale, compare-at and dates are read-only in the prices list (change them with Bulk Edit or Excel); no currency or pricing mode column; the two category pages export everything, not a selection; sort order by dragging or Excel only; wizard and row messages in English |
| 6 | Filter Lists & Order Excel round trip, variants' filter values and purchase limits in Excel | Done, deployed 2026-12-22. See CATALOG_IMPORT_UPDATE_RULES.md. Error messages of the import are in English |
| 7–8 | Storefront filter logic and experience: several categories, same-variant matching, counts, phone panel, shareable address, admin preview | Mostly done, deployed 2026-12-23. See CATALOG_STOREFRONT_FILTERS.md. An empty public category can be shown on purpose (section 9). Missing: real filter lists are still to be entered: with no default list, All Items shows every filter that has products |
| 9 | Hybrid 03 navigation: three tabs, View all, brands A–Z, icons, banners, schedule, preview, undo; showing an empty category on purpose | Done, deployed 2026-12-23. See CATALOG_STORE_MENU.md. The admin still has to load the approved menu, link what was not recognised and save. Missing: logos beside brands (filter values have no picture) |
| all | Arabic text for the import wizard and its messages | Not started |

## Appendix A acceptance tests (catalog engine)

Tests are in `tests/HAMBOX.IntegrationTests/Catalog/CatalogImportExecutionTests.cs` and run against SQL Server.

| # | Test | Evidence |
|---|---|---|
| 1 | Update a parent without a duplicate | `ReimportingAProductThatAlreadyHasItsCategoriesAndOptions_Succeeds` |
| 2–3 | Move the India variants, replace their options | `TheSpecsRegionExample_LeavesOnlyDurationOnTheNewParent` |
| 4–5 | Ids, SKUs, codes, prices, supplier links kept on a move | `MovingAVariant_KeepsItsCodesAndPrices_AndMovesItsSupplierLinkInstructionsAndCarts`, `MovingAVariant_TakesItsSupplier_AndOnlyAMergeRetiresTheOldProductsOwnLink` |
| 6 | Split and consolidate | `CatalogStructureTests` (13), `VariantRelocationTests` (2) |
| 7 | Same file twice | `ImportingTheSameNewSheetTwice_SecondTimeIsANoOp`, `ExportThenImportUnchanged_ChangesNothing` |
| 8 | Blank cells keep values | `StatusOnlySheet_ChangesNothingButTheStatus`, `ACategorySheet_KeepsBlankCells_AppliesOrder_AndRefusesALoop` |
| 9 | Invalid relations rejected, nothing partial | `InvalidRows_BlockTheWholeImportUnlessPartialIsApproved`, `AnOptionOfAConditionalGroup_NeedsTheOptionThatRevealsIt` |
| 10 | English and Arabic variant names | `AVariantRow_SavesContentOfItsOwn_RoundTrips_AndFollowsAgainWhenCleared`, `VariantContentTests` |
| 11 | Orders, fulfilment and publication statuses kept | Statuses: covered. Orders on a structural move: `AMovedVariant_TakesItsOpenBusinessWithIt_AndLeavesHistoryAlone`. A paid order after a move: `APaidOrder_IsStillDelivered_WhenItsVariantMovedToAnotherProductMeanwhile`. The import never writes orders; no dedicated test |
| 12 | 10,000 rows | `TenThousandRows_ImportAndReimport` (create, unchanged, update) |

Appendix B (filter configuration): lists, order, names, conditions and values can be imported (section 6); the storefront logic is
done (sections 7–8, `StorefrontFilterTests`); entering the real configuration is not. Appendix D (navigation): done (`StoreMenuTests`, `store-menu.component.spec.ts`).
