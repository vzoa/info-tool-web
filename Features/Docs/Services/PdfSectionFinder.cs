using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;
using UglyToad.PdfPig;
using UglyToad.PdfPig.Outline;

namespace ZoaReference.Features.Docs.Services;

/// <summary>
/// Finds section page numbers within locally-cached procedure PDFs.
/// </summary>
public partial class PdfSectionFinder(
    IWebHostEnvironment webHostEnvironment,
    IOptionsMonitor<AppSettings> appSettings,
    ProcedureMatcher procedureMatcher,
    ILogger<PdfSectionFinder> logger)
{
    private const double MinHeadingSimilarity = 0.4;

    /// <summary>
    /// Find the 1-based page number for a section within the PDF at the given remote URL.
    /// Returns null if the section cannot be found or the PDF is unavailable.
    /// </summary>
    public int? FindSectionPage(string documentUrl, string sectionQuery)
    {
        var pdfBytes = LoadLocalPdf(documentUrl);
        if (pdfBytes is null)
        {
            return null;
        }

        return FindSectionPage(pdfBytes, sectionQuery);
    }

    /// <summary>
    /// As <see cref="FindPageFromBytes"/>, then the bookmark most like the query, then the page
    /// where the query's words stand closest together.
    /// </summary>
    private int? FindSectionPage(byte[] pdfBytes, string sectionQuery) =>
        FindPageFromBytes(pdfBytes, sectionQuery)
        ?? GetBookmarks(pdfBytes)
            .Select(b => (b.PageNumber, Score: procedureMatcher.CalculateSimilarity(sectionQuery, b.Title)))
            .Where(b => b.Score > MinHeadingSimilarity)
            .OrderByDescending(b => b.Score)
            .Select(b => (int?)b.PageNumber)
            .FirstOrDefault()
        ?? FindPageWithClosestWords(pdfBytes, sectionQuery);

    public int? FindPageFromBytes(byte[] pdfBytes, string sectionQuery)
    {
        return FindPageFromBookmarks(pdfBytes, sectionQuery)
               ?? FindPageFromText(pdfBytes, sectionQuery);
    }

    /// <summary>
    /// Find the 1-based page number where searchTerm appears within a section.
    /// Returns null if the section or the term cannot be found.
    /// </summary>
    public int? FindTextInSection(
        string documentUrl,
        string sectionQuery,
        string searchTerm)
    {
        var pdfBytes = LoadLocalPdf(documentUrl);
        if (pdfBytes is null)
        {
            return null;
        }

        var sectionPage = FindSectionPage(pdfBytes, sectionQuery);
        return sectionPage is null
            ? null
            : SearchSection(pdfBytes, sectionPage.Value, sectionQuery, searchTerm);
    }

    private byte[]? LoadLocalPdf(string documentUrl)
    {
        try
        {
            var fileName = Path.GetFileName(new Uri(documentUrl).AbsolutePath);
            var localPath = Path.ChangeExtension(
                Path.Combine(
                    webHostEnvironment.WebRootPath,
                    appSettings.CurrentValue.DocumentsPdfPath,
                    fileName),
                ".pdf");

            if (!File.Exists(localPath))
            {
                logger.LogDebug("Local PDF not found at {Path}", localPath);
                return null;
            }

            return File.ReadAllBytes(localPath);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Failed to load local PDF for {Url}", documentUrl);
            return null;
        }
    }

    private int? FindPageFromBookmarks(byte[] pdfBytes, string sectionQuery) =>
        FindMatchingBookmark(GetBookmarks(pdfBytes), sectionQuery)?.PageNumber;

    private List<DocumentBookmarkNode> GetBookmarks(byte[] pdfBytes)
    {
        try
        {
            using var document = PdfDocument.Open(pdfBytes);
            return document.TryGetBookmarks(out var bookmarks)
                ? bookmarks.GetNodes().OfType<DocumentBookmarkNode>().ToList()
                : [];
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to extract bookmarks from PDF");
            return [];
        }
    }

    private static DocumentBookmarkNode? FindMatchingBookmark(
        List<DocumentBookmarkNode> docNodes,
        string query)
    {
        var queryUpper = query.ToUpperInvariant();
        // Check for section number pattern like "2-2" or "2.2"
        var sectionMatch = SectionNumberPattern().Match(query);
        if (sectionMatch.Success)
        {
            var flexPattern = new Regex(
                $@"\b{sectionMatch.Groups[1].Value}[-.\s]*{sectionMatch.Groups[2].Value}\b",
                RegexOptions.IgnoreCase);

            foreach (var node in docNodes)
            {
                if (flexPattern.IsMatch(node.Title))
                {
                    return node;
                }
            }
        }

        // Direct substring match
        foreach (var node in docNodes)
        {
            if (node.Title.Contains(queryUpper, StringComparison.OrdinalIgnoreCase))
            {
                return node;
            }
        }

        // All query words present in heading
        var queryWords = queryUpper.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (queryWords.Length > 1)
        {
            foreach (var node in docNodes)
            {
                var titleUpper = node.Title.ToUpperInvariant();
                if (queryWords.All(w => titleUpper.Contains(w, StringComparison.OrdinalIgnoreCase)))
                {
                    return node;
                }
            }
        }

        return null;
    }

    private int? FindPageFromText(byte[] pdfBytes, string sectionQuery)
    {
        try
        {
            using var stream = new MemoryStream(pdfBytes);
            using var document = PdfDocument.Open(stream);

            var queryUpper = sectionQuery.ToUpperInvariant();

            var sectionMatch = SectionNumberPattern().Match(sectionQuery);
            Regex? sectionPattern = null;
            if (sectionMatch.Success)
            {
                sectionPattern = new Regex(
                    $@"\b{sectionMatch.Groups[1].Value}[-.\s]*{sectionMatch.Groups[2].Value}\b",
                    RegexOptions.IgnoreCase);
            }

            foreach (var page in document.GetPages())
            {
                var text = page.Text ?? "";
                var textUpper = text.ToUpperInvariant();

                if (sectionPattern is not null && sectionPattern.IsMatch(text))
                {
                    return page.Number;
                }

                if (textUpper.Contains(queryUpper, StringComparison.Ordinal))
                {
                    return page.Number;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to search PDF text for section");
        }

        return null;
    }

    private int? FindPageWithClosestWords(byte[] pdfBytes, string query)
    {
        var words = query.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (words.Length < 2)
        {
            return null;
        }

        try
        {
            using var document = PdfDocument.Open(pdfBytes);
            return document.GetPages()
                .Select(p => (p.Number, Span: SmallestSpan(p.Text, words)))
                .Where(p => p.Span is not null)
                .OrderBy(p => p.Span)
                .Select(p => (int?)p.Number)
                .FirstOrDefault();
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to search PDF text for section words");
            return null;
        }
    }

    /// <summary>Length of text from the first word to the farthest of the others nearest to it, or null when one is missing.</summary>
    private static int? SmallestSpan(string text, string[] words)
    {
        var positions = words
            .Select(w => Regex.Matches(text, Regex.Escape(w), RegexOptions.IgnoreCase).Select(m => m.Index).ToList())
            .ToList();
        if (positions.Any(p => p.Count == 0))
        {
            return null;
        }

        return positions[0].Min(first =>
            positions.Skip(1).Max(others => others.Min(other => Math.Abs(other - first))));
    }

    /// <summary>Searches from the section's page up to the next heading of the same or a higher level.</summary>
    private int? SearchSection(byte[] pdfBytes, int startPage, string sectionQuery, string searchTerm)
    {
        var bookmarks = GetBookmarks(pdfBytes);
        var section = FindMatchingBookmark(bookmarks, sectionQuery);
        var next = section is null
            ? null
            : bookmarks.Skip(bookmarks.IndexOf(section) + 1).FirstOrDefault(b => b.Level <= section.Level);

        try
        {
            using var document = PdfDocument.Open(pdfBytes);
            var endPage = next?.PageNumber ?? document.NumberOfPages;
            for (var pageNum = startPage; pageNum <= endPage; pageNum++)
            {
                var text = document.GetPage(pageNum).Text;
                if (next is not null && pageNum == endPage
                    && text.IndexOf(next.Title, StringComparison.OrdinalIgnoreCase) is >= 0 and var headingStart)
                {
                    text = text[..headingStart];
                }

                if (text.Contains(searchTerm, StringComparison.OrdinalIgnoreCase))
                {
                    return pageNum;
                }
            }
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Failed to search PDF text from page {Page}", startPage);
        }

        return null;
    }

    [GeneratedRegex(@"^(\d+)[-.](\d+)$")]
    private static partial Regex SectionNumberPattern();
}
