using Journal.Client;
using Journal.Contracts;

namespace Journal.Client.Tests;

public sealed class CustomerOrderPagingTests
{
    [Theory]
    [InlineData(0, 1)]
    [InlineData(1, 1)]
    [InlineData(51, 2)]
    public async Task Retried_page_uses_the_total_from_its_own_snapshot(int total, long expectedPages)
    {
        var firstPage = new Page<int>(Enumerable.Range(1, Math.Min(total, 50)).ToList(), total, 1, 50);
        var requested = new List<int>();
        var (result, pages) = await CustomerOrderPaging.Load(2, n =>
        {
            requested.Add(n);
            return Task.FromResult(n == 2 ? new Page<int>([], 1, n, 50) : firstPage);
        });
        Assert.Equal(new[] { 2, 1 }, requested);
        Assert.Same(firstPage, result);
        Assert.Equal(expectedPages, pages);
    }

    [Fact]
    public async Task Another_shrink_after_the_first_retry_still_returns_a_valid_page()
    {
        var responses = new Queue<Page<int>>([new([], 51, 3, 50), new([], 1, 2, 50), new([7], 1, 1, 50)]);
        var (result, pages) = await CustomerOrderPaging.Load(3, n =>
        {
            var response = responses.Dequeue();
            Assert.Equal(n, response.PageNumber);
            return Task.FromResult(response);
        });
        Assert.Empty(responses);
        Assert.Equal(1, pages);
        Assert.Equal(1, result.PageNumber);
        Assert.Equal(7, Assert.Single(result.Items));
    }
}
