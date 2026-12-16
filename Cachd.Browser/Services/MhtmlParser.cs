using System.IO;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;

namespace Cachd.Browser.Services;

public static class MhtmlParser
{
    private sealed record CssArchiveResource(
        string ContentLocation,
        string ContentId,
        string Content);

    public static bool IsHtmlDocument(string content)
    {
        var htmlStart = content.IndexOf("<html", StringComparison.OrdinalIgnoreCase);
        if (htmlStart < 0)
            return false;

        var mimeHeaderStart = content.IndexOf("MIME-Version:", StringComparison.OrdinalIgnoreCase);
        var multipartHeader = content.IndexOf("multipart/related", StringComparison.OrdinalIgnoreCase);
        return !(mimeHeaderStart >= 0
            && mimeHeaderStart < htmlStart
            && multipartHeader >= 0
            && multipartHeader < htmlStart);
    }

    public static bool IsChromiumErrorDocument(string html)
    {
        if (Regex.IsMatch(
                html,
                @"<html\b[^>]*\bclass\s*=\s*['""][^'""]*\boffline\b",
                RegexOptions.IgnoreCase | RegexOptions.Singleline))
            return true;

        return html.Contains("chrome-error://chromewebdata/", StringComparison.OrdinalIgnoreCase)
            || html.Contains("ERR_INTERNET_DISCONNECTED", StringComparison.OrdinalIgnoreCase)
            || (html.Contains("Press space to play", StringComparison.OrdinalIgnoreCase)
                && html.Contains("No internet", StringComparison.OrdinalIgnoreCase));
    }

    public static bool IsChromiumErrorArchive(string mhtmlPath)
    {
        var html = ExtractHtmlWithResources(mhtmlPath);
        return IsHtmlDocument(html) && IsChromiumErrorDocument(html);
    }

