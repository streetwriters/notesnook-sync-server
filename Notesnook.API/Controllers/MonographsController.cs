/*
This file is part of the Notesnook Sync Server project (https://notesnook.com/)

Copyright (C) 2023 Streetwriters (Private) Limited

This program is free software: you can redistribute it and/or modify
it under the terms of the Affero GNU General Public License as published by
the Free Software Foundation, either version 3 of the License, or
(at your option) any later version.

This program is distributed in the hope that it will be useful,
but WITHOUT ANY WARRANTY; without even the implied warranty of
MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
Affero GNU General Public License for more details.

You should have received a copy of the Affero GNU General Public License
along with this program.  If not, see <http://www.gnu.org/licenses/>.
*/

using System;
using System.Linq;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Tasks;
using AngleSharp;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using MongoDB.Bson;
using MongoDB.Driver;
using NanoidDotNet;
using Notesnook.API.Extensions;
using Notesnook.API.Models;
using Notesnook.API.Services;
using Streetwriters.Common;
using Streetwriters.Common.Accessors;
using Streetwriters.Common.Enums;
using Streetwriters.Common.Exceptions;
using Streetwriters.Common.Helpers;
using Streetwriters.Common.Interfaces;
using Streetwriters.Common.Messages;
using Streetwriters.Data.Repositories;

namespace Notesnook.API.Controllers
{
    [ApiController]
    [Route("monographs")]
    [Authorize("Sync")]
    public class MonographsController(Repository<Monograph> monographs, IURLAnalyzer analyzer, SyncDeviceService syncDeviceService, WampServiceAccessor serviceAccessor, ILogger<MonographsController> logger) : ControllerBase
    {
        const string SVG_PIXEL = "<svg xmlns='http://www.w3.org/2000/svg' width='1' height='1'><circle r='9'/></svg>";
        private const int MAX_DOC_SIZE = 15 * 1024 * 1024;

        private static FilterDefinition<Monograph> CreateMonographFilter(string userId, Monograph monograph)
        {
            var userIdFilter = Builders<Monograph>.Filter.Eq("UserId", userId);
            monograph.ItemId ??= monograph.Id;
            return ObjectId.TryParse(monograph.ItemId, out ObjectId id)
            ? Builders<Monograph>.Filter
                .And(userIdFilter,
                    Builders<Monograph>.Filter.Or(
                        Builders<Monograph>.Filter.Eq("_id", id), Builders<Monograph>.Filter.Eq("ItemId", monograph.ItemId)
                    )
                )
            : Builders<Monograph>.Filter
                .And(userIdFilter,
                    Builders<Monograph>.Filter.Eq("ItemId", monograph.ItemId)
                );
        }

        private static FilterDefinition<Monograph> CreateMonographFilter(string itemId)
        {
            return ObjectId.TryParse(itemId, out ObjectId id)
            ? Builders<Monograph>.Filter.Or(
                Builders<Monograph>.Filter.Eq("_id", id),
                Builders<Monograph>.Filter.Eq("ItemId", itemId))
            : Builders<Monograph>.Filter.Eq("ItemId", itemId);
        }

        private async Task<Monograph> FindMonographAsync(string userId, Monograph monograph)
        {
            var result = await monographs.Collection.FindAsync(CreateMonographFilter(userId, monograph), new FindOptions<Monograph>
            {
                Limit = 1
            });
            return await result.FirstOrDefaultAsync();
        }

        private Task<Monograph> FindOwnMonographAsync(string userId, string itemId)
        {
            return FindMonographAsync(userId, new Monograph { ItemId = itemId });
        }

        private static FindOptions<Monograph> FindOne(bool withContent, SortDefinition<Monograph>? sort = null)
        {
            var options = new FindOptions<Monograph> { Sort = sort, Limit = 1 };
            if (!withContent) options.Projection = Builders<Monograph>.Projection.Exclude(m => m.CompressedContent);
            return options;
        }

        private async Task<Monograph> FindMonographAsync(string itemId, bool withContent = true)
        {
            // ItemIds aren't unique across users: a live copy, then the first published, so a later copy can't take over a link
            var oldestFirst = FindOne(withContent, Builders<Monograph>.Sort.Ascending("_id"));
            var live = Builders<Monograph>.Filter.And(CreateMonographFilter(itemId), Builders<Monograph>.Filter.Ne(m => m.Deleted, true));
            var result = await (await monographs.Collection.FindAsync(live, oldestFirst)).FirstOrDefaultAsync();
            return result ?? await (await monographs.Collection.FindAsync(CreateMonographFilter(itemId), oldestFirst)).FirstOrDefaultAsync();
        }

