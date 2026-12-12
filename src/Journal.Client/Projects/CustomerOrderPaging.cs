using Journal.Contracts;

namespace Journal.Client;

internal static class CustomerOrderPaging
{
    internal static async Task<(Page<T> Result, long Pages)> Load<T>(int page, Func<int, Task<Page<T>>> fetch)
    {
        while (true)
        {
            var result = await fetch(page);
            var pages = 1 + Math.Max(0, result.Total - 1) / result.PageSize;
            if (result.PageNumber <= pages) return (result, pages);
            page = (int)pages;
        }
    }
}
