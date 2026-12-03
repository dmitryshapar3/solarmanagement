using System.Globalization;
using System.Text.Json;
using DeyeSolar.Domain.Interfaces;
using DeyeSolar.Domain.Models;
using DeyeSolar.Domain.Options;
using DeyeSolar.Infrastructure.Solar;
using DeyeSolar.Web.Redesign;
using DeyeSolar.Web.Services;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using SolarManagement.Inverters.Contracts;
using Basis=DeyeSolar.Domain.Models.SolarPowerBasis;

namespace DeyeSolar.Web.Tests;

public sealed class SolarProductionServiceTests
{
    private static readonly DateTimeOffset Now=new(2026,10,5,12,30,0,TimeSpan.Zero);
    private sealed class Clock:TimeProvider {public DateTimeOffset Current=Now;public override DateTimeOffset GetUtcNow()=>Current;}
    private sealed class Monitor<T>(T value):IOptionsMonitor<T>
    {public T CurrentValue {get;set;}=value;public T Get(string? name)=>CurrentValue;public IDisposable? OnChange(Action<T,string?> listener)=>null;}
    private sealed class Forecast:ISolarDayForecastSource
    {
        public int Calls;public bool Fail;public Action? OnRead;public DateTimeOffset? RetrievedAt;
        public Task<SolarDayForecast> ReadAsync(SolarEstimateOptions options,DateTimeOffset start,DateTimeOffset end,DateOnly date,CancellationToken ct)
        {
            Calls++;OnRead?.Invoke();if(Fail)throw new HttpRequestException();
            var samples=Enumerable.Range(0,(int)(end-start).TotalHours).Select(i=>new SolarWeatherSample(start.AddHours(i),500,500,20,1,0)).ToArray();
            return Task.FromResult(new SolarDayForecast(samples,RetrievedAt??Now,Now.AddHours(-7),Now.AddHours(5),Now.AddHours(17)));
        }
    }
    private sealed class Store:ISolarHistoryStore
    {
        public int Calls;public Action? OnRead;public DateTimeOffset? ReadThrough;public IReadOnlyList<SolarActual> Samples=Enumerable.Range(0,19).Select(i=>new SolarActual(Now.AddMinutes(-90+i*5),2,Basis.PvDc)).ToArray();
        public Task<IReadOnlyList<SolarActual>> ReadAsync(string device,DateTimeOffset start,DateTimeOffset end,CancellationToken ct)
        {Calls++;ReadThrough=end;OnRead?.Invoke();return Task.FromResult(Samples);}
    }
    private sealed class Fixture
    {
        public Forecast Weather=new();public Store Actual=new();
        public Monitor<SolarEstimateOptions> Config=new(new(){TimeZoneId="UTC",DeyeSolarPowerIsPvDcConfirmed=true,DeyeConfirmedDeviceSn="primary"});
        public Monitor<InverterConnectionOptions> Source=new(new(){DeviceKey="primary"});
        public SolarProductionService Service(TimeProvider? clock=null)=>new(Weather,Actual,Config,Source,clock??new Clock(),NullLogger<SolarProductionService>.Instance);
    }
    private sealed class BoundedStore(IReadOnlyList<SolarActual> samples) : ISolarHistoryStore
    {
        public List<(DateTimeOffset Start, DateTimeOffset End)> Windows { get; } = [];
        public int? FailWindow { get; init; }
        public Task<IReadOnlyList<SolarActual>> ReadAsync(string device, DateTimeOffset start, DateTimeOffset end, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            Assert.Equal("primary", device);
            Assert.Equal(TimeSpan.Zero, start.Offset);
            Assert.Equal(TimeSpan.Zero, end.Offset);
            Assert.InRange(end - start, TimeSpan.FromTicks(1), TimeSpan.FromDays(31));
            Windows.Add((start, end));
            if (Windows.Count == FailWindow) throw new InvalidOperationException("Synthetic unavailable history window.");
            var rows = samples.Where(sample => sample.Timestamp >= start && sample.Timestamp < end).ToList();
            // Report a bogus value at the right boundary. It is not in this read's
            // half-open span and must not fill gaps or replace the next actual value.
            rows.Add(new SolarActual(end, 999, Basis.PvDc));
            return Task.FromResult<IReadOnlyList<SolarActual>>(rows);
        }
    }

