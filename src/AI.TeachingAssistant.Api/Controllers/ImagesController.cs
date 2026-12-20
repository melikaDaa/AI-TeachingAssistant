using AI.TeachingAssistant.Application.Common;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace AI.TeachingAssistant.Api.Controllers;

/// <summary>Serves locally stored generated images by file name (see <see cref="IImageStore"/>).</summary>
[ApiController]
[Route("api/images")]
[EnableRateLimiting("general")]
public class ImagesController : ControllerBase
{
    private readonly IImageStore _store;

    public ImagesController(IImageStore store) => _store = store;

    [HttpGet("{fileName}")]
    [Microsoft.AspNetCore.Authorization.AllowAnonymous]
    public async Task<IActionResult> Get(string fileName, CancellationToken ct)
    {
        var image = await _store.GetAsync(fileName, ct);
        if (image is null) return NotFound();

        // Images are served anonymously, so keep responses out of shared/browser caches even
        // though stored bytes are immutable for a given random file name.
        Response.Headers.CacheControl = "private, no-store";
        return File(image.Data, image.ContentType);
    }
}
