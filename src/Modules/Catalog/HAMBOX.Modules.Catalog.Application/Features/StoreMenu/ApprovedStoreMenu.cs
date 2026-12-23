using HAMBOX.Modules.Catalog.Application.Abstractions;
using HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;
using HAMBOX.Modules.Catalog.Domain.Navigation;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.Modules.Catalog.Application.Features.StoreMenu;

/// <summary>
/// The approved "Hybrid 03" menu as a starting point. An entry is linked only when exactly one category clearly has its name;
/// the others are left without a link, which hides them and flags them to the admin. No category or product is ever created.
/// </summary>
internal static class ApprovedStoreMenu
{
    /// <summary>Two spaces per level: English | Arabic | the names its category may go by, its own included where that alone says it.</summary>
    private const string Tree = """
        # categories
        Platforms | المنصات | > platforms
        Gift Cards | بطاقات الهدايا | Digital Gift Cards
          Gaming Gift Cards | بطاقات الألعاب
            PlayStation | بلايستيشن | PlayStation Gift Cards; PSN Gift Cards; PlayStation Cards
            Xbox | إكس بوكس | Xbox Gift Cards; Xbox Cards
            Steam | ستيم | Steam Gift Cards; Steam Wallet Cards; Steam Wallet
            Nintendo | نينتندو | Nintendo Gift Cards; Nintendo eShop Cards; eShop Cards; Nintendo eShop Gift Cards
            Razer Gold | ريزر جولد | Razer Gold Gift Cards; Razer Gold
          Shopping & Retail | التسوق | Shopping Gift Cards; Shopping; Shopping & Retail
            Amazon | أمازون | Amazon Gift Cards; Amazon
            Carrefour | كارفور | Carrefour Gift Cards; Carrefour
            noon | نون | noon Gift Cards; noon
          App Stores | متاجر التطبيقات | App Store Gift Cards; App Stores
            Apple & iTunes | آبل وآيتونز | Apple Gift Cards; iTunes Gift Cards; Apple; Apple & iTunes
            Google Play | جوجل بلاي | Google Play Gift Cards; Google Play
          Entertainment | الترفيه | Entertainment Gift Cards
            Netflix | نتفليكس | Netflix Gift Cards; Netflix
            Spotify | سبوتيفاي | Spotify Gift Cards; Spotify
          Food & Delivery | الطعام والتوصيل | Food Gift Cards
          Fashion & Beauty | الموضة والجمال | Fashion Gift Cards
          Home & Electronics | المنزل والإلكترونيات | Electronics Gift Cards; Electronics
          Travel & Experiences | السفر والتجارب | Travel Gift Cards
          Sports & Fitness | الرياضة واللياقة | Sports Gift Cards
          Books & Ebooks | الكتب | Books Gift Cards
        Subscriptions | الاشتراكات
          Gaming Subscriptions | اشتراكات الألعاب
            PS Plus | بلايستيشن بلس | PlayStation Plus; PS Plus Subscriptions
            Xbox Game Pass | إكس بوكس جيم باس | Game Pass; Xbox Game Pass
            EA Play | إي إيه بلاي | EA Play
            Nintendo Switch Online | نينتندو سويتش أونلاين | Switch Online; Nintendo Switch Online
          Streaming & TV | البث والتلفزيون | Streaming; Streaming Subscriptions; Entertainment & Streaming
            Netflix | نتفليكس | Netflix Subscriptions; Netflix
            YouTube Premium | يوتيوب بريميوم | YouTube Premium
            Shahid | شاهد | Shahid VIP; Shahid
          Music | الموسيقى | Music Subscriptions; Music & Audio
            Spotify | سبوتيفاي | Spotify Premium; Spotify Subscriptions; Spotify
            Anghami | أنغامي | Anghami Plus; Anghami
          Social Apps | تطبيقات التواصل | Social & Communication
          Software & AI | البرامج والذكاء الاصطناعي | AI Subscriptions
          Education & Learning | التعليم | Education; Education & Learning
        Game Top-Ups & Coins | شحن الألعاب والعملات | Game Top-Ups; Top-Ups; Game Top Ups
          PUBG Mobile UC | شدات ببجي موبايل | PUBG UC; PUBG Mobile
            Redeem Codes | أكواد الشحن | PUBG Mobile UC Codes; PUBG UC Codes
            Direct Top-Up | شحن مباشر | PUBG Mobile Direct Top-Up
          Free Fire Diamonds | جواهر فري فاير | Free Fire
          Fortnite V-Bucks | فورتنايت في باكس | V-Bucks; Fortnite V-Bucks
          Roblox Robux | روبلوكس روبوكس | Robux; Roblox
          Mobile Legends | موبايل ليجندز | Mobile Legends Diamonds
          Valorant Points | نقاط فالورانت | Valorant; Valorant Points
          Apex Coins | عملات أبيكس | Apex Legends Coins
          All Mobile Game Top-Ups | شحن ألعاب الموبايل | Mobile Game Top-Ups; Mobile Top-Ups
          PC & Console Top-Ups | شحن ألعاب الكمبيوتر والأجهزة
          Direct Top-Ups | الشحن المباشر | Direct Top-Up
        Software & Licenses | البرامج والتراخيص | Software
          Operating Systems | أنظمة التشغيل
            Windows | ويندوز | Microsoft Windows
          Office & Productivity | المكتب والإنتاجية | Productivity
            Microsoft Office | مايكروسوفت أوفيس | Office
            Microsoft 365 | مايكروسوفت 365 | Office 365
          Antivirus & Security | الحماية ومكافحة الفيروسات | Antivirus; Security
            Kaspersky | كاسبرسكي
            Bitdefender | بيتديفندر
          VPN Services | خدمات VPN | VPN
          AI Tools | أدوات الذكاء الاصطناعي
          Design & Multimedia | التصميم والوسائط | Design
            Adobe | أدوبي
            Video Editing | تحرير الفيديو
          Utilities | أدوات مساعدة
        Entertainment | الترفيه
          Streaming & TV | البث والتلفزيون | Streaming; Streaming Subscriptions; Entertainment & Streaming
          Music & Audio | الموسيقى والصوتيات | Music; Music & Audio
          Social Apps | تطبيقات التواصل | Social Apps; Social & Communication
        Mobile Recharge & eSIM | شحن الموبايل وeSIM | Mobile Recharge and eSIM
          Mobile Recharge | شحن الرصيد
          Mobile Data | باقات الإنترنت
          Travel eSIM | شريحة eSIM للسفر | eSIM
          Regional eSIM | شريحة eSIM إقليمية
        Travel & Experiences | السفر والتجارب | Travel
          Hotels | الفنادق
          Transport | المواصلات | Transportation
          Experiences | التجارب
        # platforms
        PlayStation | بلايستيشن
          Games | الألعاب | PlayStation Games; PS Games
          Gift Cards | بطاقات الهدايا | PlayStation Gift Cards; PSN Gift Cards; PlayStation Cards
          PS Plus | بلايستيشن بلس | PlayStation Plus; PS Plus Subscriptions
            Essential | إسنشيال | PS Plus Essential
            Extra | إكسترا | PS Plus Extra
            Premium / Deluxe | بريميوم / ديلوكس | PS Plus Premium; PS Plus Deluxe; PS Plus Premium / Deluxe
          DLC & Game Currency | الإضافات وعملات الألعاب | PlayStation DLC; DLC
          Accounts | الحسابات | PlayStation Accounts
        Xbox | إكس بوكس
          Games | الألعاب | Xbox Games
          Gift Cards | بطاقات الهدايا | Xbox Gift Cards; Xbox Cards
          Game Pass | جيم باس | Xbox Game Pass
          DLC & Game Currency | الإضافات وعملات الألعاب | Xbox DLC; DLC; Xbox DLC & Add-ons
          Accounts | الحسابات | Xbox Accounts
        PC Gaming | ألعاب الكمبيوتر | PC; PC Games
          Steam | ستيم
            Games | الألعاب | Steam Games
            Wallet Cards | بطاقات المحفظة | Steam Wallet Cards; Steam Wallet; Steam Gift Cards
            Accounts | الحسابات | Steam Accounts
          Epic Games | إيبيك جيمز
            Games | الألعاب | Epic Games Games
          EA App | تطبيق EA | EA
            Games | الألعاب | EA Games
            EA Play | إي إيه بلاي | EA Play
          Ubisoft Connect | يوبيسوفت كونكت | Ubisoft
          GOG | GOG | GOG.com
          Battle.net | باتل نت | Battlenet
          Other PC Platforms | منصات كمبيوتر أخرى
        Nintendo | نينتندو
          Games | الألعاب | Nintendo Games; Nintendo Switch Games
          eShop Cards | بطاقات eShop | Nintendo eShop Cards; Nintendo Gift Cards; Nintendo eShop Gift Cards
          Switch Online | سويتش أونلاين | Nintendo Switch Online
          DLC & Add-ons | الإضافات | Nintendo DLC; DLC
        Multi-Platform Gaming | ألعاب متعددة المنصات | Multi-Platform
        Other Gaming Platforms | منصات ألعاب أخرى
        Mobile Gaming | ألعاب الموبايل | Mobile Games
          PUBG Mobile | ببجي موبايل | PUBG Mobile UC
            UC Codes | أكواد UC | PUBG Mobile UC Codes; PUBG UC Codes
            Direct Top-Up | شحن مباشر | PUBG Mobile Direct Top-Up
          Free Fire | فري فاير
            Diamonds | جواهر | Free Fire Diamonds; Garena Free Fire Diamonds
            Direct Top-Up | شحن مباشر | Free Fire Direct Top-Up
          Mobile Legends | موبايل ليجندز
            Diamonds | جواهر | Mobile Legends Diamonds
          Honor of Kings | هونور أوف كينجز
            Tokens | توكنز | Honor of Kings Tokens
          EA SPORTS FC Mobile | إي إيه سبورتس FC موبايل | FC Mobile
            FC Points | نقاط FC | FC Mobile Points; EA FC Mobile Points
          Other Mobile Games | ألعاب موبايل أخرى
        # brands
        Brands | البراندات | > brands
        # service
        Support | الدعم | > /account/support
        """;

