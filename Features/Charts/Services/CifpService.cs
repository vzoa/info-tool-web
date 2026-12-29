using System.IO.Compression;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Caching.Memory;
using ZoaReference.Features.Charts.Models;
using ZoaReference.Features.Nasr.Services;

namespace ZoaReference.Features.Charts.Services;

public partial class CifpService(
    ILogger<CifpService> logger,
    IHttpClientFactory httpClientFactory,
    IMemoryCache cache,
    NasrDataService nasrDataService)
{
    private const string CifpZipCacheKey = "CifpZipData";
    private const string PointsCacheKey = "CifpPoints";
    private const string AirwaySegmentEndsCacheKey = "CifpAirwaySegmentEnds";
    private const string CommonRoute = "";
    private const int MinStarPrefix = 4;

    private static readonly Dictionary<char, string> WaypointDescCodes = new()
    {
        ['A'] = "IAF",
        ['B'] = "IF",
        ['D'] = "FAF",
        ['F'] = "FAF",
        ['I'] = "IAF",
        ['M'] = "MAHP",
    };

    // Approach names map to every CIFP code their charts are filed under. "H" is
    // RNAV (RNP) and "R" is RNAV (GPS), so a plain "RNAV" can be either.
    private static readonly Dictionary<string, string> ApproachTypeCodes = new()
    {
        ["ILS"] = "I", ["LOC"] = "L", ["VOR"] = "VSD", ["RNAV"] = "HR",
        ["RNP"] = "H", ["GPS"] = "RP", ["NDB"] = "NQ", ["LDA"] = "X",
        ["SDF"] = "U", ["TACAN"] = "T", ["GLS"] = "J"
    };

    private static readonly Dictionary<char, string> ApproachTypeNames = new()
    {
        ['B'] = "LOC BC", ['D'] = "VOR/DME", ['F'] = "FMS", ['G'] = "IGS",
        ['H'] = "RNAV (RNP)", ['I'] = "ILS", ['J'] = "GLS", ['L'] = "LOC",
        ['N'] = "NDB", ['P'] = "GPS", ['Q'] = "NDB/DME", ['R'] = "RNAV (GPS)",
        ['S'] = "VOR", ['T'] = "TACAN", ['U'] = "SDF", ['V'] = "VOR", ['X'] = "LDA",
    };

    // Circling approaches have no runway and spell their type out: "LDA-C", "VDM-A".
    private static readonly Dictionary<string, string> CirclingTypeNames = new()
    {
        ["GPS"] = "GPS", ["LBC"] = "LOC BC", ["LDA"] = "LDA", ["LOC"] = "LOC", ["NDB"] = "NDB",
        ["RNV"] = "RNAV (GPS)", ["VDM"] = "VOR/DME", ["VOR"] = "VOR",
    };

    /// <summary>Readable type and runway of a CIFP approach id, e.g. <c>I17RZ</c> → <c>ILS RWY 17R</c>.</summary>
    public static string DescribeApproach(string approachId)
    {
        if (approachId.Length >= 3 && CirclingTypeNames.TryGetValue(approachId[..3], out var circlingName))
        {
            return circlingName;
        }

        var name = ApproachTypeNames.GetValueOrDefault(approachId[0], "Approach");
        var runway = ParseRunwayFromApproachId(approachId);
        return runway is null ? name : $"{name} RWY {runway}";
    }

    public async Task<CifpStarData?> GetStarData(
        string airport, string starName, CancellationToken ct = default)
    {
        var routes = await GetRouteFixes(airport, starName, 'E', ct);
        if (routes is null)
        {
            return null;
        }

        var (identifier, fixesByTransition) = routes.Value;
        var waypoints = CommonFixes(fixesByTransition)
            .Concat(fixesByTransition.Where(t => t.Key.StartsWith("RW")).SelectMany(t => t.Value));

        var transitions = fixesByTransition.Keys.Where(IsEnrouteTransition).Order().ToList();
        return new CifpStarData(identifier, WithoutAirportFixes(waypoints, airport), transitions);
    }

    /// <summary>
    /// Finds a STAR by identifier, by navaid name (<c>PANOCHE6</c> → <c>PXN6</c>) or with a
    /// stale number: a cycle change bumps it, so <c>SERFR3</c> finds SERFR4 when that is
    /// the only STAR of the name. A longer name finds the only STAR it starts with
    /// (<c>FERNANDO7</c> → <c>FERN7</c>). Mirrors <c>approaches.py:resolve_star</c>.
    /// </summary>
    public async Task<CifpStarData?> ResolveStar(
        string airport, string starName, CancellationToken ct = default)
    {
        var exact = await GetStarData(airport, starName, ct);
        if (exact is not null)
        {
            return exact;
        }

        var match = ProcedureNameRegex().Match(starName.ToUpperInvariant().Trim());
        if (!match.Success)
        {
            return null;
        }

        var baseName = match.Groups["name"].Value.Replace(" ", "");
        var identifiers = await GetStarNamesForAirport(airport, ct);
        var candidates = identifiers.Where(id => id[..^1] == baseName).ToList();
        if (candidates.Count == 0)
        {
            candidates = identifiers
                .Where(id => id.Length > MinStarPrefix && baseName.StartsWith(id[..^1], StringComparison.Ordinal))
                .ToList();
        }

        return candidates.Count == 1 ? await GetStarData(airport, candidates[0], ct) : null;
    }

    /// <summary>Every fix on a SID, runway transitions first and exits last; empty when it is not in CIFP.</summary>
    public async Task<List<string>> GetSidFixes(
        string airport, string sidName, CancellationToken ct = default)
    {
        var routes = await GetRouteFixes(airport, sidName, 'D', ct);
        if (routes is null)
        {
            return [];
        }

        var fixesByTransition = routes.Value.FixesByTransition;
        var fixes = fixesByTransition.Where(t => t.Key.StartsWith("RW")).SelectMany(t => t.Value)
            .Concat(CommonFixes(fixesByTransition))
            .Concat(fixesByTransition.Where(t => IsEnrouteTransition(t.Key)).SelectMany(t => t.Value));
        return WithoutAirportFixes(fixes, airport);
    }

    private async Task<(string Identifier, Dictionary<string, List<string>> FixesByTransition)?> GetRouteFixes(
        string airport, string procedureName, char subsection, CancellationToken ct)
    {
        var lines = await GetCifpLinesForAirport(airport, ct);
        if (lines is null)
        {
            return null;
        }

        var ids = await GetSidStarIdCandidates(procedureName, ct);
        var records = lines
            .Select(line => ParseRouteRecord(line, subsection))
            .OfType<RouteRecord>()
            .Where(r => ids.Any(id => r.ProcedureId.StartsWith(id, StringComparison.Ordinal)))
            .ToList();
        if (records.Count == 0)
        {
            return null;
        }

        var identifier = BaseProcedureId(records[0].ProcedureId);
        var fixes = records
            .Where(r => BaseProcedureId(r.ProcedureId) == identifier)
            .GroupBy(r => r.Transition)
            .ToDictionary(g => g.Key, g => g.OrderBy(r => r.Sequence).Select(r => r.FixId).ToList());
        return (identifier, fixes);
    }

    private static IEnumerable<string> CommonFixes(Dictionary<string, List<string>> fixesByTransition) =>
        fixesByTransition.GetValueOrDefault("ALL") ?? fixesByTransition.GetValueOrDefault(CommonRoute) ?? [];

    private static bool IsEnrouteTransition(string transition) =>
        transition != CommonRoute && transition != "ALL" && !transition.StartsWith("RW");

    private static List<string> WithoutAirportFixes(IEnumerable<string> fixes, string airport)
    {
        var normalizedAirport = NormalizeAirport(airport);
        return fixes.Distinct().Where(f => !f.StartsWith("RW") && !f.EndsWith(normalizedAirport)).ToList();
    }

    /// <summary>
    /// CIFP ids a SID or STAR name can stand for: <c>SCOLA ONE (RNAV)</c> → <c>SCOLA1</c>, and
    /// <c>BIG SUR THREE</c> → <c>BIGSUR3</c> or <c>BSR3</c>, since CIFP files a procedure named
    /// after a navaid under the navaid's identifier.
    /// </summary>
    private async Task<List<string>> GetSidStarIdCandidates(string procedureName, CancellationToken ct)
    {
        var name = RnavSuffixRegex().Replace(procedureName.ToUpperInvariant().Trim(), "");
        var match = ProcedureNameRegex().Match(name);
        if (!match.Success)
        {
            return [name];
        }

        var baseName = match.Groups["name"].Value;
        var number = match.Groups["digit"].Success
            ? match.Groups["digit"].Value
            : NumberWords[match.Groups["word"].Value];
        var navaidIds = await nasrDataService.GetNavaidIdsByName(baseName, ct);
        return navaidIds
            .Prepend(baseName.Replace(" ", ""))
            .Select(id => $"{id}{number}")
            .Distinct()
            .ToList();
    }

    public async Task<List<string>> GetStarNamesForAirport(
        string airport, CancellationToken ct = default)
    {
        var cacheKey = $"CifpStarNames:{NormalizeAirport(airport)}";
        if (cache.TryGetValue<List<string>>(cacheKey, out var cached) && cached is not null)
        {
            return cached;
        }

        var lines = await GetCifpLinesForAirport(airport, ct);
        if (lines is null)
        {
            return [];
        }

        var names = lines
            .Select(line => ParseRouteRecord(line, 'E'))
            .OfType<RouteRecord>()
            .Select(r => BaseProcedureId(r.ProcedureId))
            .Distinct()
            .Order()
            .ToList();

        cache.Set(cacheKey, names, CycleEnd());
        return names;
    }

    /// <summary>
    /// Ids of every procedure a query can mean, e.g. <c>ILS 17R</c> at RNO → I17RY and I17RZ.
    /// Mirrors <c>cifp.py:find_matching_procedures</c>.
    /// </summary>
    public async Task<List<string>> FindProcedureIds(
        string airport, string query, CancellationToken ct = default)
    {
        query = RnavSuffixRegex().Replace(query.ToUpperInvariant().Trim(), "");
        var ids = await GetProcedureIds(airport, ct);

        var approach = ApproachPatternRegex().Match(query);
        if (approach.Success)
        {
            // "17" means every side of 17, "17R" only that one; CIFP pads "4L" to "04L".
            var runway = approach.Groups["rwy"].Value;
            runway = runway.PadLeft(char.IsDigit(runway[^1]) ? 2 : 3, '0');
            var variant = approach.Groups["pre"].Success ? approach.Groups["pre"].Value : approach.Groups["post"].Value;
            // Runways without a side are filed with a dash before the variant: "H12-Z".
            return ids
                .Where(id => ApproachTypeCodes[approach.Groups["type"].Value].Contains(id[0]))
                .Where(id => ParseRunwayFromApproachId(id)?.StartsWith(runway, StringComparison.Ordinal) ?? false)
                .Where(id => variant.Length == 0 || id.EndsWith(variant, StringComparison.Ordinal))
                .ToList();
        }

        var candidates = await GetSidStarIdCandidates(query, ct);
        return ids.Where(id => candidates.Any(c => id.StartsWith(c, StringComparison.Ordinal))).ToList();
    }

    /// <summary>Ids of all SIDs, STARs and approaches at an airport.</summary>
    public async Task<List<string>> GetProcedureIds(string airport, CancellationToken ct = default)
    {
        var lines = await GetCifpLinesForAirport(airport, ct);
        return lines is null
            ? []
            : lines
                .Where(IsProcedureLine)
                .Select(ProcedureIdOf)
                .Where(id => id.Length > 0)
                .Distinct()
                .Order(StringComparer.Ordinal)
                .ToList();
    }

    /// <summary>Loads one procedure by its exact id, as <see cref="FindProcedureIds"/> returns it.</summary>
    public async Task<CifpProcedureDetail?> GetProcedureDetail(
        string airport, string procedureId, CancellationToken ct = default)
    {
        var lines = await GetCifpLinesForAirport(airport, ct);
        var procedureLines = lines?.Where(l => IsProcedureLine(l) && ProcedureIdOf(l) == procedureId).ToList();
        if (procedureLines is not { Count: > 0 })
        {
            return null;
        }

        var type = ProcedureTypeOf(procedureLines[0][12]);
        var legs = procedureLines.Select(ParseProcedureLeg).OfType<CifpLeg>().OrderBy(l => l.Sequence).ToList();

        var common = legs.Where(l => l.Transition is CommonRoute or "ALL").ToList();
        var missedApproachPoint = common.FindIndex(l => l.IsMissedApproachPoint);
        if (type == CifpProcedureType.Approach && missedApproachPoint >= 0)
        {
            common = common[..(missedApproachPoint + 1)];
        }

        return new CifpProcedureDetail(
            NormalizeAirport(airport), procedureId, type, common,
            GroupByTransition(legs.Where(l => IsEnrouteTransition(l.Transition))),
            GroupByTransition(legs.Where(l => l.Transition.StartsWith("RW"))));
    }

    private static SortedDictionary<string, List<CifpLeg>> GroupByTransition(IEnumerable<CifpLeg> legs) =>
        new(legs.GroupBy(l => l.Transition).ToDictionary(g => g.Key, g => g.ToList()), StringComparer.Ordinal);

    private static bool IsProcedureLine(string line) => line.Length > 19 && line[12] is 'D' or 'E' or 'F';

    private static CifpProcedureType ProcedureTypeOf(char subsection) => subsection switch
    {
        'D' => CifpProcedureType.SID,
        'E' => CifpProcedureType.STAR,
        _ => CifpProcedureType.Approach
    };

    private static string ProcedureIdOf(string line)
    {
        var id = line[13..19].Trim();
        return line[12] == 'F' ? id : BaseProcedureId(id);
    }

    /// <summary>Drops the leg index CIFP can append to a SID or STAR id: <c>CNDEL54</c> → <c>CNDEL5</c>.</summary>
    private static string BaseProcedureId(string rawId) =>
        SidStarBaseIdRegex().Match(rawId) is { Success: true } match ? match.Groups[1].Value : rawId;

    /// <summary>Coordinates of an airport or of a terminal or enroute fix; null when CIFP has none.</summary>
    public async Task<CifpPoint?> GetPoint(string ident, CancellationToken ct = default)
    {
        var points = await GetPoints(ct);
        ident = ident.ToUpperInvariant().Trim();
        return points.GetValueOrDefault((CifpPointType.Airport, NormalizeAirport(ident)))
               ?? points.GetValueOrDefault((CifpPointType.Fix, ident));
    }

    private async Task<Dictionary<(CifpPointType, string), CifpPoint>> GetPoints(CancellationToken ct)
    {
        if (cache.TryGetValue<Dictionary<(CifpPointType, string), CifpPoint>>(PointsCacheKey, out var cached)
            && cached is not null)
        {
            return cached;
        }

        var points = new Dictionary<(CifpPointType, string), CifpPoint>();
        var enroute = new Dictionary<(CifpPointType, string), CifpPoint>();
        var text = await GetCifpText(ct);
        if (text is null)
        {
            return points;
        }

        foreach (var line in text.AsSpan().EnumerateLines())
        {
            if (line.Length < 51) continue;

            var isTerminal = line.StartsWith("SUSAP ");
            if (isTerminal && line[12] == 'A' && ParsePoint(line, CifpPointType.Airport) is { } airport)
            {
                points.TryAdd((CifpPointType.Airport, NormalizeAirport(line[6..10].ToString())), airport);
            }
            else if (isTerminal && line[12] == 'C' && ParsePoint(line, CifpPointType.Fix) is { } terminalFix)
            {
                points.TryAdd((CifpPointType.Fix, line[13..18].Trim().ToString()), terminalFix);
            }
            else if (line.StartsWith("SUSAEA") && ParsePoint(line, CifpPointType.Fix) is { } enrouteFix)
            {
                enroute.TryAdd((CifpPointType.Fix, line[13..18].Trim().ToString()), enrouteFix);
            }
        }

        foreach (var (key, point) in enroute)
        {
            points.TryAdd(key, point);
        }

        cache.Set(PointsCacheKey, points, CycleEnd());
        return points;
    }

    /// <summary>
    /// Fixes after which an airway stops and resumes elsewhere: CIFP marks V108 at CROIT, so
    /// it has no leg from there to OAKEY. The airway's last fix is marked too.
    /// </summary>
    public async Task<IReadOnlySet<string>> GetAirwaySegmentEnds(string airwayId, CancellationToken ct = default)
    {
        if (!cache.TryGetValue<Dictionary<string, HashSet<string>>>(AirwaySegmentEndsCacheKey, out var ends)
            || ends is null)
        {
            ends = new Dictionary<string, HashSet<string>>(StringComparer.OrdinalIgnoreCase);
            var text = await GetCifpText(ct);
            if (text is null)
            {
                return new HashSet<string>();
            }

            foreach (var line in text.AsSpan().EnumerateLines())
            {
                if (line.Length <= 40 || !line.StartsWith("SUSAER") || line[40] != 'E') continue;

                var id = line[13..18].Trim().ToString();
                if (!ends.TryGetValue(id, out var fixes))
                {
                    ends[id] = fixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                }
                fixes.Add(line[29..34].Trim().ToString());
            }

            cache.Set(AirwaySegmentEndsCacheKey, ends, CycleEnd());
        }

        return ends.GetValueOrDefault(airwayId) ?? [];
    }

    // Latitude N/S DDMMSSss at 32, longitude E/W DDDMMSSss at 41 (seconds in hundredths).
    private static CifpPoint? ParsePoint(ReadOnlySpan<char> line, CifpPointType type)
    {
        var lat = ParseCoordinate(line[32..41], 2, 'N', 'S');
        var lon = ParseCoordinate(line[41..51], 3, 'E', 'W');
        return lat is null || lon is null ? null : new CifpPoint(type, lat.Value, lon.Value);
    }

    private static double? ParseCoordinate(ReadOnlySpan<char> field, int degreeDigits, char positive, char negative)
    {
        if (field[0] != positive && field[0] != negative) return null;
        if (!int.TryParse(field[1..(1 + degreeDigits)], out var degrees)
            || !int.TryParse(field[(1 + degreeDigits)..(3 + degreeDigits)], out var minutes)
            || !int.TryParse(field[(3 + degreeDigits)..], out var hundredths))
        {
            return null;
        }

        var value = degrees + minutes / 60.0 + hundredths / 100.0 / 3600.0;
        return field[0] == negative ? -value : value;
    }

    /// <summary>
    /// Scans the full CIFP text for every procedure whose leg list contains the
    /// given fix identifier, optionally filtered by airport (FAA or 4-letter
    /// ICAO) and/or procedure type. Deduplicates by
    /// <c>(airport, base procedure id, type)</c> so a procedure with multiple
    /// legs on the fix appears once. Mirrors <c>cifp.py:find_fix_uses</c>.
    /// </summary>
    public async Task<IReadOnlyList<CifpFixUsage>> FindProceduresUsingFix(
        string fixId,
        string? airportFilter = null,
        CifpProcedureType? typeFilter = null,
        CancellationToken ct = default)
    {
        var cifpText = await GetCifpText(ct);
        if (cifpText is null)
        {
            return [];
        }

        var fixUpper = fixId.ToUpperInvariant().Trim();
        if (string.IsNullOrEmpty(fixUpper))
        {
            return [];
        }

        string? airportLinePrefix = null;
        if (!string.IsNullOrEmpty(airportFilter))
        {
            var apt = airportFilter.ToUpperInvariant().TrimStart('K');
            airportLinePrefix = $"SUSAP K{apt}";
        }

        char? filterChar = typeFilter switch
        {
            CifpProcedureType.SID => 'D',
            CifpProcedureType.STAR => 'E',
            CifpProcedureType.Approach => 'F',
            _ => null
        };

        var results = new List<CifpFixUsage>();
        var seen = new HashSet<(string, string, CifpProcedureType)>();

        using var reader = new StringReader(cifpText);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.Length < 35) continue;
            if (!line.StartsWith("SUSAP", StringComparison.Ordinal)) continue;
            if (airportLinePrefix is not null
                && !line.StartsWith(airportLinePrefix, StringComparison.Ordinal))
            {
                continue;
            }

            var sub = line[12];
            CifpProcedureType procType;
            switch (sub)
            {
                case 'D': procType = CifpProcedureType.SID; break;
                case 'E': procType = CifpProcedureType.STAR; break;
                case 'F': procType = CifpProcedureType.Approach; break;
                default: continue;
            }

            if (filterChar is not null && sub != filterChar.Value) continue;

            // Fix identifier is at line[29..34] (5 chars, may be padded).
            var lineFix = line[29..34].Trim();
            if (!lineFix.Equals(fixUpper, StringComparison.Ordinal)) continue;

            // Airport code is at line[6..10] — 4 chars of ICAO, strip the K for
            // mainland US records so callers see 3-letter FAA codes.
            var airport = line[6..10].Trim().TrimStart('K');
            if (string.IsNullOrEmpty(airport)) continue;

            // Procedure ID is at line[13..19] (6 chars).
            var rawProcId = line[13..19].Trim();
            if (string.IsNullOrEmpty(rawProcId)) continue;

            var baseId = ProcedureIdOf(line);

            var key = (airport, baseId, procType);
            if (seen.Add(key))
            {
                results.Add(new CifpFixUsage(airport, baseId, procType));
            }
        }

        return results
            .OrderBy(r => r.Airport, StringComparer.Ordinal)
            .ThenBy(r => r.ProcedureId, StringComparer.Ordinal)
            .ToList();
    }

    [GeneratedRegex(@"^([A-Z]+\d)")]
    private static partial Regex SidStarBaseIdRegex();

    public async Task<Dictionary<string, CifpApproach>> GetApproachesForAirport(
        string airport, CancellationToken ct = default)
    {
        var cacheKey = $"CifpApproaches:{NormalizeAirport(airport)}";
        if (cache.TryGetValue<Dictionary<string, CifpApproach>>(cacheKey, out var cached) && cached is not null)
        {
            return cached;
        }

        var lines = await GetCifpLinesForAirport(airport, ct);
        if (lines is null)
        {
            return new Dictionary<string, CifpApproach>();
        }

        var normalizedAirport = NormalizeAirport(airport);
        var approaches = new Dictionary<string, CifpApproach>();

        foreach (var line in lines)
        {
            var fix = ParseApproachRecord(line);
            if (fix is null)
            {
                continue;
            }

            if (!approaches.TryGetValue(fix.ApproachId, out var approach))
            {
                approach = new CifpApproach(
                    normalizedAirport,
                    fix.ApproachId,
                    ParseRunwayFromApproachId(fix.ApproachId) ?? "")
                {
                    Fixes = []
                };
                approaches[fix.ApproachId] = approach;
            }

            approach.Fixes.Add(fix);
        }

        cache.Set(cacheKey, approaches, CycleEnd());
        return approaches;
    }

    private async Task<List<string>?> GetCifpLinesForAirport(
        string airport, CancellationToken ct)
    {
        var normalizedAirport = NormalizeAirport(airport);
        var linesCacheKey = $"CifpLines:{normalizedAirport}";

        if (cache.TryGetValue<List<string>>(linesCacheKey, out var cachedLines) && cachedLines is not null)
        {
            return cachedLines;
        }

        var cifpText = await GetCifpText(ct);
        if (cifpText is null)
        {
            return null;
        }

        var searchPrefix = $"SUSAP K{normalizedAirport}";
        var lines = new List<string>();

        using var reader = new StringReader(cifpText);
        while (await reader.ReadLineAsync(ct) is { } line)
        {
            if (line.StartsWith(searchPrefix))
            {
                lines.Add(line);
            }
        }

        cache.Set(linesCacheKey, lines, CycleEnd());
        return lines;
    }

    private async Task<string?> GetCifpText(CancellationToken ct)
    {
        if (cache.TryGetValue<string>(CifpZipCacheKey, out var cachedText) && cachedText is not null)
        {
            return cachedText;
        }

        var url = AiracCycleHelper.GetCifpUrl();
        logger.LogInformation("Downloading CIFP data from {Url}", url);

        try
        {
            var client = httpClientFactory.CreateClient();
            client.Timeout = TimeSpan.FromSeconds(120);
            var zipBytes = await client.GetByteArrayAsync(url, ct);

            using var zipStream = new MemoryStream(zipBytes);
            using var archive = new ZipArchive(zipStream, ZipArchiveMode.Read);

            var cifpEntry = archive.Entries.FirstOrDefault(e => e.Name.StartsWith("FAACIFP"));
            if (cifpEntry is null)
            {
                logger.LogWarning("FAACIFP file not found in zip archive");
                return null;
            }

            using var entryStream = cifpEntry.Open();
            using var reader = new StreamReader(entryStream, System.Text.Encoding.Latin1);
            var text = await reader.ReadToEndAsync(ct);

            cache.Set(CifpZipCacheKey, text, CycleEnd());

            logger.LogInformation("CIFP data cached ({Length} chars)", text.Length);
            return text;
        }
        catch (HttpRequestException ex)
        {
            logger.LogWarning(ex, "Failed to download CIFP data from {Url}", url);
            return null;
        }
    }

    /// <summary>Everything read from CIFP expires with the AIRAC cycle it came from.</summary>
    private static DateTimeOffset CycleEnd() => DateTimeOffset.UtcNow.Add(AiracCycleHelper.TimeUntilNextCycle());

    private static string NormalizeAirport(string airport)
    {
        airport = airport.ToUpperInvariant().Trim();
        if (airport.Length == 4 && airport.StartsWith('K'))
        {
            return airport[1..];
        }

        return airport;
    }

    private sealed record RouteRecord(string ProcedureId, string Transition, string FixId, int Sequence);

    private static RouteRecord? ParseRouteRecord(string line, char subsection)
    {
        if (line.Length < 35 || line[12] != subsection)
        {
            return null;
        }

        var procedureId = line[13..19].Trim();
        var fixId = line[29..34].Trim();
        if (procedureId.Length == 0 || fixId.Length == 0)
        {
            return null;
        }

        return new RouteRecord(procedureId, line[20..25].Trim(), fixId, ParseSequence(line));
    }

    private static int ParseSequence(string line) =>
        int.TryParse(line[26..29], out var sequence) ? sequence : 0;

    private static CifpApproachFix? ParseApproachRecord(string line)
    {
        if (line.Length < 50 || !line.StartsWith("SUSAP"))
        {
            return null;
        }

        if (line[12] != 'F')
        {
            return null;
        }

        var approachId = line[13..19].Trim();
        var routeType = line.Length > 19 ? line[19] : ' ';
        var transition = line[20..25].Trim();
        var sequenceStr = line[26..29].Trim();
        var fixIdentifier = line[29..34].Trim();

        if (string.IsNullOrEmpty(fixIdentifier))
        {
            return null;
        }

        var waypointDesc = line.Length > 42 ? line[42] : ' ';
        var roleStr = WaypointDescCodes.GetValueOrDefault(waypointDesc, "");
        var role = roleStr switch
        {
            "IAF" => FixRole.IAF,
            "IF" => FixRole.IF,
            "FAF" => FixRole.FAF,
            _ => FixRole.None
        };

        if (!int.TryParse(sequenceStr, out var sequence))
        {
            sequence = 0;
        }

        if (routeType != 'A')
        {
            transition = "";
        }

        return new CifpApproachFix(approachId, transition, fixIdentifier, role, sequence);
    }

    private static string? ParseRunwayFromApproachId(string approachId)
    {
        if (approachId.Length < 2)
        {
            return null;
        }

        var rest = approachId[1..];
        var match = RunwayRegex().Match(rest);
        return match.Success ? match.Groups[1].Value : null;
    }

    // ARINC 424 column positions (0-indexed):
    // 12       subsection ('D'=SID, 'E'=STAR, 'F'=Approach)
    // 13-19    procedure ID
    // 19       route type
    // 20-25    transition
    // 26-29    sequence number
    // 29-34    fix identifier
    // 38       continuation record number ('0' or '1' = primary record)
    // 42       waypoint description, fourth character (fix role)
    // 47-49    path terminator
    // 82       altitude description
    // 84-89    altitude 1
    // 89-94    altitude 2
    // 99-102   speed limit
    // 117      speed limit description
    private static CifpLeg? ParseProcedureLeg(string line)
    {
        if (line.Length < 118 || line[38] is not ('0' or '1'))
            return null;

        var fixId = line[29..34].Trim();
        if (fixId.Length == 0 || string.IsNullOrWhiteSpace(line[47..49]))
            return null;

        var role = WaypointDescCodes.GetValueOrDefault(line[42], "");
        return new CifpLeg(
            fixId,
            IsTransitionLeg(line[12], line[19]) ? line[20..25].Trim() : CommonRoute,
            ParseSequence(line),
            FormatAltitude(line[82], ParseAltitude(line[84..89]), ParseAltitude(line[89..94])),
            FormatSpeed(line[117], line[99..102]),
            role switch
            {
                "IAF" => FixRole.IAF,
                "IF" => FixRole.IF,
                "FAF" => FixRole.FAF,
                _ => FixRole.None
            },
            role == "MAHP");
    }

    /// <summary>Whether a leg's route type (ARINC 424 §5.7) makes its transition name meaningful.</summary>
    private static bool IsTransitionLeg(char subsection, char routeType) => subsection switch
    {
        'F' => routeType == 'A',
        'D' => routeType is >= '1' and <= '6' or 'T' or 'V',
        _ => routeType is >= '1' and <= '6'
    };

    private static int? ParseAltitude(string field)
    {
        field = field.Trim();
        if (field.StartsWith("FL", StringComparison.Ordinal))
        {
            return int.TryParse(field[2..], out var flightLevel) ? flightLevel * 100 : null;
        }
        return int.TryParse(field, out var feet) && feet > 0 ? feet : null;
    }

    /// <summary>
    /// Formats the first altitude of a leg. H, J and V also mean "at or above": they mark
    /// the final approach fix, the glide slope intercept and a step-down fix, and carry the
    /// glide path's own altitude in the second field.
    /// </summary>
    private static string FormatAltitude(char description, int? altitude1, int? altitude2)
    {
        if (altitude1 is null) return "";

        var first = AltitudeText(altitude1.Value);
        return description switch
        {
            '+' or 'H' or 'J' or 'V' => $"{first}A",
            '-' => $"{first}B",
            'B' when altitude2.HasValue => $"{first}-{AltitudeText(altitude2.Value)}",
            'G' => $"{first}(GS)",
            _ => first
        };
    }

    private static string AltitudeText(int feet) => feet >= 18000 ? $"FL{feet / 100}" : $"{feet}";

    private static string FormatSpeed(char description, string field) =>
        int.TryParse(field, out var speed) && speed > 0
            ? $"{speed}K{(description is '+' or '-' ? description.ToString() : "")}"
            : "";

    private static readonly Dictionary<string, string> NumberWords = new()
    {
        ["ONE"] = "1", ["TWO"] = "2", ["THREE"] = "3", ["FOUR"] = "4", ["FIVE"] = "5",
        ["SIX"] = "6", ["SEVEN"] = "7", ["EIGHT"] = "8", ["NINE"] = "9",
    };

    [GeneratedRegex(@"\s*\(RNAV\)$")]
    private static partial Regex RnavSuffixRegex();

    [GeneratedRegex(@"^(?<name>[A-Z][A-Z ]*?)(?:\s*(?<digit>\d)|\s+(?<word>ONE|TWO|THREE|FOUR|FIVE|SIX|SEVEN|EIGHT|NINE))$")]
    private static partial Regex ProcedureNameRegex();

    [GeneratedRegex(@"^(\d{1,2}[LRC]?)")]
    private static partial Regex RunwayRegex();

    [GeneratedRegex(@"^(?<type>ILS|LOC|VOR|RNAV|RNP|GPS|GLS|NDB|LDA|SDF|TACAN)\s*(?:(?<pre>[U-Z])\s+)?(?:OR\s+\w+\s+)?(?:RWY\s*)?(?<rwy>\d{1,2}[LRC]?)\s*(?<post>[A-Z])?$")]
    private static partial Regex ApproachPatternRegex();
}
