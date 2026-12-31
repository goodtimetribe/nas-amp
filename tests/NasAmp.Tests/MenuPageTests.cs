using NasAmp.UI;
using Xunit;

namespace NasAmp.Tests;

public sealed class MenuPageTests
{
    [Fact]
    public void CreateReturnsSelectedItemsPage()
    {
        var page = MenuPage.Create(itemCount: 23, selectedIndex: 17, pageSize: 10);

        Assert.Equal(10, page.Start);
        Assert.Equal(20, page.End);
        Assert.Equal(2, page.Number);
        Assert.Equal(3, page.Count);
    }

    [Fact]
    public void CreateHandlesAPartialFinalPage()
    {
        var page = MenuPage.Create(itemCount: 23, selectedIndex: 22, pageSize: 10);

        Assert.Equal(20, page.Start);
        Assert.Equal(23, page.End);
        Assert.Equal(3, page.Number);
        Assert.Equal(3, page.Count);
    }

    [Theory]
    [InlineData(8, 3)]
    [InlineData(18, 8)]
    [InlineData(40, 15)]
    public void RecommendSizeKeepsControlsVisible(int terminalHeight, int expected)
    {
        Assert.Equal(expected, MenuPage.RecommendSize(terminalHeight));
    }
}
