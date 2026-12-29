using System.Security.Cryptography;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using PdfSharp.Pdf;
using PdfSharp.Pdf.IO;
using Sentry;
using ZoaReference.Features.Charts.Models;
using ZoaReference.Features.Docs.Services;

namespace ZoaReference.Features.Charts.Services;

public class ChartPdfProcessingService(
    IHttpClientFactory httpClientFactory,
    IMemoryCache cache,
    ILogger<ChartPdfProcessingService> logger,
    IOptionsMonitor<AppSettings> appSettings,
    PdfSectionFinder pdfSectionFinder,
    PdfRotationDetector rotationDetector)
{
    /// <summary>
    /// Downloads all pages of a chart PDF, detects and corrects rotation using text orientation,
    /// merges multi-page charts into a single PDF, and caches the result.
    /// </summary>
    /// <param name="chart">The chart to process.</param>
    /// <param name="rotationOverride">Degrees to turn every page by, or null to detect it per page.</param>
    /// <param name="ct">Cancels the download.</param>
    public async Task<ProcessedChart?> GetProcessedPdf(
        Chart chart,
        int? rotationOverride,
        CancellationToken ct = default)
    {
        // Key on the source PDF identity, not IcaoIdent/ChartSeq. Non-towered airports have
        // an empty IcaoIdent and share ChartName+ChartSeq (e.g. "TAKEOFF MINIMUMS":10100)
        // across FAA volumes, so those fields collide (a CA SW-volume PDF would be served for
        // a NY NE-volume airport). The pdf_name(s) uniquely identify the processed content and
        // also let airports sharing the same volume PDF reuse one cache entry.
        var pdfIdentity = string.Join(
            ",", chart.Pages.OrderBy(p => p.PageNumber).Select(p => p.PdfName));
        var cacheKey = $"ProcessedPdf:{chart.ChartName}:{pdfIdentity}:{rotationOverride?.ToString() ?? "auto"}";
        if (cache.TryGetValue<ProcessedChart>(cacheKey, out var cached))
        {
            return cached;
        }

        try
        {
            var pages = chart.Pages.OrderBy(p => p.PageNumber).ToList();
            var client = httpClientFactory.CreateClient();

            var downloadTasks = pages
                .Select(p => client.GetByteArrayAsync(p.PdfPath, ct))
                .ToList();
            var pdfBytesList = await Task.WhenAll(downloadTasks);

            using var outputDoc = new PdfDocument();

            foreach (var pdfBytes in pdfBytesList)
            {
                var rotation = rotationOverride ?? rotationDetector.DetectRotation(pdfBytes);

                using var inputStream = new MemoryStream(pdfBytes);
                using var inputDoc = PdfReader.Open(
                    inputStream, PdfDocumentOpenMode.Import);

                foreach (var page in inputDoc.Pages)
                {
                    var importedPage = outputDoc.AddPage(page);
                    if (rotation != 0)
                    {
                        importedPage.Rotate =
                            (importedPage.Rotate + rotation + 360) % 360;
                    }
                }
            }

            using var outputStream = new MemoryStream();
            outputDoc.Save(outputStream, false);
            var resultBytes = outputStream.ToArray();

            var hash = Convert.ToHexString(
                SHA256.HashData(resultBytes)).ToLowerInvariant();
            var result = new ProcessedChart(resultBytes, hash);

            var expiration = DateTimeOffset.UtcNow.AddSeconds(
                appSettings.CurrentValue.CacheTtls.Charts);
            cache.Set(cacheKey, result, expiration);

            return result;
        }
        catch (Exception ex)
        {
            SentrySdk.CaptureException(ex);
            logger.LogWarning(
                ex,
                "Failed to process PDF for chart {Chart} at {Airport}",
                chart.ChartName,
                chart.IcaoIdent);
            return null;
        }
    }

    public async Task<int?> FindPageContainingFaaCode(Chart chart)
    {
        int? scrollToPage = null;
        try
        {
            var processed = await GetProcessedPdf(chart, rotationOverride: null);
            if (processed is not null)
            {
                scrollToPage = pdfSectionFinder.FindPageFromBytes(processed.PdfData, $"({chart.FaaIdent})");
            }
        }
        catch (Exception ex)
        {
            // Fallback to the first page
            SentrySdk.CaptureException(ex);
        }  
        
        return scrollToPage;
    }
}