        private async Task<Monograph> FindMonographBySlugAsync(string slug, bool withContent = true)
        {
            var result = await monographs.Collection.FindAsync(Builders<Monograph>.Filter.Eq("Slug", slug), FindOne(withContent));
            return await result.FirstOrDefaultAsync();
        }

        private async Task<string> GenerateUniqueSlugAsync(int length = 10, int maxAttempts = 5)
        {
            for (var i = 0; i < maxAttempts; i++)
            {
                var slug = Nanoid.Generate(size: length);
                var exists = await monographs.Collection.Find(Builders<Monograph>.Filter.Eq("Slug", slug))
                .Limit(1)
                .AnyAsync();
                if (!exists) return slug;
            }
            throw new Exception("Failed to generate unique slug");
        }

        [HttpPost]
        public async Task<IActionResult> PublishAsync([FromQuery] string? deviceId, [FromBody] Monograph monograph)
        {
            var userId = this.User.GetUserId();
            var jti = this.User.FindFirstValue("jti");

            var existingMonograph = await FindMonographAsync(userId, monograph);
            if (existingMonograph != null && !existingMonograph.Deleted) return await UpdateAsync(deviceId, monograph);

            monograph = await CreateMonographAsync(monograph, userId);
            if (existingMonograph != null)
            {
                monograph.Id = existingMonograph.Id;
            }

            await monographs.Collection.ReplaceOneAsync(
                CreateMonographFilter(userId, monograph),
                monograph,
                new ReplaceOptions { IsUpsert = true }
            );

            await MarkMonographForSyncAsync(userId, monograph.ItemId ?? monograph.Id, deviceId, jti);

            return Ok(new
            {
                id = monograph.ItemId,
                datePublished = monograph.DatePublished,
            });
        }

        [HttpPost("v2")]
        public async Task<IActionResult> PublishV2Async([FromQuery] string? deviceId, [FromBody] Monograph monograph)
        {
            var userId = this.User.GetUserId();
            var jti = this.User.FindFirstValue("jti");

            var existingMonograph = await FindMonographAsync(userId, monograph);
            if (existingMonograph != null && !existingMonograph.Deleted) return await UpdateAsync(deviceId, monograph);

            monograph = await CreateMonographAsync(monograph, userId);
            monograph.Slug = await GenerateUniqueSlugAsync();

            if (existingMonograph != null)
            {
                monograph.Id = existingMonograph.Id;
            }

            await monographs.Collection.ReplaceOneAsync(
                CreateMonographFilter(userId, monograph),
                monograph,
                new ReplaceOptions { IsUpsert = true }
            );

            await MarkMonographForSyncAsync(userId, monograph.ItemId ?? monograph.Id, deviceId, jti);

            return Ok(new
            {
                id = monograph.ItemId,
                datePublished = monograph.DatePublished,
                publishUrl = Helpers.UrlHelper.ConstructPublishUrl(monograph)
            });
        }

        [HttpPatch]
        public async Task<IActionResult> UpdateAsync([FromQuery] string? deviceId, [FromBody] Monograph monograph)
        {
            var userId = this.User.GetUserId();
            var jti = this.User.FindFirstValue("jti");

            var existingMonograph = await FindMonographAsync(userId, monograph);
            if (existingMonograph == null || existingMonograph.Deleted)
            {
                return NotFound();
            }

            if (monograph.EncryptedContent?.Cipher.Length > MAX_DOC_SIZE || monograph.CompressedContent?.Length > MAX_DOC_SIZE)
                return base.BadRequest("Monograph is too big. Max allowed size is 15mb.");

            var sanitizationLevel = ContentSanitizationLevel.Unknown;
            if (monograph.EncryptedContent == null)
            {
                sanitizationLevel = User.IsUserSubscribed() ? ContentSanitizationLevel.Partial : ContentSanitizationLevel.Full;
                monograph.CompressedContent = (await SanitizeContentAsync(monograph.Content, sanitizationLevel)).CompressBrotli();
            }
            else
                monograph.Content = null;

            monograph.DatePublished = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var result = await monographs.Collection.UpdateOneAsync(
                CreateMonographFilter(userId, monograph),
                Builders<Monograph>.Update
                .Set(m => m.DatePublished, monograph.DatePublished)
                .Set(m => m.CompressedContent, monograph.CompressedContent)
                .Set(m => m.EncryptedContent, monograph.EncryptedContent)
                .Set(m => m.SelfDestruct, monograph.SelfDestruct)
                .Set(m => m.Title, monograph.Title)
                .Set(m => m.Password, monograph.Password)
                .Set(m => m.ContentSanitizationLevel, sanitizationLevel)
            );
            if (!result.IsAcknowledged) return BadRequest();

            await MarkMonographForSyncAsync(userId, monograph.ItemId ?? monograph.Id, deviceId, jti);

            return Ok(new
            {
                id = monograph.ItemId,
                datePublished = monograph.DatePublished,
                publishUrl = Helpers.UrlHelper.ConstructPublishUrl(existingMonograph)
            });
        }

