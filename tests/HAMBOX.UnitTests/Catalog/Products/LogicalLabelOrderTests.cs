using HAMBOX.Modules.Catalog.Application.Features.Products.Storefront;

namespace HAMBOX.UnitTests.Catalog.Products;

/// <summary>Filter values read in the order a person expects, not letter by letter.</summary>
public sealed class LogicalLabelOrderTests
{
    [Theory]
    [InlineData("7 Days|1 Month|3 Months|12 Months|2 Years")]
    [InlineData("3 أيام|1 شهر|6 أشهر|1 سنة")]
    [InlineData("$5|$10|$50|$1,000")]
    [InlineData("5 EUR|100 EUR|2 USD|10 USD")]
    [InlineData("PS4|PS5|Xbox One|Xbox Series X")]
    [InlineData("1.5 GB|10 GB")]
    [InlineData("Action|Puzzle|Racing")]
    [InlineData("1-month|12-month")]
    public void Labels_ReadInTheirLogicalOrder(string expected)
    {
        var labels = expected.Split('|');

        Assert.Equal(labels, labels.Reverse().OrderBy(l => l, LogicalLabelOrder.Instance));
        Assert.Equal(labels, labels.OrderBy(l => l, StringComparer.Ordinal).OrderBy(l => l, LogicalLabelOrder.Instance));
    }
}