    public static string ExtractHtmlWithResources(string mhtmlPath)
    {
        try
        {
            var content = File.ReadAllText(mhtmlPath, Encoding.UTF8);
            
            var boundaryMatch = Regex.Match(content, @"boundary=""?([^""\r\n]+)""?", RegexOptions.IgnoreCase);
            if (!boundaryMatch.Success)
            {
                System.Diagnostics.Debug.WriteLine("[Cachd MHTML] No boundary found");
                return content;
            }

            var boundary = boundaryMatch.Groups[1].Value;
            var parts = content.Split($"--{boundary}");

            var snapshotLocationMatch = Regex.Match(
                content,
                @"(?im)^Snapshot-Content-Location:\s*(?<url>[^\r\n]+)");
            var snapshotUrl = snapshotLocationMatch.Success
                ? snapshotLocationMatch.Groups["url"].Value.Trim()
                : null;
            var snapshotStartMatch = Regex.Match(
                content,
                @"(?im)^\s*start\s*=\s*<(?<id>[^>]+)>");
            var snapshotContentId = snapshotStartMatch.Success
                ? snapshotStartMatch.Groups["id"].Value.Trim()
                : null;

            string? htmlContent = null;
            var selectedMainDocument = false;
            var resources = new Dictionary<string, string>();
            var stylesheets = new List<CssArchiveResource>();
            var htmlResources = new List<(string ContentLocation, string ContentId, string Content)>();

            foreach (var part in parts)
            {
                if (string.IsNullOrWhiteSpace(part)) continue;

                var headerEnd = part.IndexOf("\r\n\r\n");
                if (headerEnd == -1) headerEnd = part.IndexOf("\n\n");
                if (headerEnd == -1) continue;

                var headers = part.Substring(0, headerEnd);
                var body = part.Substring(headerEnd + (part.IndexOf("\r\n\r\n") != -1 ? 4 : 2));

                var contentTypeMatch = Regex.Match(headers, @"(?im)^Content-Type:\s*([^\r\n]+)");
                var contentLocationMatch = Regex.Match(headers, @"(?im)^Content-Location:\s*([^\r\n]+)");
                var contentIdMatch = Regex.Match(headers, @"(?im)^Content-ID:\s*<([^>]+)>");
                var contentTransferEncodingMatch = Regex.Match(headers, @"(?im)^Content-Transfer-Encoding:\s*([^\r\n]+)");

                var contentType = contentTypeMatch.Success ? contentTypeMatch.Groups[1].Value.Trim() : "";
                var textEncoding = GetTextEncoding(headers);
                var contentLocation = contentLocationMatch.Success ? contentLocationMatch.Groups[1].Value.Trim() : "";
                var contentId = contentIdMatch.Success ? contentIdMatch.Groups[1].Value.Trim() : "";
                var encoding = contentTransferEncodingMatch.Success ? contentTransferEncodingMatch.Groups[1].Value.Trim() : "";

                byte[] resourceBytes;
                if (encoding.Equals("base64", StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        resourceBytes = Convert.FromBase64String(body.Trim());
                        body = textEncoding.GetString(resourceBytes);
                    }
                    catch
                    {
                        resourceBytes = Encoding.UTF8.GetBytes(body);
                    }
                }
                else if (encoding.Equals("quoted-printable", StringComparison.OrdinalIgnoreCase))
                {
                    resourceBytes = DecodeQuotedPrintableBytes(body);
                    body = textEncoding.GetString(resourceBytes);
                }
                else
                {
                    resourceBytes = Encoding.UTF8.GetBytes(body);
                    body = textEncoding.GetString(resourceBytes);
                }

                if (contentType.Contains("text/html", StringComparison.OrdinalIgnoreCase))
                {
                    var matchesSnapshotLocation = !string.IsNullOrEmpty(snapshotUrl)
                        && Uri.TryCreate(snapshotUrl, UriKind.Absolute, out var snapshotUri)
                        && Uri.TryCreate(contentLocation, UriKind.Absolute, out var partUri)
                        && Uri.Compare(snapshotUri, partUri, UriComponents.HttpRequestUrl,
                            UriFormat.SafeUnescaped, StringComparison.OrdinalIgnoreCase) == 0;
                    var matchesSnapshotContentId = !string.IsNullOrEmpty(snapshotContentId)
                        && string.Equals(contentId, snapshotContentId, StringComparison.OrdinalIgnoreCase);

                    if (matchesSnapshotLocation || matchesSnapshotContentId)
                    {
                        htmlContent = body;
                        selectedMainDocument = true;
                    }
                    else
                    {
                        if (!selectedMainDocument && htmlContent is null)
                            htmlContent = body;

                        if (!string.IsNullOrEmpty(contentLocation) || !string.IsNullOrEmpty(contentId))
                            htmlResources.Add((contentLocation, contentId, body));
                    }

                    System.Diagnostics.Debug.WriteLine(
                        $"[Cachd MHTML] HTML part: {contentLocation} | Main document: {matchesSnapshotLocation || matchesSnapshotContentId} | Length: {body.Length}");
                }
                else if (!string.IsNullOrEmpty(contentLocation) || !string.IsNullOrEmpty(contentId))
                {
                    var mimeType = GetMimeTypeFromContentType(contentType);
                    var dataUri = $"data:{mimeType};base64,{Convert.ToBase64String(resourceBytes)}";

                    if (mimeType.Equals("text/css", StringComparison.OrdinalIgnoreCase))
                        stylesheets.Add(new CssArchiveResource(contentLocation, contentId, body));
                    
                    System.Diagnostics.Debug.WriteLine($"[Cachd MHTML] Resource: {contentLocation ?? contentId} | Type: {mimeType} | Size: {(resourceBytes?.Length ?? body.Length)} bytes");
                    
                    if (!string.IsNullOrEmpty(contentLocation))
                    {
                        resources[contentLocation] = dataUri;
                        System.Diagnostics.Debug.WriteLine($"[Cachd MHTML] Stored resource by location: {contentLocation} ({mimeType})");
                        
                        if (contentLocation.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
                        {
                            var cidShort = contentLocation.Split('@')[0];
                            resources[cidShort] = dataUri;
                            System.Diagnostics.Debug.WriteLine($"[Cachd MHTML] Also stored short CID: {cidShort}");
                        }
                    }
                    if (!string.IsNullOrEmpty(contentId))
                    {
                        var cidFull = $"cid:{contentId}";
                        var cidShort = $"cid:{contentId.Split('@')[0]}";
                        resources[cidFull] = dataUri;
                        resources[cidShort] = dataUri;
                        System.Diagnostics.Debug.WriteLine($"[Cachd MHTML] Stored resource by CID: {cidFull} and {cidShort} ({mimeType})");
                    }
                }
            }

            if (htmlContent == null)
            {
                System.Diagnostics.Debug.WriteLine("[Cachd MHTML] No HTML content found");
                return content;
            }

            htmlContent = Regex.Replace(htmlContent, "=\r?\n", "");
            System.Diagnostics.Debug.WriteLine("[Cachd MHTML] Removed soft line breaks from HTML");

            foreach (var stylesheet in stylesheets)
            {
                var css = Regex.Replace(stylesheet.Content, "=\r?\n", "");
                css = InlineCssResources(css, stylesheet.ContentLocation, resources);
                css = Regex.Replace(css, @"^\s*@charset\s+(['""]).*?\1\s*;", "", RegexOptions.IgnoreCase);
                var cssDataUri = $"data:text/css;charset=utf-8;base64,{Convert.ToBase64String(Encoding.UTF8.GetBytes(css))}";

                foreach (var resourceKey in GetResourceKeys(stylesheet.ContentLocation, stylesheet.ContentId))
                    resources[resourceKey] = cssDataUri;
            }

            foreach (var htmlResource in htmlResources)
            {
                var childHtml = InlineHtmlResources(
                    htmlResource.Content,
                    htmlResource.ContentLocation ?? snapshotUrl,
                    resources);
                var dataUri = $"data:text/html;charset=utf-8;base64,{Convert.ToBase64String(Encoding.UTF8.GetBytes(childHtml))}";
                foreach (var key in GetResourceKeys(htmlResource.ContentLocation ?? string.Empty, htmlResource.ContentId))
                    resources[key] = dataUri;
            }

            System.Diagnostics.Debug.WriteLine($"[Cachd MHTML] HTML content length: {htmlContent.Length}");
            System.Diagnostics.Debug.WriteLine($"[Cachd MHTML] Resources count: {resources.Count}");

            var cidMatches = Regex.Matches(htmlContent, @"cid:[^""'\)]+");
            System.Diagnostics.Debug.WriteLine($"[Cachd MHTML] Found {cidMatches.Count} CID references in HTML");
            foreach (Match match in cidMatches)
            {
                System.Diagnostics.Debug.WriteLine($"[Cachd MHTML] HTML CID reference: {match.Value}");
            }

            htmlContent = InlineHtmlResources(htmlContent, snapshotUrl, resources);

            System.Diagnostics.Debug.WriteLine($"[Cachd MHTML] Parsed and inlined {resources.Count} resources");
            System.Diagnostics.Debug.WriteLine($"[Cachd MHTML] Final HTML length: {htmlContent.Length}");
            return htmlContent;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Debug.WriteLine($"[Cachd MHTML] Parse error: {ex.Message}");
            return File.ReadAllText(mhtmlPath, Encoding.UTF8);
        }
    }

    private static string InlineCssResources(
        string css,
        string stylesheetLocation,
        IReadOnlyDictionary<string, string> resources)
    {
        css = Regex.Replace(
            css,
            @"url\(\s*(?<value>[^)]*?)\s*\)",
            match =>
            {
                var value = match.Groups["value"].Value.Trim().Trim('"', '\'');
                var replacement = FindArchivedResource(value, stylesheetLocation, resources);
                return replacement is null ? match.Value : $"url(\"{replacement}\")";
            },
            RegexOptions.IgnoreCase);

        return Regex.Replace(
            css,
            @"@import\s+(?<quote>['""])(?<url>[^'""]+)\k<quote>",
            match =>
            {
                var replacement = FindArchivedResource(
                    match.Groups["url"].Value,
                    stylesheetLocation,
                    resources);
                return replacement is null
                    ? match.Value
                    : $"@import url(\"{replacement}\")";
            },
            RegexOptions.IgnoreCase);
    }

    private static string InlineHtmlResources(
        string html,
        string? documentLocation,
        IReadOnlyDictionary<string, string> resources)
    {
        html = Regex.Replace(
            html,
            @"(?is)(?<open><style\b[^>]*>)(?<css>.*?)(?<close></style\s*>)",
            match => match.Groups["open"].Value
                + InlineCssResources(match.Groups["css"].Value, documentLocation ?? string.Empty, resources)
                + match.Groups["close"].Value,
            RegexOptions.IgnoreCase);

        html = Regex.Replace(
            html,
            @"(?is)(?<prefix>\bstyle\s*=\s*)(?<quote>['""'])(?<css>.*?)\k<quote>",
            match => match.Groups["prefix"].Value
                + match.Groups["quote"].Value
                + InlineCssResources(match.Groups["css"].Value, documentLocation ?? string.Empty, resources)
                + match.Groups["quote"].Value,
            RegexOptions.IgnoreCase);

        return Regex.Replace(
            html,
            @"(?is)<(?<tag>img|source|video|audio|track|script|link|image|use|input|iframe)\b[^>]*>",
            match => InlineHtmlTagResources(match.Value, match.Groups["tag"].Value, documentLocation, resources),
            RegexOptions.IgnoreCase);
    }

    private static string InlineHtmlTagResources(
        string tagMarkup,
        string tagName,
        string? documentLocation,
        IReadOnlyDictionary<string, string> resources)
    {
        var tag = tagName.ToLowerInvariant();
        var isLinkStylesheet = tag == "link"
            && Regex.IsMatch(tagMarkup, @"\brel\s*=\s*(['""])[^'""]*\bstylesheet\b[^'""]*\1", RegexOptions.IgnoreCase);
        var supportsHref = tag is "image" or "use" || isLinkStylesheet;
        var supportsSrcset = tag is "img" or "source";

        tagMarkup = Regex.Replace(
            tagMarkup,
            @"(?<prefix>\b(?<name>src|poster|href|xlink:href)\s*=\s*)(?<quote>['""])(?<url>.*?)\k<quote>",
            match =>
            {
                var attribute = match.Groups["name"].Value;
                var allowed = attribute.Equals("src", StringComparison.OrdinalIgnoreCase)
                    || attribute.Equals("poster", StringComparison.OrdinalIgnoreCase)
                    || (supportsHref && attribute.Equals("href", StringComparison.OrdinalIgnoreCase))
                    || (supportsHref && attribute.Equals("xlink:href", StringComparison.OrdinalIgnoreCase));
                if (!allowed)
                    return match.Value;

                var replacement = FindArchivedResource(
                    WebUtility.HtmlDecode(match.Groups["url"].Value.Trim()),
                    documentLocation ?? string.Empty,
                    resources);
                if (replacement is null
                    && tag == "script"
                    && Uri.TryCreate(match.Groups["url"].Value.Trim(), UriKind.Absolute, out var scriptUri)
                    && scriptUri.Scheme is "http" or "https")
                    System.Diagnostics.Debug.WriteLine($"[Cachd MHTML] Script was not present in the snapshot: {scriptUri}");

                return replacement is null
                    ? match.Value
                    : match.Groups["prefix"].Value + match.Groups["quote"].Value
                        + replacement + match.Groups["quote"].Value;
            },
            RegexOptions.IgnoreCase | RegexOptions.Singleline);

        if (supportsSrcset)
        {
            tagMarkup = Regex.Replace(
                tagMarkup,
                @"(?<prefix>\bsrcset\s*=\s*)(?<quote>['""])(?<value>.*?)\k<quote>",
                match => match.Groups["prefix"].Value + match.Groups["quote"].Value
                    + InlineSrcSet(match.Groups["value"].Value, documentLocation, resources)
                    + match.Groups["quote"].Value,
                RegexOptions.IgnoreCase | RegexOptions.Singleline);
        }

        return tagMarkup;
    }

    private static string InlineSrcSet(
        string srcSet,
        string? documentLocation,
        IReadOnlyDictionary<string, string> resources)
    {
        return Regex.Replace(
            srcSet,
            @"(?<prefix>^|,\s*)(?<url>[^\s,]+)",
            match =>
            {
                var replacement = FindArchivedResource(
                    WebUtility.HtmlDecode(match.Groups["url"].Value),
                    documentLocation ?? string.Empty,
                    resources);
                return match.Groups["prefix"].Value + (replacement ?? match.Groups["url"].Value);
            },
            RegexOptions.IgnoreCase);
    }

    private static string? FindArchivedResource(
        string reference,
        string stylesheetLocation,
        IReadOnlyDictionary<string, string> resources)
    {
        if (string.IsNullOrWhiteSpace(reference)
            || reference.StartsWith("data:", StringComparison.OrdinalIgnoreCase)
            || reference.StartsWith("blob:", StringComparison.OrdinalIgnoreCase)
            || reference.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase)
            || reference.StartsWith('#'))
            return null;

        if (resources.TryGetValue(reference, out var exactMatch))
            return exactMatch;

        if (Uri.TryCreate(reference, UriKind.Absolute, out var absoluteReference)
            && absoluteReference.Scheme is "http" or "https" or "cid")
        {
            foreach (var resource in resources)
            {
                if (Uri.TryCreate(resource.Key, UriKind.Absolute, out var resourceUri)
                    && Uri.Compare(absoluteReference, resourceUri,
                        UriComponents.HttpRequestUrl | UriComponents.Fragment,
                        UriFormat.SafeUnescaped,
                        StringComparison.OrdinalIgnoreCase) == 0)
                    return resource.Value;
            }

            var pathMatches = resources
                .Where(resource => Uri.TryCreate(resource.Key, UriKind.Absolute, out var resourceUri)
                    && Uri.Compare(absoluteReference, resourceUri,
                        UriComponents.SchemeAndServer | UriComponents.Path,
                        UriFormat.SafeUnescaped,
                        StringComparison.OrdinalIgnoreCase) == 0)
                .Select(resource => resource.Value)
                .Distinct(StringComparer.Ordinal)
                .Take(2)
                .ToArray();
            if (pathMatches.Length == 1)
                return pathMatches[0];

            return null;
        }

        if (Uri.TryCreate(stylesheetLocation, UriKind.Absolute, out var stylesheetUri)
            && Uri.TryCreate(stylesheetUri, reference, out var resolvedReference))
        {
            if (resources.TryGetValue(resolvedReference.AbsoluteUri, out var resolvedMatch))
                return resolvedMatch;

            foreach (var resource in resources)
            {
                if (Uri.TryCreate(resource.Key, UriKind.Absolute, out var resourceUri)
                    && Uri.Compare(resolvedReference, resourceUri,
                        UriComponents.HttpRequestUrl | UriComponents.Fragment,
                        UriFormat.SafeUnescaped,
                        StringComparison.OrdinalIgnoreCase) == 0)
                    return resource.Value;
            }
        }

        return null;
    }

