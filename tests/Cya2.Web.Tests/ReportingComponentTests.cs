using System.Collections;
using System.Globalization;
using System.Reflection;
using Cya2.Application.DTOs;
using Cya2.Application.Services;
using cya2.Components.Donations;
using cya2.Components.Reporting;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Radzen;
using Xunit;

namespace Cya2.Web.Tests;

public sealed class ReportingComponentTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task SummaryCard_PreservesAmountsSubtotalsAndInternVisibility(bool intern, bool compact)
    {
        var html = await RenderAsync<FinancialSummaryCard>(new()
        {
            [nameof(FinancialSummaryCard.Summary)] = new FinancialSummaryDto
            {
                Period = "March 2026",
                StartingBalance = -123.45m,
                TotalDonations = 1325.75m,
                PrimaryDonations = 1000.25m,
                SeparateSubfundTotals = new() { ["Separate account"] = 325.50m },
                TotalExpenses = 205.35m,
                TotalOverhead = 39.77m,
                InternalTransfers = 17.25m,
                Balance = -42.50m
            },
            [nameof(FinancialSummaryCard.Title)] = "Selected period",
            [nameof(FinancialSummaryCard.BalanceLabel)] = "Closing amount",
            [nameof(FinancialSummaryCard.AccountName)] = "Primary account",
            [nameof(FinancialSummaryCard.IsInternAccount)] = intern,
            [nameof(FinancialSummaryCard.CompactSubtotals)] = compact
        });

        Assert.Contains("Selected period", html);
        Assert.Contains("March 2026", html);
        Assert.Contains("$123.45", html);
        Assert.DoesNotContain("-$123.45", html);
        Assert.Contains("Deficit", html);
        Assert.Contains("$1,325.75", html);
        Assert.Contains("$1,000.25", html);
        Assert.Contains("$325.50", html);
        Assert.Contains("$39.77", html);
        Assert.Equal(compact, html.Contains("home-donation-subtotal-row", StringComparison.Ordinal));
        Assert.Equal(!compact, html.Contains("class=\"text-end\"", StringComparison.Ordinal));
        Assert.Equal(!intern, html.Contains("$205.35", StringComparison.Ordinal));
        Assert.Equal(!intern, html.Contains("$17.25", StringComparison.Ordinal));
        Assert.Equal(!intern, html.Contains("$42.50", StringComparison.Ordinal));
        Assert.Equal(!intern, html.Contains("Closing amount", StringComparison.Ordinal));
        Assert.Equal(!intern, html.Contains("Internal Transfers", StringComparison.Ordinal));
        Assert.Equal(!intern, html.Contains("Expenses", StringComparison.Ordinal));
    }

    [Fact]
    public async Task SummaryCard_PositiveBalancesDoNotRenderDeficitOrEmptySubtotals()
    {
        var html = await RenderAsync<FinancialSummaryCard>(new()
        {
            [nameof(FinancialSummaryCard.Summary)] = new FinancialSummaryDto { StartingBalance = 12.34m, Balance = 56.78m },
            [nameof(FinancialSummaryCard.Title)] = "Period",
            [nameof(FinancialSummaryCard.BalanceLabel)] = "Balance"
        });

        Assert.Contains("$12.34", html);
        Assert.Contains("$56.78", html);
        Assert.DoesNotContain("Deficit", html);
        Assert.DoesNotContain("home-donation-subtotals", html);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DonorLabel_HidesAnonymousIdentityAndPreservesOrdinaryLabels(bool anonymous)
    {
        var html = await RenderAsync<DonationDonorLabel>(new()
        {
            [nameof(DonationDonorLabel.IsAnonymous)] = anonymous,
            [nameof(DonationDonorLabel.DonorName)] = "Example <donor>"
        });

        Assert.Equal(anonymous, html.Contains("anonymous-donor-cell", StringComparison.Ordinal));
        Assert.Equal(anonymous, html.Contains("bi-lock", StringComparison.Ordinal));
        Assert.Equal(anonymous, html.Contains("Anonymous", StringComparison.Ordinal));
        Assert.Equal(!anonymous, html.Contains("class=\"donor-cell\"", StringComparison.Ordinal));
        Assert.Equal(!anonymous, html.Contains("Example &lt;donor&gt;", StringComparison.Ordinal));
        Assert.DoesNotContain("Example <donor>", html);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingGiftNotice_UsesParentDisclosureState(bool expanded)
    {
        var html = await RenderAsync<MissingGiftNotice>(new()
        {
            [nameof(MissingGiftNotice.Donors)] = new List<DonorSummaryDto>
            {
                new() { Name = "Example giver", MissingMonths = ["March 2026", "January 2026", "March 2026"] }
            },
            [nameof(MissingGiftNotice.IsExpanded)] = expanded
        });

        Assert.Contains("home-missing-gift-button", html);
        Assert.Equal(expanded, html.Contains("Example giver", StringComparison.Ordinal));
        Assert.Equal(expanded, html.Contains("Missing donations during January and March 2026.", StringComparison.Ordinal));
        Assert.Equal(expanded, html.Contains("giving history", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissingGiftNotice_EmptyResultsDoNotRenderAWarning()
    {
        var html = await RenderAsync<MissingGiftNotice>(new()
        {
            [nameof(MissingGiftNotice.Donors)] = new List<DonorSummaryDto>(),
            [nameof(MissingGiftNotice.IsExpanded)] = true
        });

        Assert.Equal(string.Empty, html.Trim());
    }

    [Fact]
    public async Task MissingGiftNotice_ReservedEmptyRowIsHiddenDisabledAndCannotExpand()
    {
        var html = await RenderAsync<MissingGiftNotice>(new()
        {
            [nameof(MissingGiftNotice.ReserveSpace)] = true,
            [nameof(MissingGiftNotice.IsExpanded)] = true
        });

        Assert.Contains("home-missing-gift-button", html);
        Assert.Contains("visibility:hidden;", html);
        Assert.Contains("aria-hidden=\"true\"", html);
        Assert.Contains("disabled", html);
        Assert.DoesNotContain("rz-data-grid", html);
        Assert.DoesNotContain("giving history", html);
    }

    [Fact]
    public async Task MissingGiftNotice_ReservedRowShowsAnEnabledWarningWhenDonorsExist()
    {
        var html = await RenderAsync<MissingGiftNotice>(new()
        {
            [nameof(MissingGiftNotice.ReserveSpace)] = true,
            [nameof(MissingGiftNotice.Donors)] = new List<DonorSummaryDto> { new() { DonorId = 1, Name = "Example giver" } }
        });

        Assert.Contains("home-missing-gift-button", html);
        Assert.DoesNotContain("visibility:hidden;", html);
        Assert.DoesNotContain("<div class=\"mb-2\" style=\"width:100%;\" aria-hidden=\"true\"", html);
        Assert.DoesNotContain("disabled", html);
        Assert.DoesNotContain("Example giver", html);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DonationViews_RenderTotalsWithoutDisclosingAnonymousIdentity(bool givingGrid)
    {
        var start = new DateTime(2026, 1, 1);
        var end = new DateTime(2026, 1, 31);
        var donations = new List<DonationRowDto>
        {
            new() { DonorId = 1, Donor = "Visible giver", Date = start, Amount = 123 },
            new() { DonorId = 2, Donor = "Hidden giver", IsAnonymous = true, Date = start, Amount = 45 }
        };
        var parameters = new Dictionary<string, object?>
        {
            [nameof(DonationList.StartDate)] = start,
            [nameof(DonationList.EndDate)] = end,
            [nameof(DonationList.Compact)] = true
        };
        string html;
        if (givingGrid)
        {
            parameters[nameof(DonationGivingGrid.Pivot)] = new DonationPresentationService().BuildPivot(donations, start, end, "Unknown");
            html = await RenderAsync<DonationGivingGrid>(parameters);
            Assert.Contains("$168", html);
        }
        else
        {
            parameters[nameof(DonationList.Donations)] = donations;
            html = await RenderAsync<DonationList>(parameters);
            Assert.Contains("$168.00", html);
        }

        Assert.Contains("compact-data-grid", html);
        Assert.Contains("Visible giver", html);
        Assert.Contains("Anonymous", html);
        Assert.DoesNotContain("Hidden giver", html);
    }

    [Fact]
    public void DonationChart_GroupsFrequenciesZeroFillsAndRoundsAwayFromZero()
    {
        var start = new DateTime(2025, 12, 1);
        var end = new DateTime(2026, 2, 28);
        var chart = new DonationChart();
        SetChartData(chart,
        [
            new() { Date = start, Amount = 1.25, Frequency = "Monthly" },
            new() { Date = start, Amount = 2.25, Frequency = "monthly" },
            new() { Date = start.AddMonths(1), Amount = -2.5, Frequency = "Quarterly" },
            new() { Date = start, Amount = 1.5, Frequency = "One-Time" },
            new() { Date = start.AddMonths(1), Amount = 2.5, Frequency = "Sporadic" },
            new() { Date = start.AddMonths(1), Amount = 4.5, Frequency = "" }
        ], start, end);

        Assert.Equal(new[] { ("Dec 25", 5m), ("Jan 26", 5m), ("Feb 26", 0m) }, ReadChartSeries(ReadChartField(chart, "totalMonthlyDonationSeries")));
        var frequencies = Assert.IsAssignableFrom<IDictionary>(ReadChartField(chart, "monthlyDonationSeriesByFrequency"));
        Assert.Equal(new[] { "Monthly", "Quarterly", "Non Monthly", "Unspecified" }, frequencies.Keys.Cast<string>());
        Assert.Equal(new[] { ("Dec 25", 4m), ("Jan 26", 0m), ("Feb 26", 0m) }, ReadChartSeries(frequencies["Monthly"]));
        Assert.Equal(new[] { ("Dec 25", 0m), ("Jan 26", -3m), ("Feb 26", 0m) }, ReadChartSeries(frequencies["Quarterly"]));
        Assert.Equal(new[] { ("Dec 25", 2m), ("Jan 26", 3m), ("Feb 26", 0m) }, ReadChartSeries(frequencies["Non Monthly"]));
        Assert.Equal(new[] { ("Dec 25", 0m), ("Jan 26", 5m), ("Feb 26", 0m) }, ReadChartSeries(frequencies["Unspecified"]));
    }

    [Fact]
    public void DonationChart_NewParametersReplacePriorSeriesAndSupplyMissingFrequencyCategories()
    {
        var start = new DateTime(2026, 1, 1);
        var chart = new DonationChart();
        SetChartData(chart, [new() { Date = start, Amount = 10.5, Frequency = "Quarterly" }], start, start.AddMonths(1));
        var frequencies = Assert.IsAssignableFrom<IDictionary>(ReadChartField(chart, "monthlyDonationSeriesByFrequency"));
        Assert.Equal(new[] { "Monthly", "Quarterly", "Non Monthly" }, frequencies.Keys.Cast<string>());
        Assert.Equal(new[] { ("Jan", 0m), ("Feb", 0m) }, ReadChartSeries(frequencies["Monthly"]));
        Assert.Equal(new[] { ("Jan", 0m), ("Feb", 0m) }, ReadChartSeries(frequencies["Non Monthly"]));

        SetChartData(chart, [], start.AddMonths(2), start.AddMonths(2));

        Assert.Equal(new[] { ("Mar", 0m) }, ReadChartSeries(ReadChartField(chart, "totalMonthlyDonationSeries")));
        Assert.Empty(Assert.IsAssignableFrom<IDictionary>(ReadChartField(chart, "monthlyDonationSeriesByFrequency")));
    }

    private static void SetChartData(DonationChart chart, List<DonationRowDto> donations, DateTime start, DateTime end)
    {
        ParameterView.FromDictionary(new Dictionary<string, object?>
        {
            [nameof(DonationChart.Donations)] = donations,
            [nameof(DonationChart.Pivot)] = new DonationPresentationService().BuildPivot(donations, start, end, "Unknown"),
            [nameof(DonationChart.StartDate)] = start,
            [nameof(DonationChart.EndDate)] = end
        }).SetParameterProperties(chart);
        var method = typeof(DonationChart).GetMethod("OnParametersSet", BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(method);
        var previousCulture = CultureInfo.CurrentCulture;
        try
        {
            CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
            method.Invoke(chart, null);
        }
        finally
        {
            CultureInfo.CurrentCulture = previousCulture;
        }
    }

    private static object? ReadChartField(DonationChart chart, string name)
    {
        var field = typeof(DonationChart).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic);
        Assert.NotNull(field);
        return field.GetValue(chart);
    }

    private static (string Month, decimal Total)[] ReadChartSeries(object? value) => Assert.IsAssignableFrom<IEnumerable>(value)
        .Cast<object>()
        .Select(point => (
            Assert.IsType<string>(point.GetType().GetProperty("MonthLabel")?.GetValue(point)),
            Assert.IsType<decimal>(point.GetType().GetProperty("Total")?.GetValue(point))))
        .ToArray();

    private static async Task<string> RenderAsync<TComponent>(Dictionary<string, object?> parameters) where TComponent : IComponent
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        services.AddRadzenComponents();
        services.AddSingleton<IJSRuntime, UnusedJs>();
        services.AddSingleton<NavigationManager, TestNavigation>();
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());
        return await renderer.Dispatcher.InvokeAsync(async () =>
        {
            var previousCulture = CultureInfo.CurrentCulture;
            var previousUiCulture = CultureInfo.CurrentUICulture;
            try
            {
                CultureInfo.CurrentCulture = CultureInfo.GetCultureInfo("en-US");
                CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo("en-US");
                var component = await renderer.RenderComponentAsync<TComponent>(ParameterView.FromDictionary(parameters));
                return component.ToHtmlString();
            }
            finally
            {
                CultureInfo.CurrentCulture = previousCulture;
                CultureInfo.CurrentUICulture = previousUiCulture;
            }
        });
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("https://localhost/", "https://localhost/");
    }

    private sealed class UnusedJs : IJSRuntime
    {
        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args) => throw new NotImplementedException();
        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => throw new NotImplementedException();
    }
}