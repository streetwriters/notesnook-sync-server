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
using System.Threading.Tasks;
using AngleSharp.Dom;
using AngleSharp.Html.Parser;
using Ganss.Xss;
using Microsoft.Extensions.Logging;
using Notesnook.API.Models;
using Streetwriters.Common.Interfaces;

namespace Notesnook.API.Helpers
{
    public static class MonographSanitizer
    {
        private static readonly (string Selector, string Attribute)[] urlElements =
        [
            ("a", "href"),
            ("img", "src"),
            ("iframe", "src"),
            ("source", "src"),
            ("video", "src"),
            ("audio", "src"),
        ];

        // a frame of our own apps would run them, and anything their URLs carry, inside the monograph
        private static readonly string[] ownDomains = ["notesnook.com", "streetwriters.co", "monogr.ph"];

        private static readonly HtmlSanitizer full = Create(embeds: false);
        private static readonly HtmlSanitizer partial = Create(embeds: true);

        private static HtmlSanitizer Create(bool embeds)
        {
            var sanitizer = new HtmlSanitizer { AllowDataAttributes = true };
            // images are published inline as data: URLs, and nothing else may use them
            sanitizer.AllowedSchemes.Add("data");
            sanitizer.AllowedAttributes.Add("class");
            // the editor makes no forms, and a monograph could pose one as a sign-in page
            foreach (var tag in new[] { "form", "input", "button", "select", "option", "optgroup", "textarea", "fieldset", "legend" })
                sanitizer.AllowedTags.Remove(tag);
            sanitizer.FilterUrl += (_, e) =>
            {
                if (e.OriginalUrl.TrimStart().StartsWith("data:", StringComparison.OrdinalIgnoreCase)
                    && !(e.Tag.NodeName == "IMG" && e.OriginalUrl.TrimStart().StartsWith("data:image/", StringComparison.OrdinalIgnoreCase)))
                    e.SanitizedUrl = null;
            };
            if (embeds)
            {
                foreach (var tag in new[] { "iframe", "audio", "video", "source" }) sanitizer.AllowedTags.Add(tag);
                foreach (var attribute in new[] { "allowfullscreen", "frameborder", "controls" }) sanitizer.AllowedAttributes.Add(attribute);
                sanitizer.PostProcessNode += (_, e) =>
                {
                    if (e.Node is IElement { NodeName: "IFRAME" } frame && IsOwnDomain(frame.GetAttribute("src")))
                        frame.RemoveAttribute("src");
                };
            }
            return sanitizer;
        }

        private static bool IsOwnDomain(string? url)
        {
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            return ownDomains.Any((d) => uri.Host.Equals(d, StringComparison.OrdinalIgnoreCase) || uri.Host.EndsWith("." + d, StringComparison.OrdinalIgnoreCase));
        }

        public static async Task<string> SanitizeAsync(string html, ContentSanitizationLevel level, IURLAnalyzer analyzer, ILogger logger)
        {
            if (level == ContentSanitizationLevel.Partial)
            {
                var document = new HtmlParser().ParseDocument("<body></body>");
                document.Body!.InnerHtml = partial.Sanitize(html);
                foreach (var (selector, attribute) in urlElements)
                {
                    foreach (var element in document.Body.QuerySelectorAll(selector))
                    {
                        var url = element.GetAttribute(attribute);
                        // inline images are the note's own, not links to check
                        if (string.IsNullOrEmpty(url) || url.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) continue;
                        if (!await analyzer.IsURLSafeAsync(url))
                        {
                            logger.LogInformation("Malicious URL detected in <{Selector} {Attribute}>: {Url}", selector, attribute, url);
                            element.RemoveAttribute(attribute);
                        }
                    }
                }
                return document.Body.InnerHtml;
            }

            var fragment = new HtmlParser().ParseDocument("<body></body>");
            fragment.Body!.InnerHtml = full.Sanitize(html);
            foreach (var element in fragment.Body.QuerySelectorAll("a,iframe,img,object,svg,button,link"))
            {
                foreach (var attr in element.Attributes.ToList())
                    element.RemoveAttribute(attr.Name);
            }
            return fragment.Body.InnerHtml;
        }
    }
}