    private static Clock HistoryClock() => new() { Current = new(2026, 12, 3, 18, 30, 0, TimeSpan.Zero) };
    private static DateTimeOffset WarsawMidnight(DateOnly date) => new(
        TimeZoneInfo.ConvertTimeToUtc(date.ToDateTime(TimeOnly.MinValue), TimeZoneInfo.FindSystemTimeZoneById("Europe/Warsaw")));
    private static (DateTimeOffset Start, DateTimeOffset End) Range(DateOnly first, DateOnly last)
        => (WarsawMidnight(first), WarsawMidnight(last.AddDays(1)));
    private static IReadOnlyList<SolarActual> Readings(DateTimeOffset start, DateTimeOffset end, DateTimeOffset? gap = null,
        int phase = 0)
    {
        var measurements = new List<SolarActual>();
        for (var at = start.AddMinutes(-5 + phase); at <= end.AddMinutes(5); at = at.AddMinutes(5))
            if (!gap.HasValue || at <= gap.Value || at >= gap.Value.AddHours(1))
                measurements.Add(new(at, 2, Basis.PvDc));
        return measurements;
    }
    private static SolarProductionService HistoricalService(BoundedStore store)
    {
        var clock = HistoryClock();
        return new(new Forecast { RetrievedAt = clock.Current }, store,
            new Monitor<SolarEstimateOptions>(new()
            {
                TimeZoneId = "Europe/Warsaw", DeyeSolarPowerIsPvDcConfirmed = true, DeyeConfirmedDeviceSn = "primary"
            }), new Monitor<InverterConnectionOptions>(new() { DeviceKey = "primary" }),
            clock, NullLogger<SolarProductionService>.Instance);
    }

    [Fact]
    public async Task SixtyOneLocalDaysAcrossWarsawFallbackUseBoundedUtcChunksWithoutInventingMissingActual()
    {
        var first = new DateOnly(2026, 10, 3);
        var last = new DateOnly(2026, 12, 2);
        var (start, end) = Range(first, last);
        var missingHour = start.AddDays(43).AddHours(12);
        var store = new BoundedStore(Readings(start, end, missingHour));
        var result = await HistoricalService(store).ReadAsync(new ProductionRequest(SolarHistoryPeriod.Custom, From: first, Through: last));

        Assert.Equal(61, result.Days.Count);
        Assert.Equal(1465, result.Hours.Count);
        Assert.Equal(1465, result.Hours.Select(row => row.Timestamp).Distinct().Count());
        Assert.Equal(2, store.Windows.Count);
        Assert.Equal(start.AddMinutes(-10), store.Windows[0].Start);
        Assert.Equal(store.Windows[0].End, store.Windows[1].Start);
        Assert.Equal(end.AddMinutes(10).AddTicks(1), store.Windows[1].End);
        var zone = TimeZoneInfo.FindSystemTimeZoneById(result.TimeZoneId);
        var repeated = result.Hours.Select(row => TimeZoneInfo.ConvertTime(row.Timestamp, zone))
            .Where(local => local.Date == new DateTime(2026, 10, 25) && local.Hour == 2).ToArray();
        Assert.Equal(new[] { TimeSpan.FromHours(2), TimeSpan.FromHours(1) }, repeated.Select(local => local.Offset));

        Assert.Null(result.ActualError);
        var gap = Assert.Single(result.Hours.Where(row => row.Timestamp == missingHour));
        Assert.Null(gap.ActualKw);
        Assert.Null(gap.ObservedEnergyKwh);
        Assert.Equal(0, gap.CoveredSeconds);
        Assert.NotNull(gap.ExpectedKw);
        Assert.All(result.Hours.Where(row => row.Timestamp != missingHour),
            row => { Assert.Equal(2, row.ActualKw!.Value, 10); Assert.Equal(3600, row.CoveredSeconds); });
        Assert.Equal((1465 - 1) * 2, result.ObservedEnergyKwh!.Value, 8);
    }

