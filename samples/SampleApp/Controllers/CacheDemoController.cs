using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Hybrid;
using Microsoft.Extensions.Caching.Memory;
using SampleApp.Services;

namespace SampleApp.Controllers;

// First call to a product misses both caches, the next one hits, so the request's Cache tab shows both.
[ApiController]
[Route("api/[controller]")]
public class CacheDemoController : ControllerBase
{
    private readonly IMemoryCache _memory;
    private readonly HybridCache _hybrid;
    private readonly IProductService _products;

    public CacheDemoController(IMemoryCache memory, HybridCache hybrid, IProductService products)
    {
        _memory = memory;
        _hybrid = hybrid;
        _products = products;
    }

    [HttpGet("products/{id}")]
    public async Task<IActionResult> Product(int id, CancellationToken ct)
    {
        var name = _memory.GetOrCreate($"product-name:{id}", e =>
        {
            e.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(5);
            return $"product {id}";
        });

        var product = await _hybrid.GetOrCreateAsync($"product:{id}", async c => await _products.GetByIdAsync(id), cancellationToken: ct);
        return product is null ? NotFound() : Ok(new { name, product });
    }

    [HttpDelete("products/{id}")]
    public async Task<IActionResult> Evict(int id)
    {
        _memory.Remove($"product-name:{id}");
        await _hybrid.RemoveAsync($"product:{id}");
        return NoContent();
    }
}
