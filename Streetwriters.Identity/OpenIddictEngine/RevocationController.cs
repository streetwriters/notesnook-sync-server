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

using System.Linq;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using OpenIddict.Abstractions;
using Streetwriters.Common;
using Streetwriters.Identity.Legacy;
using static OpenIddict.Abstractions.OpenIddictConstants;

namespace Streetwriters.Identity.OpenIddictEngine
{
    /// <summary>
    /// Revocation as IdentityServer4 did it: revoking a refresh token also revokes every access token of
    /// the user on the client, while their other refresh tokens keep working.
    /// </summary>
    [ApiController]
    [ApiExplorerSettings(IgnoreApi = true)]
    public class RevocationController(IOpenIddictTokenManager tokens, OpenIddictSessionStore sessions, LegacyGrants legacyGrants) : ControllerBase
    {
        [HttpPost("~/connect/revocation")]
        [IgnoreAntiforgeryToken]
        public async Task<IActionResult> RevokeAsync([FromForm(Name = "client_id")] string? clientId, [FromForm] string? token)
        {
            if (Clients.FindClientById(clientId) == null) return BadRequest(new { error = "invalid_client" });
            if (string.IsNullOrEmpty(token)) return BadRequest(new { error = "invalid_request" });

            if (LegacyGrants.IsLegacyHandle(token))
            {
                if (await legacyGrants.FindAsync(token, LegacyGrants.RefreshTokenType) is { } refreshToken)
                {
                    // the jti of the access token issued with it is the only link IdentityServer4 kept to its session
                    if (refreshToken.Claims.FirstOrDefault((c) => c.Type == Claims.JwtId)?.Value is string jti)
                        await legacyGrants.RemoveByJtiAsync(refreshToken.SubjectId, refreshToken.ClientId, jti);
                    await legacyGrants.RemoveAsync(refreshToken.Key);
                }
                else if (await legacyGrants.FindAsync(token, LegacyGrants.ReferenceTokenType) is { } accessToken)
                {
                    await legacyGrants.RemoveAsync(accessToken.Key);
                }
                return Ok();
            }

            var entry = await tokens.FindByReferenceIdAsync(token);
            if (entry == null) return Ok();

            // only this session's access tokens: revoking every device's broke their in-flight requests on logout
            if (await tokens.HasTypeAsync(entry, TokenTypeIdentifiers.RefreshToken) && await tokens.GetAuthorizationIdAsync(entry) is string authorizationId)
            {
                await foreach (var other in tokens.FindByAuthorizationIdAsync(authorizationId))
                {
                    if (await tokens.HasTypeAsync(other, TokenTypeIdentifiers.AccessToken)) await tokens.TryRevokeAsync(other);
                }
            }
            if (await tokens.GetIdAsync(entry) is string id) await sessions.RevokeTokenAsync(id);
            return Ok();
        }
    }
}