        [HttpGet]
        public async Task<IActionResult> GetUserMonographsAsync()
        {
            var userId = this.User.GetUserId();

            var userMonographs = (await monographs.Collection.FindAsync(
                    Builders<Monograph>.Filter.And(
                        Builders<Monograph>.Filter.Eq("UserId", userId),
                        Builders<Monograph>.Filter.Ne("Deleted", true)
                    )
               , new FindOptions<Monograph, ObjectWithId>
               {
                   Projection = Builders<Monograph>.Projection.Include("_id").Include("ItemId"),
               })).ToEnumerable();
            return Ok(userMonographs.Select((m) => m.ItemId ?? m.Id));
        }

        [HttpGet("{id}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetMonographAsync([FromRoute] string id, [FromQuery] bool content = true)
        {
            var monograph = await FindMonographAsync(id, content);
            if (monograph == null || monograph.Deleted)
            {
                return NotFound(new
                {
                    error = "invalid_id",
                    error_description = $"No such monograph found."
                });
            }

            return Ok(await ProcessMonographAsync(monograph, content));
        }

        [HttpGet("{id}/content")]
        [AllowAnonymous]
        public async Task<IActionResult> GetMonographContentAsync([FromRoute] string id)
        {
            return await CompressedContentAsync(await FindMonographAsync(id));
        }

        [HttpGet("{id}/view")]
        [AllowAnonymous]
        public async Task<IActionResult> TrackView([FromRoute] string id)
        {
            var monograph = await FindMonographAsync(id);
            if (monograph == null || monograph.Deleted)
                return Content(SVG_PIXEL, "image/svg+xml");

            var cookieName = $"viewed_{id}";
            await TrackViewAsync(monograph, cookieName, $"/monographs/{id}");

            return Content(SVG_PIXEL, "image/svg+xml");
        }

        [HttpGet("v2/{slug}/view")]
        [AllowAnonymous]
        public async Task<IActionResult> TrackViewV2([FromRoute] string slug)
        {
            var monograph = await FindMonographBySlugAsync(slug);
            if (monograph == null || monograph.Deleted)
                return Content(SVG_PIXEL, "image/svg+xml");

            var cookieName = $"viewed_{slug}";
            await TrackViewAsync(monograph, cookieName, $"/monographs/v2/{slug}");
            return Content(SVG_PIXEL, "image/svg+xml");
        }

        [HttpGet("v2/{slug}")]
        [AllowAnonymous]
        public async Task<IActionResult> GetMonographBySlugAsync([FromRoute] string slug, [FromQuery] bool content = true)
        {
            var monograph = await FindMonographBySlugAsync(slug, content);
            if (monograph == null || monograph.Deleted)
            {
                return NotFound(new
                {
                    error = "invalid_id",
                    error_description = $"No such monograph found."
                });
            }

            return Ok(await ProcessMonographAsync(monograph, content));
        }

        [HttpGet("v2/{slug}/content")]
        [AllowAnonymous]
        public async Task<IActionResult> GetMonographContentBySlugAsync([FromRoute] string slug)
        {
            return await CompressedContentAsync(await FindMonographBySlugAsync(slug));
        }

        // sent compressed so clients can stream it, without a second layer of JSON escaping
        private async Task<IActionResult> CompressedContentAsync(Monograph? monograph)
        {
            if (monograph == null || monograph.Deleted || monograph.EncryptedContent != null || monograph.CompressedContent == null)
            {
                return NotFound(new
                {
                    error = "invalid_id",
                    error_description = $"No such monograph found."
                });
            }

            await EnsureSanitizedAsync(monograph);
            Response.Headers.XContentTypeOptions = "nosniff";
            Response.Headers.CacheControl = "no-store";
            return File(monograph.CompressedContent!, "application/octet-stream");
        }

        [HttpGet("{id}/analytics")]
        [Obsolete("This endpoint is deprecated and will be removed in future versions. Use GET /monographs/{id}/metadata instead.")]
        public async Task<IActionResult> GetMonographAnalyticsAsync([FromRoute] string id)
        {
            if (!FeatureAuthorizationHelper.IsFeatureAllowed(Features.MONOGRAPH_ANALYTICS, Clients.Notesnook.Id, User))
                return BadRequest(new { error = "Monograph analytics are only available on the Pro & Believer plans." });

            var userId = this.User.GetUserId();
            var monograph = await FindOwnMonographAsync(userId, id);
            if (monograph == null || monograph.Deleted)
            {
                return NotFound();
            }

            return Ok(new { totalViews = monograph.ViewCount });
        }

        [HttpDelete("{id}")]
        public async Task<IActionResult> DeleteAsync([FromQuery] string? deviceId, [FromRoute] string id)
        {
            var userId = this.User.GetUserId();

            var monograph = await FindOwnMonographAsync(userId, id);
            if (monograph == null || monograph.Deleted)
                return Ok();

            var jti = this.User.FindFirstValue("jti");

            await monographs.Collection.ReplaceOneAsync(
                CreateMonographFilter(userId, monograph),
                new Monograph
                {
                    ItemId = id,
                    Id = monograph.Id,
                    Deleted = true,
                    UserId = monograph.UserId,
                    ViewCount = 0
                }
            );

            await MarkMonographForSyncAsync(userId, id, deviceId, jti);

            return Ok();
        }

        [HttpGet("{id}/metadata")]
        public async Task<IActionResult> GetMetadataAsync([FromRoute] string id)
        {
            var userId = this.User.GetUserId();
            var monograph = await FindOwnMonographAsync(userId, id);
            if (monograph == null || monograph.Deleted)
            {
                return NotFound();
            }

            var isPro = FeatureAuthorizationHelper.IsFeatureAllowed(Features.MONOGRAPH_ANALYTICS, Clients.Notesnook.Id, User);
            var totalViews = isPro ? monograph.ViewCount : 0;

            return Ok(new
            {
                publishUrl = Helpers.UrlHelper.ConstructPublishUrl(monograph),
                analytics = new
                {
                    totalViews
                }
            });
        }

        private async Task MarkMonographForSyncAsync(string userId, string monographId, string? deviceId, string? jti)
        {
            if (deviceId == null) return;

            await syncDeviceService.AddIdsToOtherDevicesAsync(userId, deviceId, [new(monographId, "monograph")]);
        }

        private async Task MarkMonographForSyncAsync(string userId, string monographId)
        {
            await syncDeviceService.AddIdsToAllDevicesAsync(userId, [new(monographId, "monograph")]);
        }

        // (selector, url-bearing attribute) pairs to inspect
        private static readonly (string Selector, string Attribute)[] urlElements =
        [
            ("a", "href"),
            ("img", "src"),
            ("iframe", "src"),
            ("embed", "src"),
            ("object", "data"),
            ("source", "src"),
            ("video", "src"),
            ("audio", "src"),
        ];

        private async Task<Monograph> CreateMonographAsync(Monograph monograph, string userId)
        {
            if (monograph.EncryptedContent == null)
            {
                var sanitizationLevel = User.IsUserSubscribed() ? ContentSanitizationLevel.Partial : ContentSanitizationLevel.Full;
                monograph.CompressedContent = (await SanitizeContentAsync(monograph.Content, sanitizationLevel)).CompressBrotli();
                monograph.ContentSanitizationLevel = sanitizationLevel;
            }

            monograph.UserId = userId;
            monograph.DatePublished = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();

            if (monograph.EncryptedContent?.Cipher.Length > MAX_DOC_SIZE || monograph.CompressedContent?.Length > MAX_DOC_SIZE)
                throw new ClientException("Monograph is too big. Max allowed size is 15mb.");

            monograph.Deleted = false;
            monograph.ViewCount = 0;

            return monograph;
        }

        private async Task TrackViewAsync(Monograph monograph, string cookieName, string cookiePath)
        {
            var hasVisitedBefore = Request.Cookies.ContainsKey(cookieName);

            if (monograph.SelfDestruct)
            {
                await monographs.Collection.ReplaceOneAsync(
                    CreateMonographFilter(monograph.UserId!, monograph),
                    new Monograph
                    {
                        ItemId = monograph.ItemId,
                        Id = monograph.Id,
                        Deleted = true,
                        UserId = monograph.UserId,
                        ViewCount = 0
                    }
                );
                await MarkMonographForSyncAsync(monograph.UserId!, monograph.ItemId ?? monograph.Id);
            }
            else if (!hasVisitedBefore)
            {
                await monographs.Collection.UpdateOneAsync(
                    CreateMonographFilter(monograph.UserId!, monograph),
                    Builders<Monograph>.Update.Inc(m => m.ViewCount, 1)
                );

                var cookieOptions = new CookieOptions
                {
                    Path = cookiePath,
                    HttpOnly = true,
                    Secure = Request.IsHttps,
                    Expires = DateTimeOffset.UtcNow.AddMonths(1)
                };
                Response.Cookies.Append(cookieName, "1", cookieOptions);
            }
        }

        private async Task<Monograph> ProcessMonographAsync(Monograph monograph, bool withContent = true)
        {
            if (withContent && monograph.EncryptedContent == null)
            {
                await EnsureSanitizedAsync(monograph);
                monograph.Content = monograph.CompressedContent?.DecompressBrotli();
            }

            monograph.ItemId ??= monograph.Id;
            return monograph;
        }

        private async Task EnsureSanitizedAsync(Monograph monograph)
        {
            var isContentUnsanitized = monograph.ContentSanitizationLevel == ContentSanitizationLevel.Partial || monograph.ContentSanitizationLevel == ContentSanitizationLevel.Unknown;
            if (!Constants.IS_SELF_HOSTED && isContentUnsanitized && serviceAccessor.UserSubscriptionService != null && !await serviceAccessor.UserSubscriptionService.IsUserSubscribedAsync(Clients.Notesnook.Id, monograph.UserId!))
            {
                var cleaned = await SanitizeContentAsync(monograph.CompressedContent?.DecompressBrotli(), ContentSanitizationLevel.Full);
                monograph.CompressedContent = cleaned.CompressBrotli();
                await monographs.Collection.UpdateOneAsync(
                    CreateMonographFilter(monograph.UserId!, monograph),
                    Builders<Monograph>.Update
                        .Set(m => m.CompressedContent, monograph.CompressedContent)
                        .Set(m => m.ContentSanitizationLevel, ContentSanitizationLevel.Full)
                );
            }
        }

        private async Task<string> SanitizeContentAsync(string? content, ContentSanitizationLevel level)
        {
            if (string.IsNullOrEmpty(content)) return string.Empty;
            if (Constants.IS_SELF_HOSTED) return content;
            var json = JsonSerializer.Deserialize<MonographContent>(content) ?? throw new ClientException("Invalid monograph content.");
            var html = json.Data;

            if (level == ContentSanitizationLevel.Partial)
            {
                var config = Configuration.Default.WithDefaultLoader();
                var context = BrowsingContext.New(config);
                var document = await context.OpenAsync(r => r.Content(html));

                foreach (var (selector, attribute) in urlElements)
                {
                    foreach (var element in document.QuerySelectorAll(selector))
                    {
                        var url = element.GetAttribute(attribute);
                        if (string.IsNullOrEmpty(url)) continue;
                        if (!await analyzer.IsURLSafeAsync(url))
                        {
                            logger.LogInformation("Malicious URL detected in <{Selector} {Attribute}>: {Url}", selector, attribute, url);
                            element.RemoveAttribute(attribute);
                        }
                    }
                }

                html = document.ToHtml();
            }
            else if (level == ContentSanitizationLevel.Full)
            {
                var config = Configuration.Default.WithDefaultLoader();
                var context = BrowsingContext.New(config);
                var document = await context.OpenAsync(r => r.Content(html));
                foreach (var element in document.QuerySelectorAll("a,iframe,img,object,svg,button,link"))
                {
                    foreach (var attr in element.Attributes.ToList())
                        element.RemoveAttribute(attr.Name);
                }
                html = document.ToHtml();
            }

            return JsonSerializer.Serialize<MonographContent>(new MonographContent
            {
                Type = json.Type,
                Data = html
            });
        }
    }
}