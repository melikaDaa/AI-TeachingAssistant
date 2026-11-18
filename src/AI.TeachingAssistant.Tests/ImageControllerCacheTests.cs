using System.Security.Claims;
using AI.TeachingAssistant.Api.Controllers;
using AI.TeachingAssistant.Application.Common;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Xunit;

namespace AI.TeachingAssistant.Tests;

public sealed class ImageControllerCacheTests
{
    [Fact]
    public async Task Private_image_response_is_not_shared_cacheable()
    {
        var controller = new ImagesController(new FixedStore())
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("teacher_id", "1")], "test")),
                },
            },
        };

        var result = await controller.Get("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa.png", CancellationToken.None);
        Assert.IsType<FileContentResult>(result);
        Assert.Equal("private, no-store", controller.Response.Headers.CacheControl);
    }

    private sealed class FixedStore : IImageStore
    {
        public Task<string> SaveAsync(byte[] data, string contentType, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<StoredImage?> GetAsync(string fileName, CancellationToken cancellationToken = default) => Task.FromResult<StoredImage?>(new StoredImage([137, 80, 78, 71, 13, 10, 26, 10], "image/png"));
    }
}
