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
| 3 | Conditional option groups, same value in two groups, labels round trip | Done |
| 2 | Move variants to a new or existing parent through Excel | Done |
| 2 | Variant's own names, categories, filters; inheritance; Detach / Attach / Split / Consolidate | Not started |
| 4 | Bulk Edit for Products and Variants with preview | Not started |
| 4 | Change History, Import History, undo and restore | Not started |
| 5 | Category / internal category / pricing round trips, page buttons, View Products, colour and sort order | Partly: import keeps blanks and applies order |
| 6 | Filter Lists & Order Excel round trip | Not started |
| 7–8 | Storefront filter logic and experience | Not started |
| 9 | Hybrid 03 navigation | Not started |
| all | Arabic text for the import wizard and its messages | Not started |