    private static IEnumerable<string> GetResourceKeys(string contentLocation, string contentId)
    {
        if (!string.IsNullOrEmpty(contentLocation))
        {
            yield return contentLocation;
            if (contentLocation.StartsWith("cid:", StringComparison.OrdinalIgnoreCase))
                yield return contentLocation.Split('@')[0];
        }

        if (!string.IsNullOrEmpty(contentId))
        {
            yield return $"cid:{contentId}";
            yield return $"cid:{contentId.Split('@')[0]}";
        }
    }

    private static Encoding GetTextEncoding(string headers)
    {
        var charsetMatch = Regex.Match(
            headers,
            @"charset\s*=\s*(?:""([^""]+)""|'([^']+)'|([^;\s]+))",
            RegexOptions.IgnoreCase);
        var charset = charsetMatch.Groups[1].Success
            ? charsetMatch.Groups[1].Value
            : charsetMatch.Groups[2].Success
                ? charsetMatch.Groups[2].Value
                : charsetMatch.Groups[3].Value;

        if (string.IsNullOrWhiteSpace(charset))
            return Encoding.UTF8;

        try
        {
            Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
            return Encoding.GetEncoding(charset.Trim());
        }
        catch
        {
            return Encoding.UTF8;
        }
    }

    private static byte[] DecodeQuotedPrintableBytes(string input)
    {
        using var output = new MemoryStream(input.Length);
        for (int i = 0; i < input.Length; i++)
        {
            if (input[i] == '=' && i + 2 < input.Length
                && input[i + 1] == '\r' && input[i + 2] == '\n')
            {
                i += 2;
                continue;
            }

            if (input[i] == '=' && i + 1 < input.Length && input[i + 1] == '\n')
            {
                i++;
                continue;
            }

            if (input[i] == '=' && i + 2 < input.Length)
            {
                var hex = input.Substring(i + 1, 2);
                if (int.TryParse(hex, System.Globalization.NumberStyles.HexNumber, null, out var value))
                {
                    output.WriteByte((byte)value);
                    i += 2;
                }
                else
                {
                    output.WriteByte((byte)'=');
                }
            }
            else
            {
                var literalBytes = Encoding.UTF8.GetBytes(input.Substring(i, 1));
                output.Write(literalBytes, 0, literalBytes.Length);
            }
        }

        return output.ToArray();
    }

    private static string GetMimeTypeFromContentType(string contentType)
    {
        if (string.IsNullOrEmpty(contentType)) return "application/octet-stream";

        var parts = contentType.Split(';');
        var mimeType = parts[0].Trim();

        return mimeType.ToLowerInvariant() switch
        {
            "text/css" => "text/css",
            "text/javascript" => "text/javascript",
            "application/javascript" => "application/javascript",
            "image/png" => "image/png",
            "image/jpeg" => "image/jpeg",
            "image/gif" => "image/gif",
            "image/svg+xml" => "image/svg+xml",
            "image/webp" => "image/webp",
            "image/avif" => "image/avif",
            "font/woff" => "font/woff",
            "font/woff2" => "font/woff2",
            "application/font-woff" or "application/x-font-woff" => "font/woff",
            "application/font-woff2" or "application/x-font-woff2" => "font/woff2",
            "application/x-font-ttf" => "font/ttf",
            _ => mimeType
        };
    }
}
