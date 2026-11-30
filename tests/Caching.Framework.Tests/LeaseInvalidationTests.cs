using Caching.Framework.Abstractions;
using Caching.Framework.Memory;
using Microsoft.Extensions.Caching.Memory;

namespace Caching.Framework.Tests;

public sealed class LeaseInvalidationTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InFlightFillCannotOverwriteInvalidation(bool replace)
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var reader = new MemoryCacheClient(memory);
        var writer = new MemoryCacheClient(memory);
        var started = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = reader.GetOrCreateAsync("product", async _ =>
        {
            started.SetResult(true);
            await resume.Task;
            return "old";
        });
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        await writer.RemoveAsync("product");
        if (replace) await writer.SetAsync("product", "new");
        resume.SetResult(true);
        Assert.Equal("old", await pending);
        Assert.Equal(replace ? "new" : null, (await reader.GetAsync<string>("product"))?.Value);
    }

    [Fact]
    public async Task InvalidatingOneRegionDoesNotRevokeAnother()
    {
        using var memory = new MemoryCache(new MemoryCacheOptions());
        var client = new MemoryCacheClient(memory);
        var resume = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pending = client.GetOrCreateAsync("product", async _ =>
        {
            await resume.Task;
            return "value";
        }, new CacheEntryOptions { Region = "a" });
        await client.RemoveAsync("product", "b");
        resume.SetResult(true);
        await pending;
        Assert.Equal("value", (await client.GetAsync<string>("product", "a"))?.Value);
    }
}
