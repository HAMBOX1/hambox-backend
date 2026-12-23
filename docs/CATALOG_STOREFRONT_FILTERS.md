# Storefront filters

What a customer sees in the filter panel of the store, and which admin setting decides it.

## How choices combine

- Values of one filter: any of them (OR). Different filters: all of them (AND).
- Several categories: products of any of them, sub-categories included, each product once. The panel shows the filters of
  all of them together, one group per filter key (never merged by name).
- Choosing a category **and** one under it means the one under it.
- Choices about variants (region, duration, price, in stock) must all be true of **one** published variant. A product with
  "US, 1 month" and "Global, 12 months" does not match "US + 12 months".
- Under such a choice the card quotes the price of the variants that answer it (`matchingVariantIds`): "12 months" shows the
  12-month price. Sorting by price still goes by the product's own price.
- A count is the number of products left if that value were chosen, with every other filter applied and the filter's own
  choices set aside, so alternatives keep their numbers.
- A filter that stops applying (its category was removed, its condition is no longer met) is hidden **and** its choice is
  cleared, also from the address. The server decides (`appliedAttributes`).

## Which setting does what

| Setting | Where | Effect on the store |
|---|---|---|
| Filter list of a category | Filter lists & order | Which filters show there, and in which order. No own list: the parent's; none at all: the default list; no default list: every filter that has products |
| Shown to customers | Filter lists & order | Off hides the filter |
| Shows only when | Filter lists & order | Shown after one of the given values is chosen in the other filter |
| Search box | Filter lists & order, `SearchBox` column | A search box inside the filter. Off by default |
| Active (filter) | Filter library | Off hides it everywhere, whatever the lists say |
| Active (value) | Filter library | Off hides the value; products keep it |
| Order of values | Filter library | The order in the panel. Without one: numbers, amounts and durations by size, then by name |
| Pick several | Filter library | Off: choosing a value replaces the one before. It can still be taken off |
| Show when empty | Filter library | Also lists values no product here has, greyed. A filter with nothing at all here stays hidden |
| Opens expanded | Filter library | Kept and exported, but **the store starts with every filter closed**, as the specification asks |

A value with no products is greyed and cannot be chosen; if it is already chosen it can be taken off.
Categories with no published product are not listed, unless the admin ticks "Show it to customers even when nothing in it is
published" on the category (`Category.ShowWhenEmpty`). It is then listed with a count of 0, together with the categories above it.
An inactive or draft category, or one under it, is never listed, and draft products stay invisible.

A link of the store menu can bring filters with it. The address names them in `f.p` (the API parameter `pinned`): such a filter
counts and is shown while it has a value, even where the category's own list does not have it or its condition is not met. Once
cleared it is gone. A filter that is switched off, or limited to other categories, is never pinned.

## The address

`?q=&section=&sort=&category=<id>,<id>&f={"a":{"<filter>":["<value>"]},"min":,"max":,"stock":}`. It is the only state:
reload, back, forward and shared links go through it, and older links with one category still work. On a phone choices are
kept aside until "Show results".

## API

`GET /api/v1/products/filter-panel` gives the groups, counts, category counts, price range and result count of one selection;
`GET /api/v1/products?storefront=true` gives the products of the same selection. Both go through `ProductOffers`.
