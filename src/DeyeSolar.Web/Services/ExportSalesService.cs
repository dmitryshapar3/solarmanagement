using SolarManagement.Inverters.Contracts;
using System.Security.Cryptography;
using System.Text;
using DeyeSolar.Infrastructure.Settlement;
using DeyeSolar.Domain.Interfaces;
using DeyeSolar.Domain.Models;
using DeyeSolar.Domain.Options;
using DeyeSolar.Domain.Services;
using Microsoft.Extensions.Options;

namespace DeyeSolar.Web.Services;

public sealed class ExportSalesService(IExportReadingStore readings, IExportGridHistorySource history,
    IExportPriceStore priceStore, IExportPriceSource prices, IOptionsMonitor<SolarSalesOptions> options,
    IOptionsMonitor<InverterConnectionOptions> devices, TimeProvider clock, ILogger<ExportSalesService> logger,
    IOptionsMonitor<GridPurchaseOptions>? reporting = null) : IExportSalesService
{
    private const int PriceWindowDays = 7;
    internal const string MeasurementGaps = "There are gaps in the measurements. Totals include only complete hours with data.";
    private const int MaximumPriceWindowsPerRequest = 4;
    private readonly SemaphoreSlim _historyGate = new(1, 1);
    private readonly SemaphoreSlim _priceGate = new(1, 1);
    private readonly Dictionary<DateTimeOffset, DateTimeOffset> _priceAttempts = new();
    private readonly Dictionary<(string Device, DateTimeOffset Start), DateTimeOffset> _historyAttempts = new();
    private DateTimeOffset _feedRetryAfter;
    private DateTimeOffset _pseRetryAfter;
    private string? _lastPseError;
    private string? _lastPriceSource;
    private string? _lastFeedError;

    public async Task<ExportSalesResult> ReadAsync(ExportSalesRequest request, CancellationToken ct)
        => await ReadCoreAsync(request, ct, false);

    public async Task<ExportSalesResult> ReadDetailsAsync(ExportSalesRequest request, CancellationToken ct)
        => await ReadCoreAsync(request, ct, true);

    public async Task<ExportSalesResult> RecheckPricesAsync(ExportSalesRequest request, CancellationToken ct)
        => await ReadCoreAsync(request, ct, true, true);

    public Task<ExportSalesResult> ReadBalanceSourceAsync(ExportSalesRequest request, CancellationToken ct)
        => ReadCoreAsync(request, ct, true, includePreContractGrid: true);

    private async Task<ExportSalesResult> ReadCoreAsync(ExportSalesRequest request, CancellationToken ct, bool details,
        bool recheckPrices = false, bool includePreContractGrid = false)
    {
        var now = clock.GetUtcNow();
        var config = CaptureOptions();
        config.Validate();
        var pricing = ExportPriceConfiguration.Capture(config);
        var (priceIdentity, feedKey) = PriceIdentity(pricing);
        var reportingMonthStartDay = reporting?.CurrentValue.GetReportingMonthStartDay() ?? 1;
        var saleRange = ExportSalesRange.Create(request, config, now, reportingMonthStartDay: reportingMonthStartDay);
        var range = includePreContractGrid
            ? ExportSalesRange.Create(request, config, now, includePreContractGrid: true, reportingMonthStartDay: reportingMonthStartDay) : saleRange;
        bool SaleEligible(ExportSaleHour hour) => hour.Start >= saleRange.DataStart;
        IReadOnlyList<ExportSaleHour> MaskPreContractSales(IReadOnlyList<ExportSaleHour> hours) => !includePreContractGrid
            ? hours : hours.Select(hour => SaleEligible(hour) ? hour : hour with
            { CreditedExportKwh = null, EnergyValuePln = null, AveragePricePlnPerKwh = null, MarketAveragePricePlnPerKwh = null }).ToArray();
        var utc = now.UtcDateTime;
        var currentStart = new DateTimeOffset(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
        var includesCurrent = currentStart >= range.DataStart && currentStart >= range.Start
            && currentStart < range.End && now > currentStart;
        ExportSaleProgress? Current(IReadOnlyList<ExportGridSample> samples, IReadOnlyList<ExportPriceInterval> knownPrices)
        {
            if (!includesCurrent) return null;
            var through = samples.Where(sample => sample.Timestamp > currentStart && sample.Timestamp <= now)
                .Select(sample => (DateTimeOffset?)sample.Timestamp).Max();
            return through.HasValue
                ? ExportSalesCalculator.CalculateProgress(currentStart, through.Value,
                    samples.Where(sample => sample.Timestamp >= currentStart.AddMinutes(-10)
                        && sample.Timestamp <= through.Value).ToArray(), knownPrices, config.PayNegativePrices)
                : new(currentStart, null, null, null, null, null, 0);
        }
        ExportSalesResult Result(IReadOnlyList<ExportSaleHour> hours, string? dataError = null, string? priceError = null,
            ExportSaleProgress? current = null)
        {
            if (hours.Count == 0 && range.DataStart < range.DataEnd)
                hours = Calculate(range.DataStart, range.DataEnd, [], [], config.PayNegativePrices);
            hours = MaskPreContractSales(hours);
            var salesHours = includePreContractGrid ? hours.Where(SaleEligible).ToArray() : hours;
            var buckets = ExportSalesRange.Buckets(request, range.Start, range.End, config.TimeZoneId)
                .Select(bucket => ExportSalesCalculator.Aggregate(bucket.Start, bucket.End, salesHours)).ToArray();
            var total = ExportSalesCalculator.Aggregate(range.Start, range.End, salesHours);
            return new(request, range.Today, config.ContractStartDate, config.TimeZoneId, range.Start, range.End, buckets,
                total.ExportKwh, total.CreditedExportKwh, total.EnergyValuePln, total.EstimatedDepositPln,
                total.ExpectedHours, total.ObservedHours, total.ValuedHours, dataError, priceError,
                currentStart >= saleRange.DataStart ? current ?? Current([], []) : null, now)
            {
                PriceSource = pricing.Source,
                Hours = details ? hours : null,
                PriceAvailableHours = hours.Count(h => h.MarketAveragePricePlnPerKwh.HasValue),
                MissingPriceHours = details ? hours.Where(h => SaleEligible(h) && !h.MarketAveragePricePlnPerKwh.HasValue).Select(h => h.Start).ToArray() : null
            };
        }
        bool PricingChanged() => !Matches(config);
        if (range.DataEnd <= range.DataStart && !includesCurrent) return Result([]);

        // Start fetching market data before any inverter network work. The PSE store is shared and
        // does not depend on selected inverter, data availability, or positive export hours.
        var priceEnd = includesCurrent ? currentStart.AddHours(1) : range.DataEnd;
        InverterRefreshIdentity? sourceIdentity = InverterRefreshIdentity.Capture(devices.CurrentValue);
        var priceTask = priceEnd <= saleRange.DataStart
            ? Task.FromResult<(IReadOnlyList<ExportPriceInterval>, string?)>(([], null))
            : ReadPricesAsync(pricing, priceIdentity, feedKey, saleRange.DataStart, priceEnd,
                now, recheckPrices, PricingChanged, ct);
        bool Changed() => PricingChanged() || sourceIdentity is { } selected && !selected.Matches(devices.CurrentValue);
        async Task<(IReadOnlyList<ExportGridSample> Samples, string? Error)> Grid()
        {
            if (!recheckPrices && history is IInverterSelectionRefresher selection)
            {
                try { await selection.RefreshSelectionAsync(ct); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("Sales inverter selection unavailable ({ErrorType})", ex.GetType().Name);
                    // An already selected device still has a durable cache we can use.
                }
                sourceIdentity = InverterRefreshIdentity.Capture(devices.CurrentValue);
            }
            return await ReadGridAsync(devices.CurrentValue.DeviceKey, range.DataStart, range.DataEnd, now,
                currentStart, includesCurrent, recheckPrices, Changed, ct);
        }
        var gridTask = Grid();
        await Task.WhenAll(priceTask, gridTask);

        var (samples, dataError) = await gridTask;
        var (storedPrices, priceError) = await priceTask;
        ct.ThrowIfCancellationRequested();
        if (Changed() || dataError == SettingsChanged || priceError == SettingsChanged) return Result([], SettingsChanged);
        var hours = Calculate(range.DataStart, range.DataEnd, samples, storedPrices, config.PayNegativePrices);
        var current = Current(samples, storedPrices);
        if (hours.Any(hour => !hour.ExportKwh.HasValue) && dataError is null)
            dataError = MeasurementGaps;
        if (hours.Any(hour => SaleEligible(hour) && !hour.MarketAveragePricePlnPerKwh.HasValue) && priceError is null)
            priceError = "Some completed hours are missing prices in SmartSolar. Positive export in those hours cannot be valued.";
        return Result(hours, dataError, priceError, current);
    }

    private SolarSalesOptions CaptureOptions()
    {
        var config = options.CurrentValue;
        return new()
        {
            ContractStartDate = config.ContractStartDate, TimeZoneId = config.TimeZoneId,
            PayNegativePrices = config.PayNegativePrices, PriceSource = config.PriceSource,
            ManualPricePlnPerKwh = config.ManualPricePlnPerKwh, PriceFeedUrl = config.PriceFeedUrl
        };
    }

    private bool Matches(SolarSalesOptions expected)
    {
        var current = options.CurrentValue;
        return (expected.ContractStartDate, expected.TimeZoneId, expected.PayNegativePrices, expected.PriceSource,
            expected.ManualPricePlnPerKwh, expected.PriceFeedUrl) ==
            (current.ContractStartDate, current.TimeZoneId, current.PayNegativePrices, current.PriceSource,
            current.ManualPricePlnPerKwh, current.PriceFeedUrl);
    }

    private static (string Identity, string FeedKey) PriceIdentity(ExportPriceConfiguration pricing)
    {
        var feedKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(pricing.FeedUrl))).ToLowerInvariant();
        return (pricing.Source + ":" + feedKey + ":" + pricing.ManualPricePlnPerKwh.ToString(System.Globalization.CultureInfo.InvariantCulture), feedKey);
    }

    internal async Task<bool> RecoverPricesAsync(DateOnly from, DateOnly through, CancellationToken ct)
    {
        var config = CaptureOptions();
        if (config.PriceSource == "manual") return true;
        var now = clock.GetUtcNow();
        var range = ExportSalesRange.Create(new(ExportSalesPeriod.Custom, from, from, through), config, now);
        var pricing = ExportPriceConfiguration.Capture(config);
        var (identity, feedKey) = PriceIdentity(pricing);
        var current = now.AddTicks(-(now.UtcTicks % TimeSpan.TicksPerHour));
        var end = range.End > current && range.DataStart <= current ? current.AddHours(1) : range.DataEnd;
        if (end <= range.DataStart) return true;
        var (_, error) = await ReadPricesAsync(pricing, identity, feedKey, range.DataStart, end, now, false, () => !Matches(config), ct);
        return error is null;
    }

    internal async Task<bool> RecoverGridAsync(DateOnly from, DateOnly through, CancellationToken ct)
    {
        var config = CaptureOptions();
        if (history is IInverterSelectionRefresher selection) await selection.RefreshSelectionAsync(ct);
        var identity = InverterRefreshIdentity.Capture(devices.CurrentValue);
        if (string.IsNullOrWhiteSpace(identity.DeviceKey)) return true;
        var now = clock.GetUtcNow();
        var range = ExportSalesRange.Create(new(ExportSalesPeriod.Custom, from, from, through), config, now);
        var current = now.AddTicks(-(now.UtcTicks % TimeSpan.TicksPerHour));
        var includesCurrent = current >= range.DataStart && current < range.End && now > current;
        if (range.DataEnd <= range.DataStart && !includesCurrent) return true;
        var (_, error) = await ReadGridAsync(identity.DeviceKey, range.DataStart, range.DataEnd, now, current, includesCurrent,
            false, () => !Matches(config) || !identity.Matches(devices.CurrentValue), ct);
        return error is null;
    }

    private const string SettingsChanged = "Installation settings changed. Refresh the page.";

    private async Task<(IReadOnlyList<ExportGridSample> Samples, string? Error)> ReadGridAsync(string device,
        DateTimeOffset dataStart, DateTimeOffset dataEnd, DateTimeOffset now, DateTimeOffset currentStart,
        bool includesCurrent, bool skipBackfill, Func<bool> Changed, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(device)) return ([], "Select an inverter in Settings.");
        var margin = ExportSalesCalculator.MaximumSampleGap;
        var from = dataStart - margin;
        var through = includesCurrent || dataEnd + margin >= now ? now : dataEnd + margin;
        // SQL uses an exclusive end; admit an observation exactly at the captured time, never a future one.
        var readThrough = through == now ? through.AddTicks(1) : through;
        async Task<IReadOnlyList<ExportGridSample>> ReadSamples() =>
            (await readings.ReadAsync(device, from, readThrough, ct)).Where(sample => sample.Timestamp <= now).ToArray();
        // An explicit price recheck reads the available grid snapshot and never queues behind Deye cloud backfill.
        if (skipBackfill)
        {
            try { return (await ReadSamples(), null); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Sales readings unavailable ({ErrorType})", ex.GetType().Name);
                return ([], "Inverter history is unavailable. Refresh the page to try again.");
            }
        }
        await _historyGate.WaitAsync(ct);
        try
        {
            if (Changed()) return ([], SettingsChanged);
            IReadOnlyList<ExportGridSample> samples;
            try { samples = await ReadSamples(); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Sales readings unavailable ({ErrorType})", ex.GetType().Name);
                return ([], "Inverter history is unavailable. Refresh the page to try again.");
            }
            var throughCurrent = samples.Where(sample => sample.Timestamp > currentStart)
                .Select(sample => (DateTimeOffset?)sample.Timestamp).Max();
            var refreshCurrent = includesCurrent && (throughCurrent is not { } latest || latest < now.AddMinutes(-10)
                || !ExportSalesCalculator.CalculateProgress(currentStart, latest,
                    samples.Where(sample => sample.Timestamp >= currentStart.AddMinutes(-10)).ToArray(), [], false).ExportKwh.HasValue);
            // Only fill actual breaks in time coverage. An overlapping archive can have a
            // different cadence or corrected watts. Neither may reprice a covered interval.
            var neededEnd = refreshCurrent ? now : dataEnd;
            var gaps = new List<(DateTimeOffset Left, DateTimeOffset Right)>();
            var known = samples.Select(sample => sample.Timestamp).ToHashSet();
            DateTimeOffset? previous = null;
            foreach (var at in known.Order())
            {
                if (previous is null)
                {
                    if (at > dataStart) gaps.Add((from, at));
                }
                else if (at - previous.Value > margin && at > dataStart && previous < neededEnd)
                    gaps.Add((previous.Value, at));
                previous = at;
            }
            if (previous is null || previous < neededEnd) gaps.Add((previous ?? from, through));
            var windows = new List<(DateTimeOffset Start, DateTimeOffset End)>();
            for (var cursor = from; cursor < through; cursor = cursor.AddHours(6))
            {
                var end = cursor.AddHours(6) < through ? cursor.AddHours(6) : through;
                if (gaps.Any(gap => gap.Left < end && gap.Right > cursor))
                    windows.Add((cursor, end));
            }
            // Keep live data fresh, then advance unseen history before retrying older incomplete batches.
            var pending = windows
                .OrderByDescending(window => refreshCurrent && window.Start <= currentStart && currentStart < window.End)
                .ThenBy(window => _historyAttempts.GetValueOrDefault((device, window.Start), DateTimeOffset.MinValue))
                .ThenBy(window => window.Start);
            string? dataError = null;
            var imported = 0;
            var returned = 0;
            var failed = 0;
            var requests = 0;
            foreach (var window in pending)
            {
                ct.ThrowIfCancellationRequested();
                var key = (device, window.Start);
                if (_historyAttempts.TryGetValue(key, out var retryAt) && retryAt > now) continue;
                if (requests >= 14)
                {
                    if (dataError is null && (imported > 0 || samples.Count == 0 && !_historyAttempts.ContainsKey(key)))
                        dataError = "History is loading in batches. Refresh the page to load the next part.";
                    break;
                }
                requests++;
                try
                {
                    var fetched = await history.ReadAsync(device, window.Start, window.End, ct);
                    ct.ThrowIfCancellationRequested();
                    if (Changed()) return ([], SettingsChanged);
                    returned += fetched.Count;
                    var additions = fetched.Where(sample => sample.Timestamp >= window.Start && sample.Timestamp < window.End
                        && !known.Contains(sample.Timestamp)
                        && gaps.Any(gap => sample.Timestamp >= gap.Left && sample.Timestamp < gap.Right)).ToArray();
                    if (additions.Length > 0)
                    {
                        if (additions.GroupBy(s => s.Timestamp).Any(g => g.Distinct().Skip(1).Any()))
                            throw new InvalidDataException("Conflicting history at the same timestamp.");
                        var unique = additions.DistinctBy(s => s.Timestamp).ToArray();
                        await readings.InsertMissingHistoryAsync(device, unique, clock.GetUtcNow(), ct);
                        imported += unique.Length;
                    }
                    // Closed, unchanged windows still get retried, without hammering the
                    // provider or endlessly prompting for a reload that adds no evidence.
                    _historyAttempts[key] = additions.Length == 0 && window.End <= now.AddDays(-2)
                        ? now.AddHours(6) : now.AddMinutes(5);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    failed++;
                    logger.LogWarning("Inverter sales backfill unavailable ({ErrorType})", ex.GetType().Name);
                    _historyAttempts[key] = now.AddMinutes(2);
                    dataError = "Some Inverter history is unavailable. Totals include only complete hours with data.";
                    if (ex is HttpRequestException { StatusCode: System.Net.HttpStatusCode.TooManyRequests }) break;
                }
            }
            if (requests > 0 && dataEnd - dataStart >= TimeSpan.FromDays(1))
                logger.LogInformation("Grid archive from {StartUtc:u}, gaps {Gaps}, windows {Windows}, queried {Requests}, failed {Failed}, returned {Samples}, new timestamps {New}",
                    dataStart, gaps.Count, windows.Count, requests, failed, returned, imported);
            if (imported > 0)
            {
                try { samples = await ReadSamples(); }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("Imported sales readings unavailable ({ErrorType})", ex.GetType().Name);
                    return ([], "History was saved but is temporarily unavailable. Refresh the page to try again.");
                }
            }
            ct.ThrowIfCancellationRequested();
            if (Changed()) return ([], SettingsChanged);


            foreach (var key in _historyAttempts.Where(entry => entry.Value < now.AddDays(-1)).Select(entry => entry.Key).ToArray())
                _historyAttempts.Remove(key);
            return (samples, dataError);
        }
        finally { _historyGate.Release(); }
    }

    private async Task<(IReadOnlyList<ExportPriceInterval> Prices, string? Error)> ReadPricesAsync(
        ExportPriceConfiguration pricing, string priceIdentity, string feedKey, DateTimeOffset start, DateTimeOffset end,
        DateTimeOffset now, bool recheck, Func<bool> changed, CancellationToken ct)
    {
        if (pricing.Source == "manual")
            return (ConfiguredExportPriceSource.Manual(pricing.ManualPricePlnPerKwh, start, end), null);

        await _priceGate.WaitAsync(ct);
        try
        {
            if (changed()) return ([], SettingsChanged);
            var feed = pricing.Source == "feed";
            if (_lastPriceSource != priceIdentity)
            {
                _lastPriceSource = priceIdentity;
                _feedRetryAfter = default;
                _lastFeedError = null;
            }
            Dictionary<DateTimeOffset, ExportPriceInterval> stored;
            string? error = feed ? _lastFeedError : _pseRetryAfter > now ? _lastPseError : null;
            try
            {
                var known = feed ? await ((IScopedExportPriceStore)priceStore).ReadFeedAsync(feedKey, start, end, ct)
                    : await priceStore.ReadAsync(start, end, ct);
                stored = known.ToDictionary(price => price.Start);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Sales price storage unavailable ({ErrorType})", ex.GetType().Name);
                return ([], "Stored prices are unavailable. The total value includes only hours with known prices.");
            }

            // Partition on stable UTC boundaries, cap each official read, and advance untried
            // windows before repeatedly retrying oldest unavailable intervals.
            static DateTimeOffset Block(DateTimeOffset value)
            {
                var ticks = value.UtcTicks;
                var width = TimeSpan.TicksPerDay * PriceWindowDays;
                return new DateTimeOffset(ticks - ticks % width, TimeSpan.Zero);
            }
            IEnumerable<(DateTimeOffset Key, DateTimeOffset Start, DateTimeOffset End)> PseWindows()
            {
                var holes = new List<DateTimeOffset>();
                for (var hour = start; hour < end; hour = hour.AddHours(1))
                    if (Enumerable.Range(0, 4).Any(index => !stored.ContainsKey(hour.AddMinutes(index * 15)))) holes.Add(hour);
                return holes.GroupBy(Block).Select(g => (Key: g.Key, Start: g.First(), End: g.Last().AddHours(1)))
                    .Where(window => recheck || _priceAttempts.GetValueOrDefault(window.Key) <= now)
                    .OrderBy(window => _priceAttempts.GetValueOrDefault(window.Key))
                    .ThenBy(window => window.Start).Take(MaximumPriceWindowsPerRequest).ToArray();
            }

            var windows = feed ? recheck || _feedRetryAfter <= now ? [(start, start, end)] : [] : recheck || _pseRetryAfter <= now ? PseWindows() : [];
            foreach (var (key, from, until) in windows)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var fetched = prices is IConfiguredExportPriceSource configured
                        ? await configured.ReadAsync(pricing, from, until, ct)
                        : await prices.ReadAsync(from, until, ct);
                    ct.ThrowIfCancellationRequested();
                    if (changed()) return ([], SettingsChanged);
                    foreach (var batch in fetched.Chunk(1000))
                    {
                        if (feed) await ((IScopedExportPriceStore)priceStore).SaveFeedAsync(feedKey, batch, clock.GetUtcNow(), ct);
                        else await priceStore.SaveAsync(batch, clock.GetUtcNow(), ct);
                        foreach (var price in batch) stored[price.Start] = price;
                    }
                    if (feed) error = _lastFeedError = null;
                    else
                    {
                        error = _lastPseError = null;
                        _pseRetryAfter = default;
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning("Export sales prices unavailable ({ErrorType})", ex.GetType().Name);
                    error = feed ? "The price feed is temporarily unavailable. Saved feed prices are preserved; missing intervals have no value estimate."
                        : "PSE prices are temporarily unavailable. Stored prices are preserved; missing intervals have no value estimate.";
                    if (feed) _lastFeedError = error;
                    else
                    {
                        _priceAttempts[key] = _pseRetryAfter = now.AddMinutes(2);
                        _lastPseError = error;
                        // Stop this pass after a provider/storage failure; do not hammer remaining windows.
                        break;
                    }
                }
                if (feed) _feedRetryAfter = now.AddMinutes(2);
                else _priceAttempts[key] = now.AddMinutes(2);
            }
            foreach (var key in _priceAttempts.Where(entry => entry.Value < now.AddDays(-1)).Select(entry => entry.Key).ToArray())
                _priceAttempts.Remove(key);
            return (stored.Values.ToArray(), error);
        }
        finally { _priceGate.Release(); }
    }

    private static List<ExportSaleHour> Calculate(DateTimeOffset start, DateTimeOffset end,
        IReadOnlyList<ExportGridSample> samples, IReadOnlyList<ExportPriceInterval> prices, bool payNegativePrices)
    {
        DateTimeOffset Hour(DateTimeOffset time)
        {
            var utc = time.UtcDateTime;
            return new(utc.Year, utc.Month, utc.Day, utc.Hour, 0, 0, TimeSpan.Zero);
        }
        var sampleHours = samples.GroupBy(sample => Hour(sample.Timestamp)).ToDictionary(group => group.Key, group => group.ToArray());
        var priceHours = prices.GroupBy(price => Hour(price.Start)).ToDictionary(group => group.Key, group => group.ToArray());
        var result = new List<ExportSaleHour>();
        for (var hour = start; hour < end; hour = hour.AddHours(1))
        {
            var around = new[] { hour.AddHours(-1), hour, hour.AddHours(1) }
                .SelectMany(key => sampleHours.TryGetValue(key, out var values) ? values : []).ToArray();
            var hourPrices = priceHours.TryGetValue(hour, out var known) ? known.OrderBy(p => p.Start).ToArray() : [];
            var complete = hourPrices.Length == 4 && hourPrices.Select((price, index) =>
                price.Start == hour.AddMinutes(index * 15) && price.End == price.Start.AddMinutes(15)).All(valid => valid);
            result.Add(ExportSalesCalculator.CalculateHour(hour, around, hourPrices, payNegativePrices) with
            {
                MarketAveragePricePlnPerKwh = complete ? hourPrices.Average(p => p.PricePlnPerMwh) / 1000m : null
            });
        }
        return result;
    }
}
