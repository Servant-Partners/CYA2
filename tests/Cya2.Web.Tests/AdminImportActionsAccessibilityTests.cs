using System.Reflection;
using Cya2.Application.Interfaces;
using cya2.Components.Administration;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Radzen;
using Xunit;

namespace Cya2.Web.Tests;

public sealed class AdminImportActionsAccessibilityTests
{
    [Fact]
    public async Task DonationAndAccountingInputs_AreKeyboardFocusableAndHaveVisibleAssociatedLabels()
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
        await using var renderer = new HtmlRenderer(provider, provider.GetRequiredService<ILoggerFactory>());

        var root = await renderer.Dispatcher.InvokeAsync(() => renderer.RenderComponentAsync<AdminImportActions>(
            ParameterView.FromDictionary(new Dictionary<string, object?>
            {
                [nameof(AdminImportActions.NotifyAdmin)] = (Action<NotificationMessage>)(_ => { }),
                [nameof(AdminImportActions.RollbackSectionId)] = new object()
            })));
        var html = await renderer.Dispatcher.InvokeAsync(root.ToHtmlString);

        AssertFilePicker(html, "donationFileInput", "Upload Donation Data");
        AssertFilePicker(html, "accountingFileInput", "Upload Accounting Data");
        Assert.DoesNotContain("style=\"display:none\"", html, StringComparison.OrdinalIgnoreCase);
    }

    private static void AssertFilePicker(string html, string id, string labelText)
    {
        Assert.Contains($"type=\"file\"", html);
        Assert.Contains($"id=\"{id}\"", html);
        Assert.Contains("class=\"admin-upload-input\"", html);
        Assert.Contains("accept=\".xlsx\"", html);
        Assert.Contains($"for=\"{id}\"", html);
        Assert.Contains(labelText, html);
        Assert.Contains("admin-upload-label", html);
    }

    private static T CreateStub<T>() where T : class => DispatchProxy.Create<T, UnusedServiceProxy>();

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
