using HAMBOX.IntegrationTests.Referrals;
using HAMBOX.Modules.Commerce.Application.Variants;
using HAMBOX.Modules.Commerce.Domain.Account;
using HAMBOX.Modules.Commerce.Domain.Business;
using HAMBOX.Modules.Commerce.Domain.Carts;
using HAMBOX.Modules.Commerce.Domain.Memberships;
using HAMBOX.Modules.Commerce.Domain.Orders;
using HAMBOX.Modules.Commerce.Domain.Promotions;
using HAMBOX.Modules.Commerce.Domain.Rewards;
using HAMBOX.Modules.Commerce.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace HAMBOX.IntegrationTests.Commerce;

/// <summary>What follows a variant to its new product, on SQL Server: these are set-based updates that no in-memory database can run.</summary>
public sealed class VariantRelocationTests : IAsyncLifetime
{
    private readonly string _connection =
        $"Server=(localdb)\\MSSQLLocalDB;Database=HamboxRelocation_{Guid.NewGuid():N};Trusted_Connection=True;TrustServerCertificate=True";

    private CommerceDbContext Open() => new(new DbContextOptionsBuilder<CommerceDbContext>().UseSqlServer(_connection).Options, new FakeCodeProtector());

    public async Task InitializeAsync()
    {
        await using var db = Open();
        await db.Database.EnsureCreatedAsync();

        // Only the links to a product and a variant matter here, not the accounts and promotions around them.
        await db.Database.ExecuteSqlRawAsync("EXEC sp_MSforeachtable 'ALTER TABLE ? NOCHECK CONSTRAINT ALL'");
    }

    public async Task DisposeAsync()
    {
        await using var db = Open();
        await db.Database.EnsureDeletedAsync();
    }

    private async Task<string> OrdersAsync()
    {
        await using var db = Open();
        var model = db.Model;
        string Table(Type type) => $"[{model.FindEntityType(type)!.GetSchema()}].[{model.FindEntityType(type)!.GetTableName()}]";
        return await db.Database.SqlQueryRaw<string>(
            $"SELECT CONCAT((SELECT * FROM {Table(typeof(Order))} ORDER BY Id FOR JSON PATH), (SELECT * FROM {Table(typeof(OrderItem))} ORDER BY Id FOR JSON PATH)) AS [Value]").SingleAsync();
    }

    [Fact]
    public async Task AMovedVariant_TakesItsOpenBusinessWithIt_AndLeavesHistoryAlone()
    {
        Guid from = Guid.NewGuid(), to = Guid.NewGuid(), moved = Guid.NewGuid(), stays = Guid.NewGuid();
        var later = DateTimeOffset.UtcNow.AddDays(5);
        BusinessQuote Quote(string number) => BusinessQuote.Create(number, Guid.NewGuid(), later, null, "admin",
            [BusinessQuoteLine.Create(from, moved, "P", "M", 1, 5m), BusinessQuoteLine.Create(from, stays, "P", "S", 1, 5m)]);
        BusinessQuote open = Quote("Q-1"), declined = Quote("Q-2");
        declined.Send();
        declined.Decline(DateTimeOffset.UtcNow);
        var order = Order.Create("u", "O-1", "u@example.test", "EG", "card", 10m, 0m, 0m, 10m,
            [(from, "Old product", 1, 10m, moved, "SKU-M", Guid.NewGuid(), Guid.NewGuid(), 4m, null)]);
        var cart = ShoppingCart.CreateForUser("u");
        cart.AddOrUpdateItem(from, 1, 5m, moved);
        cart.AddOrUpdateItem(from, 1, 5m, stays);
        string before;
        await using (var db = Open())
        {
            db.AddRange(open, declined, order, cart,
                CustomerAlertSubscription.CreateForUser("u", default, moved, from, null),
                RewardItem.Create(from, moved, 100, null, null, null, false, 0, true, null, null), RewardItem.Create(from, stays, 100, null, null, null, false, 0, true, null, null),
                BusinessPrice.Create(null, from, moved, 1, 4m, null, null), BusinessPrice.Create(null, from, null, 1, 4m, null, null));
            await db.SaveChangesAsync();
            before = await OrdersAsync();
            Assert.Contains(moved.ToString(), before, StringComparison.OrdinalIgnoreCase);
            await new CommerceVariantRelocator(db).MoveVariantAsync(moved, to);
        }

        Assert.Equal(before, await OrdersAsync()); // every column of the order and its lines
        await using var read = Open();
        Assert.Equal(to, (await read.CartItems.SingleAsync(c => c.ProductVariantId == moved)).ProductId);
        Assert.Equal(from, (await read.CartItems.SingleAsync(c => c.ProductVariantId == stays)).ProductId);
        Assert.Equal(to, (await read.CustomerAlertSubscriptions.SingleAsync()).ProductId);
        Assert.Equal(to, (await read.RewardItems.SingleAsync(r => r.ProductVariantId == moved)).ProductId);
        Assert.Equal(from, (await read.RewardItems.SingleAsync(r => r.ProductVariantId == stays)).ProductId);
        Assert.Equal(to, (await read.BusinessPrices.SingleAsync(p => p.ProductVariantId == moved)).ProductId);
        Assert.Equal(from, (await read.BusinessPrices.SingleAsync(p => p.ProductVariantId == null)).ProductId);
        var quotes = await read.BusinessQuotes.Include(q => q.Lines).ToListAsync();
        Assert.Equal([to, from], quotes.Single(q => q.Id == open.Id).Lines.OrderBy(l => l.Sku).Select(l => l.ProductId));
        Assert.All(quotes.Single(q => q.Id == declined.Id).Lines, l => Assert.Equal(from, l.ProductId));
    }

    [Fact]
    public async Task ProductTerms_CountWhatIsTiedToTheProductItself()
    {
        Guid tied = Guid.NewGuid(), free = Guid.NewGuid();
        var plan = MembershipPlan.Create("Elite", "elite", null, 5m, 30, 0);
        plan.SetExclusiveProducts([tied]);
        await using (var db = Open())
        {
            db.AddRange(plan, BusinessPrice.Create(null, tied, null, 1, 4m, null, null), BusinessPrice.Create(null, tied, Guid.NewGuid(), 1, 4m, null, null),
                PromotionTarget.Create(Guid.NewGuid(), PromotionTargetType.Product, tied), PromotionTarget.Create(Guid.NewGuid(), PromotionTargetType.Category, tied));
            await db.SaveChangesAsync();
        }

        await using var read = Open();
        var terms = await new CommerceVariantRelocator(read).GetTermsAsync([tied, free]);
        Assert.Equal([plan.Id], terms[tied].PlanIds);
        Assert.Equal((1, 1), (terms[tied].BusinessPrices, terms[tied].Rules));
        Assert.Equal((0, 0, 0), (terms[free].PlanIds.Count, terms[free].BusinessPrices, terms[free].Rules));
    }
}
