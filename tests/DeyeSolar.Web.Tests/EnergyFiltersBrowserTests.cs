using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using DeyeSolar.Web.Data;
using DeyeSolar.Web.Services;
using Microsoft.Playwright;

namespace DeyeSolar.Web.Tests;

public sealed class EnergyFiltersBrowserTests
{
    [SqlServerFact]
    public async Task BalanceShowsInvoiceSeparatelyFromUnknownReadingsAndKeepsCsvDatesAndPrivacy()
    {
        await using var app = await BrowserBillingTests.ProductionApp.StartAsync();
        var date = DateOnly.FromDateTime(DateTime.UtcNow.AddMonths(-2));
        var first = new DateOnly(date.Year, date.Month, 2);
        var last = first.AddMonths(1).AddDays(-2);
        var invoice = new GridInvoice(first, last, "UTC", new(10, 4, 6, 23, [1m]), 100, 0,
            GrossPln: 143, DepositUsedPln: 3, PaidOn: last.AddDays(3));
        await using (var db = new DeyeSolarDbContext(app.DatabaseOptions, "browser-billing-site"))
        {
            db.AppSettings.Add(new() { Section = GridInvoiceStore.Section,
                Key = first.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture),
                Value = JsonSerializer.Serialize(invoice, JsonSerializerOptions.Web) });
            await db.SaveChangesAsync();
        }
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using var context = await browser.NewContextAsync(new() { Locale = "en-US", ViewportSize = new() { Width = 390, Height = 844 } });
        await context.RouteAsync("**/*", route => route.Request.Url.StartsWith(app.Address, StringComparison.Ordinal)
            ? route.ContinueAsync() : route.AbortAsync());
        var page = await context.NewPageAsync();
        await page.GotoAsync(app.Address + "/signin?mode=password");
        await page.GetByLabel("Username, email or phone", new() { Exact = true }).FillAsync("billing-browser@example.test");
        await page.GetByLabel("Password", new() { Exact = true }).FillAsync("Browser billing password 42!");
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign in", Exact = true }).ClickAsync();
        await page.WaitForURLAsync(app.Address + "/");
        var path = "/energy/balance?period=month&date=" + first.AddDays(-1).ToString("yyyy-MM-dd",
            System.Globalization.CultureInfo.InvariantCulture);
        await page.GotoAsync(app.Address + path);
        await Assertions.Expect(page.GetByTestId("balance-fixed")).ToContainTextAsync("20.00");
        await Assertions.Expect(page.GetByTestId("balance-total")).ToContainTextAsync("—");
        await Assertions.Expect(page.GetByTestId("invoice-due")).ToContainTextAsync("140.00");
        await Assertions.Expect(page.GetByTestId("invoice-gross-difference")).ToHaveCountAsync(0);
        await Assertions.Expect(page.GetByTestId("supplier-invoice")).ToContainTextAsync("Paid on");
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"));
        var api = await context.APIRequest.GetAsync(app.Address + "/api" + path);
        Assert.True(api.Ok);
        Assert.Contains("no-store", api.Headers["cache-control"]);
        using var data = JsonDocument.Parse(await api.TextAsync());
        Assert.Equal(140m, data.RootElement.GetProperty("invoice").GetProperty("duePln").GetDecimal());
        Assert.Equal(JsonValueKind.Null, data.RootElement.GetProperty("total").GetProperty("purchasedKwh").ValueKind);
        var csv = await context.APIRequest.GetAsync(app.Address + "/api" + path.Replace("balance?", "balance.csv?"));
        Assert.True(csv.Ok);
        var rows = (await csv.TextAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal(last.DayNumber - first.DayNumber + 2, rows.Length);
        Assert.StartsWith("\"" + first.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture), rows[1]);
        await using var anonymous = await playwright.APIRequest.NewContextAsync();
        Assert.Equal(401, (await anonymous.GetAsync(app.Address + "/api" + path)).Status);
    }

    [SqlServerFact]
    public async Task BothEnergyTabsKeepMonthCustomAndFutureWindowsOnDesktopAndMobile()
    {
        await using var app = await BrowserBillingTests.ProductionApp.StartAsync();
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using var context = await browser.NewContextAsync(new() { Locale = "en-US", ViewportSize = new() { Width = 1440, Height = 1000 } });
        await context.RouteAsync("**/*", r => r.Request.Url.StartsWith(app.Address, StringComparison.Ordinal) ? r.ContinueAsync() : r.AbortAsync());
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(20_000);
        await page.GotoAsync(app.Address + "/signin?mode=password");
        await page.GetByLabel("Username, email or phone", new() { Exact = true }).FillAsync("billing-browser@example.test");
        await page.GetByLabel("Password", new() { Exact = true }).FillAsync("Browser billing password 42!");
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign in", Exact = true }).ClickAsync();
        await page.WaitForURLAsync(app.Address + "/");
        var renders = new BlazorRenderObserver(page);
        await renders.RunAsync(() => page.GotoAsync(app.Address + "/energy"), requireNewCircuit: true);
        var filters = page.GetByTestId("energy-period-filters");
        foreach (var label in new[] { "Day", "7 days", "30 days", "Month", "Custom" })
            await Assertions.Expect(filters.GetByRole(AriaRole.Button, new() { Name = label, Exact = true })).ToBeVisibleAsync();
        await renders.RunAsync(() => filters.GetByRole(AriaRole.Button, new() { Name = "Month", Exact = true }).ClickAsync());
        await Assertions.Expect(filters.GetByLabel("Date", new() { Exact = true })).ToHaveAttributeAsync("type", "month");
        await renders.RunAsync(() => filters.GetByLabel("Date", new() { Exact = true }).FillAsync("2026-09"));
        await Assertions.Expect(page).ToHaveURLAsync(new Regex("period=month&date=2026-09-01"), new() { Timeout = 20_000 });
        await renders.RunAsync(() => page.Locator("nav.segments").GetByRole(AriaRole.Link, new() { Name = "Export", Exact = true }).ClickAsync());
        await Assertions.Expect(page).ToHaveURLAsync(new Regex("/energy/export\\?period=month&date=2026-09-01"), new() { Timeout = 20_000 });
        await Assertions.Expect(filters.GetByLabel("Date", new() { Exact = true })).ToHaveValueAsync("2026-09");
        await renders.RunAsync(() => filters.GetByRole(AriaRole.Button, new() { Name = "Custom", Exact = true }).ClickAsync());
        await filters.GetByLabel("From", new() { Exact = true }).FillAsync("2026-09-04");
        await filters.GetByLabel("To", new() { Exact = true }).FillAsync("2026-09-12");
        await renders.RunAsync(() => filters.GetByRole(AriaRole.Button, new() { Name = "Apply", Exact = true }).ClickAsync());
        await Assertions.Expect(page).ToHaveURLAsync(new Regex("from=2026-09-04&through=2026-09-12"), new() { Timeout = 20_000 });
        await renders.RunAsync(() => page.Locator("nav.segments").GetByRole(AriaRole.Link, new() { Name = "Production", Exact = true }).ClickAsync());
        await Assertions.Expect(filters.GetByLabel("From", new() { Exact = true })).ToHaveValueAsync("2026-09-04");
        await Assertions.Expect(filters.GetByLabel("To", new() { Exact = true })).ToHaveValueAsync("2026-09-12");
        await renders.RunAsync(() => filters.GetByRole(AriaRole.Button, new() { Name = "Next 7 days", Exact = true }).ClickAsync());
        await Assertions.Expect(page).ToHaveURLAsync(new Regex("period=7d"), new() { Timeout = 20_000 });
        await renders.RunAsync(() => filters.GetByRole(AriaRole.Button, new() { Name = "Next period", Exact = true }).ClickAsync());
        await Assertions.Expect(page.Locator("#blazor-error-ui")).ToBeHiddenAsync();
        await page.SetViewportSizeAsync(390, 844);
        await renders.RunAsync(() => filters.GetByRole(AriaRole.Button, new() { Name = "Next 30 days", Exact = true }).ClickAsync());
        await Assertions.Expect(page).ToHaveURLAsync(new Regex("period=30d"), new() { Timeout = 20_000 });
        await Assertions.Expect(filters.GetByLabel("Date", new() { Exact = true })).ToBeVisibleAsync();
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"));
        await renders.RunAsync(() => page.Locator("nav.segments").GetByRole(AriaRole.Link, new() { Name = "Export", Exact = true }).ClickAsync());
        await Assertions.Expect(page).ToHaveURLAsync(new Regex("/energy/export\\?period=30d"), new() { Timeout = 20_000 });
        await Assertions.Expect(page.GetByText("Future export and value are unavailable until measured. View the generation forecast on the Production tab.", new() { Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#blazor-error-ui")).ToBeHiddenAsync();
        var screenshotDirectory = Environment.GetEnvironmentVariable("SOLAR_ENERGY_QA_DIRECTORY");
        if (screenshotDirectory is not null)
        {
            Directory.CreateDirectory(screenshotDirectory);
            await page.ScreenshotAsync(new() { Path = Path.Combine(screenshotDirectory, "energy-export-mobile.png"), FullPage = true });
            await page.SetViewportSizeAsync(1440, 1000);
            await renders.RunAsync(() => page.Locator("nav.segments").GetByRole(AriaRole.Link, new() { Name = "Production", Exact = true }).ClickAsync());
            await page.ScreenshotAsync(new() { Path = Path.Combine(screenshotDirectory, "energy-production-desktop.png"), FullPage = true });
        }

        // Use the real saved account preference so the long Russian labels are rendered
        // by the application, including after changing tabs and reconnecting the circuit.
        await page.GotoAsync(app.Address + "/settings/account");
        await page.GetByLabel("Language", new() { Exact = true }).SelectOptionAsync("ru");
        await page.GetByRole(AriaRole.Button, new() { Name = "Save preferences", Exact = true }).ClickAsync();
        await page.WaitForURLAsync(new Regex("/settings/account\\?preferences=saved"));
        await page.SetViewportSizeAsync(390, 844);
        await renders.RunAsync(() => page.GotoAsync(app.Address + "/energy"), requireNewCircuit: true);
        await Assertions.Expect(page.GetByRole(AriaRole.Heading, new() { Name = "Энергия", Exact = true })).ToBeVisibleAsync();
        foreach (var tab in new[] { "Выработка", "Отдача в сеть" })
        {
            await renders.RunAsync(() => page.Locator("nav.segments").GetByRole(AriaRole.Link, new() { Name = tab, Exact = true }).ClickAsync());
            foreach (var label in new[] { "День", "7 дней", "30 дней", "Месяц", "Пользовательский" })
            {
                var button = filters.GetByRole(AriaRole.Button, new() { Name = label, Exact = true });
                await renders.RunAsync(() => button.ClickAsync());
                await Assertions.Expect(button).ToHaveAttributeAsync("aria-pressed", "true");
                await Assertions.Expect(page.Locator("#blazor-error-ui")).ToBeHiddenAsync();
                Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"),
                    "Russian mobile Energy content overflows after selecting " + label + " on " + tab);
                // Navigation recreates the filter row, so scroll the selected control
                // into view again before checking that every button is fully reachable.
                await button.EvaluateAsync("element => element.scrollIntoView({ block: 'nearest', inline: 'nearest' })");
                var bounds = await button.BoundingBoxAsync();
                Assert.NotNull(bounds);
                Assert.InRange(bounds.X, 0, 390 - bounds.Width);
            }
            var segments = filters.Locator(".energy-period-segments");
            Assert.True(await segments.EvaluateAsync<bool>("element => element.scrollWidth > element.clientWidth"),
                "The long Russian filter labels should scroll within their own row.");
            await Assertions.Expect(filters.GetByLabel("От", new() { Exact = true })).ToBeVisibleAsync();
            await Assertions.Expect(filters.GetByLabel("По", new() { Exact = true })).ToBeVisibleAsync();
            if (screenshotDirectory is not null)
                await page.ScreenshotAsync(new() { Path = Path.Combine(screenshotDirectory,
                    tab == "Выработка" ? "energy-production-ru-mobile.png" : "energy-export-ru-mobile.png"), FullPage = true });
        }
    }

    [SqlServerFact]
    public async Task BalanceKeepsFiltersAndUsesPersistedRatesOnPhoneAndDashboard()
    {
        await using var app = await BrowserBillingTests.ProductionApp.StartAsync(configureSolar: true);
        using var playwright = await Playwright.CreateAsync();
        await using var browser = await playwright.Chromium.LaunchAsync(new() { Headless = true });
        await using var context = await browser.NewContextAsync(new() { Locale = "en-US", ViewportSize = new() { Width = 390, Height = 844 } });
        await context.RouteAsync("**/*", route => route.Request.Url.StartsWith(app.Address, StringComparison.Ordinal) ? route.ContinueAsync() : route.AbortAsync());
        var page = await context.NewPageAsync();
        page.SetDefaultTimeout(20_000);
        await page.GotoAsync(app.Address + "/signin?mode=password");
        await page.GetByLabel("Username, email or phone", new() { Exact = true }).FillAsync("billing-browser@example.test");
        await page.GetByLabel("Password", new() { Exact = true }).FillAsync("Browser billing password 42!");
        await page.GetByRole(AriaRole.Button, new() { Name = "Sign in", Exact = true }).ClickAsync();
        await page.WaitForURLAsync(app.Address + "/");
        await Assertions.Expect(page.GetByTestId("today-energy-balance")).ToBeVisibleAsync();
        var renders = new BlazorRenderObserver(page);
        await page.GotoAsync(app.Address + "/settings");
        await BrowserBillingDeadlineTests.AssertLiveDrawerEventAsync(page,
            page.GetByRole(AriaRole.Button, new() { Name = "Open navigation", Exact = true }));
        var backdrop = page.GetByRole(AriaRole.Button, new() { Name = "Close navigation", Exact = true });
        var bounds = await backdrop.BoundingBoxAsync();
        Assert.NotNull(bounds);
        await backdrop.ClickAsync(new() { Position = new() { X = bounds.Width - 12, Y = bounds.Height / 2 } });
        await Assertions.Expect(backdrop).ToBeHiddenAsync();
        var monthly = page.GetByLabel("Monthly fixed fees, gross", new() { Exact = true });
        var variable = page.GetByLabel("Fixed purchase price per kWh, gross", new() { Exact = true });
        await Assertions.Expect(monthly).ToHaveValueAsync("");
        await Assertions.Expect(variable).ToHaveValueAsync("");
        await Assertions.Expect(page.GetByText("Total installed capacity: 2.00 kWp", new() { Exact = true })).ToBeVisibleAsync();
        await renders.RunAsync(() => monthly.FillAsync("31.00"));
        await Assertions.Expect(monthly).ToHaveValueAsync("31.00");
        await renders.RunAsync(() => variable.FillAsync("1.234567"));
        await renders.RunAsync(() => page.GetByRole(AriaRole.Button, new() { Name = "Save changes", Exact = true }).ClickAsync());
        await Assertions.Expect(page.GetByText("Installation settings saved.", new() { Exact = true })).ToBeVisibleAsync();
        await renders.RunAsync(() => page.ReloadAsync(), requireNewCircuit: true);
        await Assertions.Expect(monthly).ToHaveValueAsync("31");
        await Assertions.Expect(variable).ToHaveValueAsync("1.234567");

        var previousMonth = DateTime.UtcNow.AddMonths(-1).ToString("yyyy-MM", System.Globalization.CultureInfo.InvariantCulture);
        await renders.RunAsync(() => page.GotoAsync(app.Address + "/energy/export?period=month&date=" + previousMonth + "-01"), requireNewCircuit: true);
        await renders.RunAsync(() => page.Locator("nav.segments").GetByRole(AriaRole.Link, new() { Name = "Energy balance", Exact = true }).ClickAsync());
        await Assertions.Expect(page).ToHaveURLAsync(new Regex("/energy/balance\\?period=month&date=" + previousMonth + "-01"));
        await Assertions.Expect(page.GetByTestId("energy-period-filters").GetByLabel("Date", new() { Exact = true })).ToHaveValueAsync(previousMonth);
        await Assertions.Expect(page.GetByTestId("balance-fixed")).ToContainTextAsync("31.00");
        await Assertions.Expect(page.GetByTestId("balance-purchased")).ToContainTextAsync("\u2014");
        await Assertions.Expect(page.GetByTestId("balance-total")).ToContainTextAsync("\u2014");
        var csvLink = await page.GetByRole(AriaRole.Link, new() { Name = "Download CSV", Exact = true }).GetAttributeAsync("href");
        Assert.NotNull(csvLink);
        var csv = await context.APIRequest.GetAsync(app.Address + csvLink);
        Assert.True(csv.Ok);
        Assert.Contains("estimated_net_cost_covered_hours_pln", await csv.TextAsync());
        var apiUrl = app.Address + "/api/energy/balance?period=Month&date=" + previousMonth + "-01";
        var api = await context.APIRequest.GetAsync(apiUrl);
        Assert.True(api.Ok);
        Assert.Contains("no-store", api.Headers["cache-control"]);
        using (var json = JsonDocument.Parse(await api.TextAsync()))
        {
            var root = json.RootElement;
            Assert.True(root.GetProperty("configured").GetBoolean());
            Assert.Equal(1.234567m, root.GetProperty("tariff").GetProperty("pricePlnPerKwh").GetDecimal());
            Assert.InRange(root.GetProperty("total").GetProperty("fixedFeesPln").GetDecimal(), 30.999m, 31.001m);
            Assert.Equal(JsonValueKind.Null, root.GetProperty("total").GetProperty("netPln").ValueKind);
            Assert.False(root.GetProperty("sales").TryGetProperty("hours", out _));
            Assert.InRange(root.GetProperty("buckets").GetArrayLength(), 28, 31);
        }
        var daily = await context.APIRequest.GetAsync(app.Address + "/api/energy/balance?period=Day&date=" + previousMonth + "-04");
        Assert.True(daily.Ok);
        using (var json = JsonDocument.Parse(await daily.TextAsync()))
        {
            Assert.Equal(31m, json.RootElement.GetProperty("fixedFeesDisplayPln").GetDecimal());
            Assert.Equal(0m, json.RootElement.GetProperty("total").GetProperty("fixedFeesPln").GetDecimal());
        }
        var invalid = await context.APIRequest.GetAsync(app.Address + "/api/energy/balance?period=Custom&from=2025-01-01&through=2026-12-01");
        Assert.Equal(400, invalid.Status);
        await using var anonymous = await playwright.APIRequest.NewContextAsync();
        var denied = await anonymous.GetAsync(apiUrl);
        Assert.Equal(401, denied.Status);
        await renders.RunAsync(() => page.GetByRole(AriaRole.Button, new() { Name = "Value", Exact = true }).ClickAsync());
        await Assertions.Expect(page.GetByRole(AriaRole.Img, new() { Name = "Estimated net cost", Exact = true })).ToBeVisibleAsync();
        await Assertions.Expect(page.Locator("#blazor-error-ui")).ToBeHiddenAsync();
        Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= window.innerWidth"));

        await renders.RunAsync(() => page.GotoAsync(app.Address + "/settings"), requireNewCircuit: true);
        var reporting = page.GetByLabel("Reporting month start day", new() { Exact = true });
        await Assertions.Expect(reporting).ToHaveValueAsync("1");
        await renders.RunAsync(() => reporting.FillAsync("15"));
        await renders.RunAsync(() => page.GetByRole(AriaRole.Button, new() { Name = "Save changes", Exact = true }).ClickAsync());
        await Assertions.Expect(page.GetByText("Installation settings saved.", new() { Exact = true })).ToBeVisibleAsync();
        await renders.RunAsync(() => page.ReloadAsync(), requireNewCircuit: true);
        await Assertions.Expect(reporting).ToHaveValueAsync("15");
        await Assertions.Expect(monthly).ToHaveValueAsync("31");
        await Assertions.Expect(variable).ToHaveValueAsync("1.234567");
    }

    private sealed class BlazorRenderObserver
    {
        private IWebSocket? _currentSocket;
        private event Action<IWebSocket>? RenderCompleted;

        public BlazorRenderObserver(IPage page)
        {
            page.WebSocket += (_, socket) =>
            {
                if (!socket.Url.Contains("_blazor", StringComparison.Ordinal)) return;
                _currentSocket = socket;
                socket.FrameSent += (_, frame) =>
                {
                    var payload = frame.Text ?? Encoding.UTF8.GetString(frame.Binary ?? []);
                    if (payload.Contains("OnRenderCompleted", StringComparison.Ordinal))
                        RenderCompleted?.Invoke(socket);
                };
            };
        }

        public async Task RunAsync(Func<Task> action, bool requireNewCircuit = false)
        {
            var previousSocket = _currentSocket;
            var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnRenderCompleted(IWebSocket socket)
            {
                if (!requireNewCircuit || socket != previousSocket) rendered.TrySetResult();
            }
            RenderCompleted += OnRenderCompleted;
            try
            {
                await action();
                // A handshake or prerendered DOM does not mean event handlers are ready.
                // This is the client's acknowledgment of an applied interactive render.
                await rendered.Task.WaitAsync(TimeSpan.FromSeconds(20));
            }
            finally
            {
                RenderCompleted -= OnRenderCompleted;
            }
        }
    }
}
