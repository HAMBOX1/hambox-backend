using HAMBOX.Application.Abstractions;
using HAMBOX.Modules.Catalog.Domain.Instructions;
using HAMBOX.Modules.Commerce.Application.Features.Account.Library;
using HAMBOX.Modules.Commerce.Domain.Orders;
using HAMBOX.UnitTests.Commerce.TestDoubles;

namespace HAMBOX.UnitTests.Commerce.Account;

public sealed class LibraryInstructionsAfterMoveTests
{
    private sealed class Customer : ICurrentUserService
    {
        public string? UserId => "user-1";
        public string? DisplayName => null;
        public bool IsAuthenticated => true;
        public bool IsAdminContext => false;
        public Guid? SessionId => null;
    }

    [Fact]
    public async Task ACustomer_KeepsTheInstructions_OfAVariantThatMovedToAnotherProduct()
    {
        var (commerce, catalog) = CommerceTestDbContextFactory.Create();
        Guid boughtUnder = Guid.NewGuid(), variantId = Guid.NewGuid();
        var order = Order.Create("user-1", "ORD-1", "b@example.com", "US", "development", 10m, 0m, 0m, 10m,
            [(boughtUnder, "Product", 1, 10m, (Guid?)variantId, (string?)null, (Guid?)null, (Guid?)null, (decimal?)null, (decimal?)null)]);
        order.RecordPayment("development", "t");
        order.Complete();
        commerce.Orders.Add(order);
        await commerce.SaveChangesAsync();
        var instructions = ProductInstructions.CreateDraft(boughtUnder, variantId, "How to use it", "<p>Steps</p>");
        instructions.Publish();
        instructions.MoveToProduct(Guid.NewGuid());
        catalog.ProductInstructions.Add(instructions);
        await catalog.SaveChangesAsync();

        var result = await new GetLibraryItemInstructionsQueryHandler(commerce, catalog, new Customer())
            .Handle(new GetLibraryItemInstructionsQuery(order.Items.Single().Id), CancellationToken.None);

        Assert.True(result.IsSuccess);
        Assert.Equal("How to use it", result.Value.Title);
    }
}
