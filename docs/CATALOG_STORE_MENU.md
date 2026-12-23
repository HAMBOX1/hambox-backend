# The store menu (Hybrid 03)

Admin → Catalog → Store menu. The menu opens from the button in the store's header, on computers and phones. Until a menu has been
saved there is no button, and the header is as it was. The quick links in the header, the footer and the Homepage Sections are
separate and unchanged.

## What an item is

One table, `catalog.StoreMenuItems`; an item points at the catalog and never changes it. Tabs: categories, platforms, brands, and
"service" (shown under every tab). Up to three levels.

| Kind | What it does |
|---|---|
| Link | Goes to a category and/or filter values, to a page, or to another tab; holds other items; or both |
| Banner | Text, picture and colours, anywhere between the other items; may have a link |
| Brands | Every value of one library filter (chosen by the admin, normally `brand`) with something on sale, A–Z, with search. A brand sold in several categories opens to show them |

Every item has names in both languages (empty = the category's own name), an optional picture, visibility and an optional
schedule. Links are either a page of the store (`/...`) or `https://`.

## What customers see

`GET /api/v1/storefront/menu` returns only what may be shown. Left out: hidden items, items outside their dates, links with no
published product, links to a category that is deleted, inactive, a draft or under such a category, filters that are not in the
library, and groups with nothing left in them. A category with `ShowWhenEmpty` is shown although empty. Product counts are kept for
one minute; edits and dates count at once, though a page that is already open asks again only when the menu is opened a minute later.

"View all" opens the item's own page. A group without one opens the categories inside it together; if something in it is not a
plain category there is no "View all". A menu link replaces whatever the customer had chosen before.

## Editing

The page works on a copy and shows it as customers would see it. Saving sends the whole menu with the version that was opened; if
someone else saved in between it is refused (409). Each item that is not shown says why. Saving needs `Catalog.Categories.Edit`.
Every save is one entry in the change history and can be undone, also after a linked category is gone.

"Load the approved menu" fills the page with the approved tree and links an item only when exactly one category clearly has its
name or one of the names listed for it in `ApprovedStoreMenu.cs`, which include those of the live store (87 of 133 on 2026-12-23).
The brands list takes the filter `brand`, `brands` or `brand-service`. The rest stay without a link, hidden and marked. Nothing is created and nothing is saved until Save is pressed.

## Deploying

Run `scripts/deploy-apply-store-menu.sql` (safe to repeat) before the code.
