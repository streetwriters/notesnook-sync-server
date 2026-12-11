using System.Text.Json;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Bson;
using MongoDB.Driver;
using Notesnook.API.Controllers;
using Notesnook.API.Models;
using Streetwriters.Common.Enums;
using Streetwriters.Common.Extensions;
using Streetwriters.Data.Repositories;

namespace Notesnook.API.Tests;

public class MonographsControllerTests(TestDatabase db) : IClassFixture<TestDatabase>
{
    private const string Json = "{\"type\":\"tiptap\",\"data\":\"<p>a \\u0022quote\\u0022 and <img src=\\u0022data:image/png;base64,iVBO\\u002Bw==\\u0022></p>\"}";

    private Repository<Monograph> Monographs()
    {
        var scope = db.CreateScope();
        return new Repository<Monograph>(scope.DbContext, db.Collection<Monograph>("monographs"));
    }

    // the null dependencies are only used to publish or to re-sanitize partially sanitized content
    private MonographsController Controller()
    {
        return new MonographsController(Monographs(), null!, null!, null!, NullLogger<MonographsController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext() }
        };
    }

    private async Task<Monograph> PublishAsync(Action<Monograph>? configure = null)
    {
        var monograph = new Monograph
        {
            ItemId = ObjectId.GenerateNewId().ToString(),
            Slug = Guid.NewGuid().ToString("N")[..10],
            Title = "Title",
            UserId = ObjectId.GenerateNewId().ToString(),
            CompressedContent = Json.CompressBrotli(),
            ContentSanitizationLevel = ContentSanitizationLevel.Full,
            DatePublished = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
        };
        configure?.Invoke(monograph);
        await Monographs().Collection.InsertOneAsync(monograph);
        return monograph;
    }

    [Fact]
    public async Task Content_by_slug_is_the_stored_brotli_bytes()
    {
        var monograph = await PublishAsync();
        var controller = Controller();

        var file = Assert.IsType<FileContentResult>(await controller.GetMonographContentBySlugAsync(monograph.Slug!));

        Assert.Equal("application/octet-stream", file.ContentType);
        Assert.Equal(monograph.CompressedContent, file.FileContents);
        Assert.Equal(Json, file.FileContents.DecompressBrotli());
        Assert.Equal("nosniff", controller.Response.Headers.XContentTypeOptions.ToString());
        Assert.Equal("no-store", controller.Response.Headers.CacheControl.ToString());
    }

    [Fact]
    public async Task Content_by_id_is_the_stored_brotli_bytes()
    {
        var monograph = await PublishAsync();

        var file = Assert.IsType<FileContentResult>(await Controller().GetMonographContentAsync(monograph.ItemId!));

        Assert.Equal(Json, file.FileContents.DecompressBrotli());
    }

    [Fact]
    public void Legacy_clients_cant_publish()
    {
        var result = Assert.IsType<BadRequestObjectResult>(Controller().Publish());

        Assert.Contains("update Notesnook", JsonSerializer.Serialize(result.Value));
    }

    [Fact]
    public async Task Content_isnt_served_for_missing_deleted_or_encrypted_monographs()
    {
        var deleted = await PublishAsync(m => m.Deleted = true);
        var encrypted = await PublishAsync(m =>
        {
            m.CompressedContent = null;
            m.EncryptedContent = new EncryptedData { IV = "iv", Cipher = "cipher", Salt = "salt" };
        });

        Assert.IsType<NotFoundObjectResult>(await Controller().GetMonographContentBySlugAsync("missing123"));
        Assert.IsType<NotFoundObjectResult>(await Controller().GetMonographContentBySlugAsync(deleted.Slug!));
        Assert.IsType<NotFoundObjectResult>(await Controller().GetMonographContentBySlugAsync(encrypted.Slug!));
        Assert.IsType<NotFoundObjectResult>(await Controller().GetMonographContentAsync(encrypted.ItemId!));
    }

    [Fact]
    public async Task Metadata_without_content_leaves_the_content_out()
    {
        var monograph = await PublishAsync();

        var bySlug = Assert.IsType<Monograph>(Assert.IsType<OkObjectResult>(await Controller().GetMonographBySlugAsync(monograph.Slug!, content: false)).Value);
        var byId = Assert.IsType<Monograph>(Assert.IsType<OkObjectResult>(await Controller().GetMonographAsync(monograph.ItemId!, content: false)).Value);

        foreach (var result in new[] { bySlug, byId })
        {
            Assert.Equal("Title", result.Title);
            Assert.Null(result.Content);
            Assert.Null(result.CompressedContent);
        }
    }

    [Fact]
    public async Task Metadata_without_content_still_has_the_encrypted_content()
    {
        var monograph = await PublishAsync(m =>
        {
            m.CompressedContent = null;
            m.EncryptedContent = new EncryptedData { IV = "iv", Cipher = "cipher", Salt = "salt" };
        });

        var result = Assert.IsType<Monograph>(Assert.IsType<OkObjectResult>(await Controller().GetMonographBySlugAsync(monograph.Slug!, content: false)).Value);

        Assert.Equal("cipher", result.EncryptedContent!.Cipher);
    }

    [Fact]
    public async Task The_full_monograph_still_has_its_content_decompressed()
    {
        var monograph = await PublishAsync();

        var result = Assert.IsType<Monograph>(Assert.IsType<OkObjectResult>(await Controller().GetMonographBySlugAsync(monograph.Slug!)).Value);

        Assert.Equal(Json, result.Content);
        Assert.DoesNotContain("CompressedContent", JsonSerializer.Serialize(result));
    }
}