    [Fact]
    public async Task ExactlyThirtyOneUtcDaysStillSplitForLeadingAndTrailingIntegrationSamples()
    {
        var first = new DateOnly(2026, 5, 1);
        var last = new DateOnly(2026, 5, 31);
        var (start, end) = Range(first, last);
        var store = new BoundedStore(Readings(start, end, phase: 2));
        var result = await HistoricalService(store).ReadAsync(new ProductionRequest(SolarHistoryPeriod.CalendarMonth, first));

        Assert.Equal(31 * 24, result.Hours.Count);
        Assert.Equal(2, store.Windows.Count);
        Assert.Equal(TimeSpan.FromDays(31), store.Windows[0].End - store.Windows[0].Start);
        Assert.Equal(TimeSpan.FromMinutes(20).Add(TimeSpan.FromTicks(1)), store.Windows[1].End - store.Windows[1].Start);
        Assert.All(result.Hours, row => { Assert.Equal(2, row.ActualKw!.Value, 10); Assert.Equal(3600, row.CoveredSeconds); });
        Assert.Equal(31 * 24 * 2, result.ObservedEnergyKwh!.Value, 8);
        Assert.False(result.Partial);
    }

    [Fact]
    public async Task FailedActualChunkKeepsRecoveredChunksAndIndependentWeatherWithoutInventingZeros()
    {
        var first = new DateOnly(2026, 10, 3);
        var last = new DateOnly(2026, 12, 2);
        var (start, end) = Range(first, last);
        var store = new BoundedStore(Readings(start, end)) { FailWindow = 1 };
        var result = await HistoricalService(store).ReadAsync(new ProductionRequest(SolarHistoryPeriod.Custom, From: first, Through: last));

        Assert.Equal(2, store.Windows.Count);
        Assert.NotNull(result.ActualError);
        Assert.Null(result.WeatherError);
        Assert.True(result.Partial);
        Assert.Null(result.Hours[0].ObservedEnergyKwh);
        Assert.NotNull(result.Hours[0].ExpectedKw);
        Assert.Equal(2, result.Hours[^1].ActualKw!.Value, 10);
        Assert.Equal(3600, result.Hours[^1].CoveredSeconds);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ColdTodayAndHistoricalForecastsLoadWhenTheRealWeatherClientCapturesALaterClock(int daysAgo)
    {
        var clock=new AdvancingClock();
        var transport=new SyntheticWeather();
        var source=new OpenMeteoSolarHistoryClient(transport,clock);
        var config=new Monitor<SolarEstimateOptions>(new(){TimeZoneId="Europe/Warsaw",DeyeSolarPowerIsPvDcConfirmed=true,DeyeConfirmedDeviceSn="primary"});
        var actual=new Store(){Samples=[]};
        var service=new SolarProductionService(source,actual,config,new Monitor<InverterConnectionOptions>(new(){DeviceKey="primary"}),clock,NullLogger<SolarProductionService>.Instance);
        var selected=new DateOnly(2026,10,5).AddDays(-daysAgo);

        var result=await service.ReadAsync(SolarHistoryPeriod.Today,selected);

        Assert.Equal(selected,result.Date);
        Assert.Equal(new DateOnly(2026,10,5),result.Today);
        Assert.Equal(24,result.Hours.Count);
        Assert.All(result.Hours,hour=>Assert.NotNull(hour.ExpectedKw));
        Assert.NotNull(result.ExpectedEnergyKwh);
        Assert.Null(result.WeatherError);
        Assert.True(result.ForecastRetrievedAt>Now);
        Assert.Equal(3,transport.Calls);
        var repeated=await service.ReadAsync(SolarHistoryPeriod.Today,selected);
        Assert.Equal(result.ForecastRetrievedAt,repeated.ForecastRetrievedAt);
        Assert.Equal(3,transport.Calls);
    }

    [Fact]
    public async Task LaterEvaluationDoesNotMoveTheEntryMeasurementCutoffOrCompletedHourBoundary()
    {
        var clock=new Clock();
        var fixture=new Fixture();
        fixture.Weather.OnRead=()=>clock.Current=Now.AddMinutes(15);
        fixture.Weather.RetrievedAt=Now.AddMinutes(15);
        fixture.Actual.OnRead=()=>clock.Current=Now.AddHours(2);
        fixture.Actual.Samples=fixture.Actual.Samples.Concat([
            new SolarActual(Now.AddMinutes(5),100,Basis.PvDc),new SolarActual(Now.AddMinutes(10),100,Basis.PvDc)]).ToArray();

        var result=await fixture.Service(clock).ReadAsync(SolarHistoryPeriod.Today);

        Assert.Equal(Now.AddTicks(1),fixture.Actual.ReadThrough);
        Assert.Equal(3,result.ObservedEnergyKwh!.Value,10);
        Assert.Equal(2,result.CompletedEnergyKwh!.Value,10);
        Assert.Equal(Now.Date,new DateTime(result.Today.Year,result.Today.Month,result.Today.Day));
        Assert.Equal(new DateTimeOffset(Now.Year,Now.Month,Now.Day,Now.Hour,0,0,TimeSpan.Zero),result.CurrentHour!.Timestamp);
        Assert.Equal(1,result.CurrentHour.ObservedEnergyKwh!.Value,10);
        Assert.Null(result.Hours.Single(hour=>hour.Timestamp.Hour==Now.Hour).ActualKw);
        Assert.All(result.Hours.Where(hour=>hour.Timestamp>Now),hour=>Assert.Null(hour.ObservedEnergyKwh));
    }

    [Fact]
    public async Task AModelRetrievedAfterTheEvaluationClockStillFailsTheUnchangedFutureGuard()
    {
        var fixture=new Fixture();
        fixture.Weather.RetrievedAt=Now.AddMilliseconds(1);
        var error=await Assert.ThrowsAsync<ArgumentException>(()=>fixture.Service(new Clock()).ReadAsync(SolarHistoryPeriod.Today));
        Assert.Equal("A forecast requires a retrieved weather model.",error.Message);
    }

    private sealed class AdvancingClock:TimeProvider
    {
        private int calls;
        public override DateTimeOffset GetUtcNow()=>Now.AddMilliseconds(calls++);
    }
    private sealed class SyntheticWeather:IOpenMeteoJsonReader
    {
        public int Calls;
        public Task<JsonDocument> ReadAsync(Uri uri,CancellationToken ct)
        {
            Calls++;
            if(uri.Query.Contains("daily="))return Task.FromResult(JsonDocument.Parse("{}"));
            var query=uri.Query.TrimStart('?').Split('&').Select(pair=>pair.Split('=',2)).ToDictionary(pair=>pair[0],pair=>Uri.UnescapeDataString(pair[1]));
            var start=new DateTimeOffset(DateOnly.ParseExact(query["start_date"],"yyyy-MM-dd",CultureInfo.InvariantCulture).ToDateTime(TimeOnly.MinValue),TimeSpan.Zero);
            var end=new DateTimeOffset(DateOnly.ParseExact(query["end_date"],"yyyy-MM-dd",CultureInfo.InvariantCulture).AddDays(1).ToDateTime(TimeOnly.MinValue),TimeSpan.Zero);
            var count=(int)(end-start).TotalHours;
            var json=JsonSerializer.Serialize(new {hourly_units=new {time="unixtime",global_tilted_irradiance="W/m²",temperature_2m="°C",wind_speed_10m="m/s",cloud_cover="%"},hourly=new {
                time=Enumerable.Range(0,count).Select(i=>start.AddHours(i).ToUnixTimeSeconds()),global_tilted_irradiance=Enumerable.Repeat(500,count),
                temperature_2m=Enumerable.Repeat(20,count),wind_speed_10m=Enumerable.Repeat(1,count),cloud_cover=Enumerable.Repeat(0,count)}});
            return Task.FromResult(JsonDocument.Parse(json));
        }
    }

    [Fact] public async Task FullDayForecastAndCompletedMeansKeepCurrentEnergySeparate()
    {
        var f=new Fixture();var service=f.Service();var data=await service.ReadAsync(SolarHistoryPeriod.Today);
        Assert.Equal(24,data.Hours.Count);Assert.All(data.Hours,h=>Assert.NotNull(h.ExpectedKw));
        Assert.Equal(2,Assert.Single(data.Hours.Where(h=>h.Timestamp.Hour==11)).ActualKw);
        Assert.Null(Assert.Single(data.Hours.Where(h=>h.Timestamp.Hour==12)).ActualKw);
        Assert.All(data.Hours.Where(h=>h.Timestamp>Now),h=>{Assert.Null(h.ActualKw);Assert.Null(h.ObservedEnergyKwh);});
        Assert.Equal(3,data.ObservedEnergyKwh!.Value,10);Assert.Equal(2,data.CompletedEnergyKwh!.Value,10);Assert.Equal(1,data.CurrentHour!.ObservedEnergyKwh!.Value,10);Assert.Null(data.CurrentHour.ActualKw);
        Assert.Equal(data.ObservedEnergyKwh,Assert.Single(data.Days).ObservedEnergyKwh);Assert.Equal(5400,data.CoveredSeconds);Assert.True(data.Partial);
        Assert.Equal(2,data.BestHour!.ActualKw);Assert.NotNull(data.ExpectedEnergyKwh);Assert.NotNull(data.NextSunrise);
        await service.ReadAsync(SolarHistoryPeriod.Today);Assert.Equal(1,f.Weather.Calls);
    }
    [Fact] public async Task UnknownPowerIsNeverReadOrPresentedAsZeroAndWeatherFailureStillKeepsRealEnergy()
    {
        var f=new Fixture();f.Config.CurrentValue.DeyeSolarPowerIsPvDcConfirmed=false;
        var unconfirmed=await f.Service().ReadAsync(SolarHistoryPeriod.Today);Assert.Equal(0,f.Actual.Calls);Assert.Null(unconfirmed.ObservedEnergyKwh);Assert.NotNull(unconfirmed.ActualError);
        f.Config.CurrentValue.DeyeSolarPowerIsPvDcConfirmed=true;f.Weather.Fail=true;
        var outage=await f.Service().ReadAsync(SolarHistoryPeriod.Today);Assert.Equal(3,outage.ObservedEnergyKwh!.Value,10);Assert.Null(outage.ExpectedEnergyKwh);Assert.Null(outage.Sunrise);Assert.NotNull(outage.WeatherError);
    }
    [Fact] public async Task SourceChangesDuringIoRejectTheMixedSnapshot()
    {
        var f=new Fixture();f.Actual.OnRead=()=>f.Source.CurrentValue=new(){DeviceKey="replacement"};
        await Assert.ThrowsAsync<InvalidOperationException>(()=>f.Service().ReadAsync(SolarHistoryPeriod.Today));
    }
    [Theory] [InlineData(SolarHistoryPeriod.Week,7)] [InlineData(SolarHistoryPeriod.Month,30)]
    public async Task DailyRowsCoverTheSelectedCalendarWindow(SolarHistoryPeriod period,int days)
    {
        var f=new Fixture();var result=await f.Service().ReadAsync(period);
        Assert.Equal(days,result.Days.Count);Assert.Equal(days*24,result.Hours.Count);Assert.Equal(result.ObservedEnergyKwh,result.Days.Where(d=>d.ObservedEnergyKwh.HasValue).Sum(d=>d.ObservedEnergyKwh));
        Assert.True(result.Days.Take(days-1).All(d=>d.Partial&&d.ObservedEnergyKwh is null));
    }

    [Fact]
    public async Task TomorrowUsesForecastWithoutReadingOrInventingActualGeneration()
    {
        var fixture = new Fixture();
        var tomorrow = DateOnly.FromDateTime(Now.Date).AddDays(1);
        var result = await fixture.Service().ReadAsync(SolarHistoryPeriod.Today, tomorrow);

        Assert.Equal(0, fixture.Actual.Calls);
        Assert.Null(result.ObservedEnergyKwh);
        Assert.Null(result.CompletedEnergyKwh);
        Assert.Null(result.CurrentHour);
        Assert.Null(result.ActualError);
        Assert.All(result.Hours, hour => { Assert.Null(hour.ActualKw); Assert.Null(hour.ObservedEnergyKwh); Assert.NotNull(hour.ExpectedKw); });
        Assert.NotNull(result.ExpectedEnergyKwh);
        Assert.False(result.ForecastIncomplete);
        Assert.Equal(tomorrow, result.ForecastAvailableThrough);
        Assert.NotNull(result.BestForecastHour);
        Assert.True(Assert.Single(result.Days).Partial);
    }

    [Fact]
    public async Task FutureMonthPreservesAvailableForecastAndLeavesTheUnavailableTailEmpty()
    {
        var fixture = new Fixture();
        var today = DateOnly.FromDateTime(Now.Date);
        var result = await fixture.Service().ReadAsync(SolarHistoryPeriod.Month, today.AddDays(29));

        Assert.Equal(today, result.FirstDate);
        Assert.Equal(today.AddDays(29), result.LastDate);
        Assert.Equal(30, result.Days.Count);
        Assert.Null(result.ExpectedEnergyKwh);
        Assert.NotNull(result.AvailableExpectedEnergyKwh);
        Assert.Equal(result.Days.Take(16).Sum(day => day.ExpectedEnergyKwh!.Value), result.AvailableExpectedEnergyKwh);
        Assert.True(result.ForecastIncomplete);
        Assert.Equal(today.AddDays(15), result.ForecastAvailableThrough);
        Assert.All(result.Days.Skip(16), day => Assert.Null(day.ExpectedEnergyKwh));
        Assert.All(result.Hours.Skip(16 * 24), hour => { Assert.Null(hour.ExpectedKw); Assert.Null(hour.ActualKw); });
    }

    [Fact]
    public async Task DatesEntirelyBeyondWeatherHorizonRemainNavigableWithoutProviderRequests()
    {
        var fixture = new Fixture();
        var result = await fixture.Service().ReadAsync(SolarHistoryPeriod.Today, DateOnly.FromDateTime(Now.Date).AddDays(100));

        Assert.Equal(0, fixture.Weather.Calls);
        Assert.Equal(0, fixture.Actual.Calls);
        Assert.True(result.ForecastIncomplete);
        Assert.Null(result.ForecastAvailableThrough);
        Assert.Null(result.AvailableExpectedEnergyKwh);
        Assert.All(result.Hours, hour => { Assert.Null(hour.ExpectedKw); Assert.Null(hour.ActualKw); });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ClippedForecastWindowsCacheAstronomyForTheirOwnSelectedDate(bool monthFirst)
    {
        var fixture = new Fixture();
        var weather = new SelectedDateForecast();
        var service = new SolarProductionService(weather, fixture.Actual, fixture.Config, fixture.Source,
            new Clock(), NullLogger<SolarProductionService>.Instance);
        var today = DateOnly.FromDateTime(Now.Date);
        var customRequest = new ProductionRequest(SolarHistoryPeriod.Custom, From: today, Through: today.AddDays(15));
        var monthRequest = new ProductionRequest(SolarHistoryPeriod.Month, today.AddDays(29));

        await service.ReadAsync(monthFirst ? monthRequest : customRequest);
        await service.ReadAsync(monthFirst ? customRequest : monthRequest);
        var custom = await service.ReadAsync(customRequest);
        var month = await service.ReadAsync(monthRequest);

        Assert.Equal(2, weather.Requests.Count); // Repeated matching requests still use their own cache entries.
        Assert.Equal(weather.Requests[0].Start, weather.Requests[1].Start);
        Assert.Equal(weather.Requests[0].End, weather.Requests[1].End);
        Assert.NotEqual(weather.Requests[0].Selected, weather.Requests[1].Selected);
        Assert.Equal(today.AddDays(15), custom.Date);
        Assert.Equal(new DateTimeOffset(custom.Date.ToDateTime(new TimeOnly(6, 0)), TimeSpan.Zero), custom.Sunrise);
        Assert.Equal(new DateTimeOffset(custom.Date.ToDateTime(new TimeOnly(18, 0)), TimeSpan.Zero), custom.Sunset);
        Assert.Equal(today.AddDays(29), month.Date);
        Assert.Null(month.Sunrise);
        Assert.Null(month.Sunset);
    }

    private sealed class SelectedDateForecast : ISolarDayForecastSource
    {
        public List<(DateTimeOffset Start, DateTimeOffset End, DateOnly Selected)> Requests { get; } = [];
        public Task<SolarDayForecast> ReadAsync(SolarEstimateOptions options, DateTimeOffset start,
            DateTimeOffset end, DateOnly selectedDate, CancellationToken ct)
        {
            Requests.Add((start, end, selectedDate));
            var samples = Enumerable.Range(0, (int)(end - start).TotalHours)
                .Select(index => new SolarWeatherSample(start.AddHours(index), 500, 500, 20, 1, 0)).ToArray();
            var available = selectedDate <= DateOnly.FromDateTime(Now.Date).AddDays(15);
            DateTimeOffset? sunrise = available ? new(selectedDate.ToDateTime(new TimeOnly(6, 0)), TimeSpan.Zero) : null;
            DateTimeOffset? sunset = available ? new(selectedDate.ToDateTime(new TimeOnly(18, 0)), TimeSpan.Zero) : null;
            return Task.FromResult(new SolarDayForecast(samples, Now, sunrise, sunset, null));
        }
    }

    [Fact]
    public async Task CalendarMonthIncludesAllDatesAndItsDstHour()
    {
        var fixture = new Fixture();
        fixture.Config.CurrentValue.TimeZoneId = "Europe/Warsaw";
        var result = await fixture.Service().ReadAsync(new ProductionRequest(SolarHistoryPeriod.CalendarMonth, new(2026, 10, 5)));

        Assert.Equal(new DateOnly(2026, 10, 1), result.FirstDate);
        Assert.Equal(new DateOnly(2026, 10, 31), result.LastDate);
        Assert.Equal(31, result.Days.Count);
        Assert.Equal(745, result.Hours.Count);
        Assert.Equal(TimeSpan.FromHours(745), result.End - result.Start);
    }

    [Fact]
    public async Task CustomRangeIsInclusiveAndAcceptsACompleteLeapYear()
    {
        var fixture = new Fixture();
        var result = await fixture.Service().ReadAsync(new ProductionRequest(SolarHistoryPeriod.Custom,
            From: new(2024, 1, 1), Through: new(2024, 12, 31)));

        Assert.Equal(new DateOnly(2024, 1, 1), result.FirstDate);
        Assert.Equal(new DateOnly(2024, 12, 31), result.LastDate);
        Assert.Equal(366, result.Days.Count);
        Assert.Equal(366 * 24, result.Hours.Count);
    }

    [Theory]
    [InlineData("2025-01-01", "2026-01-02")]
    [InlineData("2026-10-06", "2026-10-05")]
    [InlineData("1999-12-31", "2000-01-01")]
    [InlineData("2027-10-07", "2027-10-07")]
    public async Task InvalidCustomRangesAreRejectedBeforeAnyRead(string from, string through)
    {
        var fixture = new Fixture();
        await Assert.ThrowsAsync<ArgumentException>(() => fixture.Service().ReadAsync(new ProductionRequest(SolarHistoryPeriod.Custom,
            From: DateOnly.Parse(from), Through: DateOnly.Parse(through))));
        Assert.Equal(0, fixture.Weather.Calls);
        Assert.Equal(0, fixture.Actual.Calls);
    }
}
