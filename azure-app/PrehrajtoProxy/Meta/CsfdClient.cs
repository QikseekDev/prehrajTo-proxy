using System.Globalization;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using HtmlAgilityPack;
using Microsoft.Extensions.Caching.Memory;

namespace Wflix.Meta;

public sealed record CsfdSearchResult(
    int Id,
    string Title,
    int? Year,
    string Poster,
    string Url,
    string Kind);

public sealed record CsfdMeta(
    int Id,
    string Title,
    int? Year,
    string Poster,
    double? Rating,
    int? RatingCount,
    int? ReviewCount,
    string[] Genres,
    string Url,
    string Kind,
    int? RuntimeMinutes,
    string[] Countries,
    string[] Directors,
    string[] Cast,
    string TrailerPreview);

// ČSFD is read from its public HTML pages. This client deliberately does not solve
// challenges, replay browser cookies, or attempt to evade rate limits. If ČSFD
// returns an Anubis/CAPTCHA page, the lookup is treated as temporarily unavailable.
public sealed class CsfdClient
{
    private const string Origin = "https://www.csfd.cz";
    private const int MaxHtmlBytes = 4 * 1024 * 1024;
    private static readonly TimeSpan SearchHitTtl = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan SearchMissTtl = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan DetailHitTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan LookupHitTtl = TimeSpan.FromDays(7);
    private static readonly TimeSpan LookupMissTtl = TimeSpan.FromMinutes(5);
    private static readonly Regex FilmPath = new(@"^/film/(?<id>\d+)(?:-[^/?#]*)?(?:/|$)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex YearPattern = new(@"\b((?:19|20)\d{2})\b", RegexOptions.Compiled);
    private static readonly Regex RuntimePattern = new(@"\b(\d{1,3})\s*min\b", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex ChallengePattern = new(@"anubis|botstopper|captcha|verify you are human|access denied", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private readonly HttpClient _http;
    private readonly IMemoryCache _cache;
    private readonly ILogger<CsfdClient> _log;
    private readonly bool _enabled;

    public bool Enabled => _enabled;

    public CsfdClient(IConfiguration cfg, IHttpClientFactory factory, IMemoryCache cache, ILogger<CsfdClient> log)
    {
        _cache = cache;
        _log = log;
        _http = factory.CreateClient("meta");
        _enabled = cfg.GetValue<bool?>("Csfd:Enabled") ?? true;
    }

    public async Task<IReadOnlyList<CsfdSearchResult>> SearchAsync(string query, CancellationToken ct)
    {
        query = (query ?? "").Trim();
        if (!Enabled || query.Length < 2 || query.Length > 120) return Array.Empty<CsfdSearchResult>();

        var key = $"csfd-search|{TextNorm.Key(query)}";
        if (_cache.TryGetValue(key, out IReadOnlyList<CsfdSearchResult>? cached) && cached != null)
            return cached;

        IReadOnlyList<CsfdSearchResult> results = Array.Empty<CsfdSearchResult>();
        try
        {
            var html = await FetchHtmlAsync($"{Origin}/hledat/?q={Uri.EscapeDataString(query)}", ct);
            if (html != null)
                results = ParseSearch(html, query);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _log.LogDebug(ex, "ČSFD search failed for {Query}", query); }

        _cache.Set(key, results, results.Count > 0 ? SearchHitTtl : SearchMissTtl);
        return results;
    }

    public async Task<CsfdMeta?> LookupAsync(string query, int? year, CancellationToken ct)
    {
        query = (query ?? "").Trim();
        if (!Enabled || query.Length < 2 || query.Length > 120) return null;

        var key = $"csfd-lookup|{TextNorm.Key(query)}|{year?.ToString(CultureInfo.InvariantCulture) ?? "-"}";
        if (_cache.TryGetValue(key, out CsfdMeta? cached)) return cached;

        CsfdMeta? result = null;
        try
        {
            var candidates = await SearchAsync(query, ct);
            var best = candidates
                .Select((item, index) => new { Item = item, Index = index, Score = MatchScore(query, item.Title, year, item.Year) })
                .OrderByDescending(x => x.Score)
                .ThenBy(x => x.Index)
                .FirstOrDefault();

            if (best != null && best.Score >= 100)
                result = await FetchDetailsAsync(best.Item, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
        catch (Exception ex) { _log.LogDebug(ex, "ČSFD lookup failed for {Query}", query); }

        _cache.Set(key, result, result != null ? LookupHitTtl : LookupMissTtl);
        return result;
    }

    private async Task<CsfdMeta?> FetchDetailsAsync(CsfdSearchResult candidate, CancellationToken ct)
    {
        var cacheKey = $"csfd-detail|{candidate.Id}";
        if (_cache.TryGetValue(cacheKey, out CsfdMeta? cached)) return cached;

        var html = await FetchHtmlAsync(candidate.Url, ct);
        if (html == null) return null;

        var parsed = ParseDetails(html, candidate);
        if (parsed != null) _cache.Set(cacheKey, parsed, DetailHitTtl);
        return parsed;
    }

    private async Task<string?> FetchHtmlAsync(string url, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.Accept.Clear();
        request.Headers.Accept.ParseAdd("text/html,application/xhtml+xml;q=0.9,*/*;q=0.5");
        request.Headers.AcceptLanguage.ParseAdd("cs-CZ,cs;q=0.9,en;q=0.5");

        using var response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        if (response.StatusCode == HttpStatusCode.TooManyRequests)
        {
            _log.LogInformation("ČSFD rate-limited the metadata request (429); not retrying.");
            return null;
        }
        if (!response.IsSuccessStatusCode) return null;
        if (response.Content.Headers.ContentLength is long length && length > MaxHtmlBytes) return null;

        await using var stream = await response.Content.ReadAsStreamAsync(ct);
        using var buffer = new MemoryStream();
        var chunk = new byte[32 * 1024];
        while (true)
        {
            var read = await stream.ReadAsync(chunk.AsMemory(0, chunk.Length), ct);
            if (read == 0) break;
            if (buffer.Length + read > MaxHtmlBytes) return null;
            buffer.Write(chunk, 0, read);
        }

        var html = Encoding.UTF8.GetString(buffer.ToArray());
        if (ChallengePattern.IsMatch(html))
        {
            _log.LogInformation("ČSFD returned an anti-bot/challenge page; skipping the lookup.");
            return null;
        }
        return html;
    }

    private static IReadOnlyList<CsfdSearchResult> ParseSearch(string html, string query)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);
        var articles = doc.DocumentNode.SelectNodes("//article[contains(concat(' ', normalize-space(@class), ' '), ' article-poster-50 ')]");
        if (articles == null) return Array.Empty<CsfdSearchResult>();

        var output = new List<CsfdSearchResult>();
        var seen = new HashSet<int>();
        foreach (var article in articles)
        {
            var link = article.SelectSingleNode(".//a[contains(@href, '/film/')]");
            if (link == null) continue;
            var href = link.GetAttributeValue("href", "");
            if (!TryFilmUrl(href, out var id, out var absoluteUrl) || !seen.Add(id)) continue;

            var image = article.SelectSingleNode(".//img");
            var title = Clean(link.GetAttributeValue("title", ""));
            if (title.Length == 0 && image != null) title = Clean(image.GetAttributeValue("alt", ""));
            if (title.Length == 0) title = Clean(link.InnerText);
            if (title.Length == 0) continue;

            var text = Clean(article.InnerText);
            var year = ParseYear(text);
            var kind = Regex.IsMatch(text, @"\b(?:seriál|minisérie)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
                ? "series" : "movie";
            var poster = image == null ? "" : ImageUrl(BestImageSource(image));
            output.Add(new CsfdSearchResult(id, title, year, poster, absoluteUrl, kind));
        }

        return output
            .Select((item, index) => new { Item = item, Index = index, Score = MatchScore(query, item.Title, null, item.Year) })
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Index)
            .Take(15)
            .Select(x => x.Item)
            .ToArray();
    }

    private static CsfdMeta? ParseDetails(string html, CsfdSearchResult candidate)
    {
        var doc = new HtmlDocument();
        doc.LoadHtml(html);

        var title = Clean(doc.DocumentNode.SelectSingleNode("//div[contains(concat(' ', normalize-space(@class), ' '), ' film-header-name ')]//h1")?.InnerText ?? "");
        if (title.Length == 0) title = candidate.Title;

        var canonical = doc.DocumentNode.SelectSingleNode("//link[@rel='canonical']")?.GetAttributeValue("href", "") ?? candidate.Url;
        if (!TryFilmUrl(canonical, out var id, out var url)) { id = candidate.Id; url = candidate.Url; }

        var posterNode = doc.DocumentNode.SelectSingleNode("//div[contains(concat(' ', normalize-space(@class), ' '), ' film-posters ')]//img");
        var poster = ImageUrl(posterNode == null ? "" : BestImageSource(posterNode));
        if (poster.Length == 0) poster = candidate.Poster;

        var ratingText = Clean(doc.DocumentNode.SelectSingleNode("(//*[contains(concat(' ', normalize-space(@class), ' '), ' film-rating-average ')])[1]")?.InnerText ?? "");
        double? rating = double.TryParse(ratingText.TrimEnd('%').Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out var parsedRating)
            ? parsedRating : null;

        var countNodes = doc.DocumentNode.SelectNodes("//div[contains(concat(' ', normalize-space(@class), ' '), ' mobile-film-count ')]//strong");
        int? ratingCount = countNodes != null && countNodes.Count > 0 ? ParseCount(countNodes[0].InnerText) : null;
        int? reviewCount = countNodes != null && countNodes.Count > 1 ? ParseCount(countNodes[1].InnerText) : null;

        var origin = Clean(doc.DocumentNode.SelectSingleNode("//div[contains(concat(' ', normalize-space(@class), ' '), ' film-info-content ')]//div[contains(concat(' ', normalize-space(@class), ' '), ' origin ')]")?.InnerText ?? "");
        var year = ParseYear(origin) ?? candidate.Year;
        var runtimeMatch = RuntimePattern.Match(origin);
        int? runtime = runtimeMatch.Success && int.TryParse(runtimeMatch.Groups[1].Value, out var minutes) ? minutes : null;
        var countriesText = RuntimePattern.Replace(YearPattern.Replace(origin, " "), " ").Trim(' ', '/', '·', '•');
        var countries = countriesText.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Clean).Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray();

        var genres = ReadGenres(doc);
        var (directors, cast) = ReadCreators(doc);
        var trailerImage = doc.DocumentNode.SelectSingleNode("//a[contains(concat(' ', normalize-space(@class), ' '), ' box-video-preview ')]//img[contains(translate(@alt,'TRAILER','trailer'),'trailer')]");
        var trailerPreview = trailerImage == null ? "" : ImageUrl(BestImageSource(trailerImage));
        var kind = candidate.Kind;

        return new CsfdMeta(id, title, year, poster, rating, ratingCount, reviewCount, genres, url,
            kind, runtime, countries, directors, cast, trailerPreview);
    }

    private static string[] ReadGenres(HtmlDocument doc)
    {
        var node = doc.DocumentNode.SelectSingleNode("//div[contains(concat(' ', normalize-space(@class), ' '), ' film-info-content ')]//div[contains(concat(' ', normalize-space(@class), ' '), ' genres ')]");
        if (node == null) return Array.Empty<string>();
        var values = new List<string>();
        foreach (var child in node.ChildNodes)
        {
            if (child.Name.Equals("span", StringComparison.OrdinalIgnoreCase) && HasClass(child, "bullet")) continue;
            var value = Clean(child.InnerText);
            if (value.Length > 0 && !values.Contains(value, StringComparer.OrdinalIgnoreCase)) values.Add(value);
        }
        return values.Take(8).ToArray();
    }

    private static (string[] Directors, string[] Cast) ReadCreators(HtmlDocument doc)
    {
        var directors = new List<string>();
        var cast = new List<string>();
        var groups = doc.DocumentNode.SelectNodes("//*[@id='creators']/div[.//h4]");
        if (groups == null) return (Array.Empty<string>(), Array.Empty<string>());
        foreach (var group in groups)
        {
            var label = Clean(group.SelectSingleNode(".//h4")?.InnerText ?? "").TrimEnd(':').Trim();
            var names = group.SelectNodes(".//a")?.Select(a => Clean(a.InnerText))
                .Where(x => x.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray() ?? Array.Empty<string>();
            if (label.Equals("Režie", StringComparison.OrdinalIgnoreCase)) directors.AddRange(names);
            else if (label.Equals("Hrají", StringComparison.OrdinalIgnoreCase)) cast.AddRange(names);
        }
        return (directors.Distinct(StringComparer.OrdinalIgnoreCase).Take(8).ToArray(), cast.Distinct(StringComparer.OrdinalIgnoreCase).Take(20).ToArray());
    }

    private static int MatchScore(string query, string title, int? wantedYear, int? itemYear)
    {
        var q = NormalizeWords(query);
        var t = NormalizeWords(title);
        if (q.Length == 0 || t.Length == 0) return 0;
        var compactQ = q.Replace(" ", "", StringComparison.Ordinal);
        var compactT = t.Replace(" ", "", StringComparison.Ordinal);
        var score = compactQ == compactT ? 1000 : 0;
        if (score == 0 && (compactT.StartsWith(compactQ, StringComparison.Ordinal) || compactQ.StartsWith(compactT, StringComparison.Ordinal))) score = 650;
        if (score == 0)
        {
            var queryWords = q.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            var titleWords = t.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
            var overlap = queryWords.Count(titleWords.Contains);
            score = (int)(500.0 * overlap / Math.Max(queryWords.Count, titleWords.Count));
        }
        if (wantedYear is int y && itemYear == y) score += 500;
        else if (wantedYear is int yy && itemYear is int iy && Math.Abs(iy - yy) == 1) score += 80;
        return score;
    }

    private static string NormalizeWords(string value)
    {
        var decomposed = (value ?? "").Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(decomposed.Length);
        foreach (var ch in decomposed)
        {
            if (CharUnicodeInfo.GetUnicodeCategory(ch) == UnicodeCategory.NonSpacingMark) continue;
            sb.Append(char.IsLetterOrDigit(ch) ? char.ToLowerInvariant(ch) : ' ');
        }
        return Regex.Replace(sb.ToString(), @"\s+", " ").Trim();
    }

    private static bool TryFilmUrl(string value, out int id, out string absolute)
    {
        id = 0;
        absolute = "";
        if (!Uri.TryCreate(new Uri(Origin + "/"), value, out var uri)) return false;
        if (!uri.Host.Equals("www.csfd.cz", StringComparison.OrdinalIgnoreCase)
            && !uri.Host.Equals("csfd.cz", StringComparison.OrdinalIgnoreCase)) return false;
        var match = FilmPath.Match(uri.AbsolutePath);
        if (!match.Success || !int.TryParse(match.Groups["id"].Value, out id) || id <= 0) return false;
        absolute = new UriBuilder(uri) { Scheme = Uri.UriSchemeHttps, Port = -1 }.Uri.ToString();
        return true;
    }

    private static string BestImageSource(HtmlNode image)
    {
        var srcset = image.GetAttributeValue("srcset", "");
        if (!string.IsNullOrWhiteSpace(srcset))
        {
            var last = srcset.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault();
            if (!string.IsNullOrWhiteSpace(last)) return last.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
        }
        return image.GetAttributeValue("src", "");
    }

    private static string ImageUrl(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "";
        if (value.StartsWith("//", StringComparison.Ordinal)) value = "https:" + value;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return "";
        if (uri.Scheme != Uri.UriSchemeHttps) return "";
        return uri.Host.Equals("image.pmgstatic.com", StringComparison.OrdinalIgnoreCase)
            || uri.Host.Equals("static.pmgstatic.com", StringComparison.OrdinalIgnoreCase) ? uri.ToString() : "";
    }

    private static bool HasClass(HtmlNode node, string className) =>
        node.GetAttributeValue("class", "").Split(' ', StringSplitOptions.RemoveEmptyEntries).Contains(className, StringComparer.Ordinal);

    private static string Clean(string value) =>
        Regex.Replace(HtmlEntity.DeEntitize(value ?? ""), @"\s+", " ").Trim();

    private static int? ParseYear(string value)
    {
        var match = YearPattern.Match(value ?? "");
        return match.Success && int.TryParse(match.Groups[1].Value, out var year) ? year : null;
    }

    private static int? ParseCount(string value)
    {
        var digits = Regex.Replace(value ?? "", @"[^0-9]", "");
        return int.TryParse(digits, NumberStyles.None, CultureInfo.InvariantCulture, out var count) ? count : null;
    }
}