    private sealed record Named(Guid Id, string Name, bool IsTop);

    public static async Task<IReadOnlyList<StoreMenuItem>> LinkAsync(ICatalogDbContext db, CancellationToken cancellationToken)
    {
        var tree = await CategoryTree.LoadAsync(db, cancellationToken);
        var categories = (await db.Categories.AsNoTracking().Select(c => new { c.Id, c.NameEn, c.ParentId }).ToListAsync(cancellationToken))
            .Select(c => new Named(c.Id, Plain(c.NameEn), c.ParentId is null)).ToList();
        var brandFilter = await db.FilterDefinitions.AsNoTracking().Where(f => f.Key == "brand" || f.Key == "brands" || f.Key == "brand-service").OrderBy(f => f.Key).Select(f => f.Key).FirstOrDefaultAsync(cancellationToken);

        var items = new List<StoreMenuItem>();
        var above = new List<(StoreMenuItem Item, string Name)>();
        var orders = new Dictionary<(string, Guid?), int>();
        var tab = string.Empty;
        foreach (var line in Tree.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0))
        {
            if (line.StartsWith('#'))
            {
                tab = line[1..].Trim();
                above.Clear();
                continue;
            }

            var level = (line.Length - line.TrimStart().Length) / 2;
            above.RemoveRange(level, above.Count - level);
            var cells = line.Split('|', StringSplitOptions.TrimEntries);
            var rest = cells.Length > 2 ? cells[2] : string.Empty;
            var parent = above.Count > 0 ? above[^1].Item : null;
            var place = (tab, parent?.Id);
            var order = orders[place] = orders.GetValueOrDefault(place, -1) + 1;

            var content = rest.StartsWith('>') && rest[1..].Trim() is var goes
                ? goes == "brands" ? new StoreMenuItemContent(StoreMenuItemKind.Brands, cells[0], cells[1], FilterKey: brandFilter)
                    : goes.StartsWith('/') ? new StoreMenuItemContent(LabelEn: cells[0], LabelAr: cells[1], Url: goes)
                    : new StoreMenuItemContent(LabelEn: cells[0], LabelAr: cells[1], OpensTab: goes)
                : new StoreMenuItemContent(LabelEn: cells[0], LabelAr: cells[1], CategoryId: Find(cells[0], rest.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)));
            var item = StoreMenuItem.Create(Guid.NewGuid(), tab, parent?.Id, order, content);
            items.Add(item);
            above.Add((item, cells[0]));
        }

        return items;

        Guid? Find(string name, IReadOnlyList<string> others)
        {
            var exact = others.Select(Plain).ToList();

            // Inside the category of the entry above, its short name is enough: "Games" under PlayStation.
            if (above.Select(a => a.Item.CategoryId).LastOrDefault(id => id is not null) is { } inside)
            {
                var scope = tree.Descendants(inside).Skip(1).ToHashSet();
                if (Only(categories.Where(c => scope.Contains(c.Id) && (c.Name == Plain(name) || exact.Contains(c.Name)))) is { } near)
                {
                    return near;
                }
            }

            if (above.Count == 0)
            {
                var named = categories.Where(c => c.Name == Plain(name)).ToList();
                return Only(named.Where(c => c.IsTop)) ?? Only(named) ?? Only(categories.Where(c => exact.Contains(c.Name)));
            }

            // Elsewhere a short name could mean anything ("Games"), so only the listed names and the full one count: "Xbox Games".
            var full = exact.Append(Plain($"{above[^1].Name} {name}")).ToList();
            return Only(categories.Where(c => full.Contains(c.Name)));
        }

        static Guid? Only(IEnumerable<Named> found) => found.Take(2).ToList() is [var one] ? one.Id : null;
    }

    private static string Plain(string name) =>
        string.Join(' ', new string(name.ToLowerInvariant().Replace("&", " and ").Select(c => char.IsLetterOrDigit(c) ? c : ' ').ToArray()).Split(' ', StringSplitOptions.RemoveEmptyEntries));
}
