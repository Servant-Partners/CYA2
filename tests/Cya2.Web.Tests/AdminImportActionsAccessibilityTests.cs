using System.Globalization;
using System.Reflection;
using System.Text.RegularExpressions;
using Cya2.Application.Interfaces;
using cya2.Components.Administration;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.HtmlRendering.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Radzen;
using Xunit;

namespace Cya2.Web.Tests;

public sealed class AdminImportActionsAccessibilityTests
{
    [Theory]
    [InlineData("en-US", "Upload Donation Data", "Upload Accounting Data")]
    [InlineData("es-US", "Subir Datos de Donaciones", "Subir Datos Contables")]
    public async Task DonationAndAccountingInputs_AreKeyboardFocusableAndHaveVisibleAssociatedLabels(
        string culture, string donationLabel, string accountingLabel)
    {
        var originalCulture = CultureInfo.CurrentUICulture;
        try
        {
            CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(culture);
            await AssertUploadControlsAsync(donationLabel, accountingLabel);
        }
        finally
        {
            CultureInfo.CurrentUICulture = originalCulture;
        }
    }

    private static async Task AssertUploadControlsAsync(string donationLabel, string accountingLabel)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddLocalization();
        services.AddSingleton<IJSRuntime, UnusedJsRuntime>();
        services.AddSingleton<NavigationManager, TestNavigationManager>();
        services.AddScoped<DialogService>();
        services.AddSingleton<ISessionImportProgressService>(CreateStub<ISessionImportProgressService>());
        services.AddSingleton<IImportOrchestrationService>(CreateStub<IImportOrchestrationService>());
        services.AddSingleton<IRollbackService>(CreateStub<IRollbackService>());
        services.AddSingleton<IAdminPreloadService>(CreateStub<IAdminPreloadService>());
        services.AddSingleton<IAccountSnapshotWarmupService>(CreateStub<IAccountSnapshotWarmupService>());
        await using var provider = services.BuildServiceProvider();
        await using var renderer = new InteractiveHtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());

        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.BeginRenderingComponent(typeof(AdminImportActions),
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(AdminImportActions.NotifyAdmin)] = (Action<NotificationMessage>)(_ => { }),
                [nameof(AdminImportActions.RollbackSectionId)] = new object()
            })));
        await root.QuiescenceTask;
        var html = await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);

        AssertFilePicker(html, "donationFileInput", donationLabel);
        AssertFilePicker(html, "accountingFileInput", accountingLabel);
        Assert.DoesNotContain("style=\"display:none\"", html, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertFilePicker(string html, string id, string labelText)
    {
        Assert.Contains($"type=\"file\"", html);
        Assert.Contains($"id=\"{id}\"", html);
        Assert.Contains("class=\"admin-upload-input\"", html);
        Assert.Contains("accept=\".xlsx\"", html);
        var input = Regex.Match(html, $"<input\\b(?=[^>]*\\bid=\"{Regex.Escape(id)}\")[^>]*>").Value;
        Assert.NotEmpty(input);
        Assert.DoesNotContain("disabled", input);
        var label = Regex.Match(html, $"<label\\b[^>]*\\bfor=\"{Regex.Escape(id)}\"[^>]*>.*?</label>", RegexOptions.Singleline);
        Assert.True(label.Success, $"No label associated with {id} was rendered.");
        Assert.Contains("admin-upload-label", label.Value);
        Assert.Contains(labelText, label.Value);
    }

    private static T CreateStub<T>() where T : class => DispatchProxy.Create<T, UnusedServiceProxy>();

    private sealed class InteractiveHtmlRenderer(IServiceProvider services, ILoggerFactory loggerFactory) : StaticHtmlRenderer(services, loggerFactory)
    {
        protected override RendererInfo RendererInfo => new("AdminUploadTest", true);
    }

    public class UnusedServiceProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
            => throw new InvalidOperationException($"Unexpected service call: {targetMethod?.Name}");
    }

    private sealed class TestNavigationManager : NavigationManager
    {
        public TestNavigationManager() => Initialize("https://localhost/", "https://localhost/admin");
    }

    private sealed class UnusedJsRuntime : IJSRuntime
    {
        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, object?[]? args)
            => throw new InvalidOperationException("JavaScript is not used during static rendering.");

        public ValueTask<TValue> InvokeAsync<TValue>(string identifier, CancellationToken cancellationToken, object?[]? args)
            => InvokeAsync<TValue>(identifier, args);
    }
}
