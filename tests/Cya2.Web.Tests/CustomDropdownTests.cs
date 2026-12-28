using System.Net;
using System.Text.RegularExpressions;
using cya2.Components.Shared;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.JSInterop;
using Radzen;
using Xunit;

namespace Cya2.Web.Tests;

public sealed class CustomDropdownTests
{
    private sealed record Entry(int Id, string Name);

    [Fact]
    public async Task IntegerOptions_PreserveOrderZeroSelectionNamesAndTemplatedRows()
    {
        await using var fixture = new Fixture();
        var root = await fixture.RenderAsync<CustomDropdown<Entry, int>>(new()
        {
            ["Data"] = new[] { new Entry(0, "Add New"), new Entry(7, "Zulu"), new Entry(2, "Alpha") },
            ["TextSelector"] = (Func<Entry, string>)(item => item.Name),
            ["ValueSelector"] = (Func<Entry, int>)(item => item.Id),
            ["Value"] = 0,
            ["AccessibleName"] = "Fundraising account",
            ["Searchable"] = true,
            ["SearchPlaceholder"] = "Buscar",
            ["ItemTemplate"] = (RenderFragment<Entry>)(item => builder => builder.AddContent(0, $"Row: {item.Name}"))
        });

        var html = await fixture.HtmlAsync(root);
        Assert.Contains("role=\"combobox\"", html);
        Assert.Contains("aria-label=\"Fundraising account\"", html);
        Assert.Contains("aria-expanded=\"false\"", html);
        Assert.Contains("role=\"listbox\"", html);
        Assert.Contains("aria-label=\"Buscar\"", html);
        Assert.Contains("id=\"popup-custom-dropdown-", html);
        Assert.Equal("Add New", SelectedLabel(html));
        var options = OptionMarkup(html);
        Assert.Equal(new[] { "Row: Add New", "Row: Zulu", "Row: Alpha" }, options.Select(PlainText));
        Assert.Contains("aria-selected=\"true\"", options[0]);
        Assert.All(options.Skip(1), option => Assert.Contains("aria-selected=\"false\"", option));
    }

    [Theory]
    [InlineData("Primary", "Primary account")]
    [InlineData("Sub", "Secondary fund")]
    [InlineData("missing", "Select account")]
    public async Task StringValues_KeepLocalizedLabelsAndDoNotEnableSearch(string value, string label)
    {
        await using var fixture = new Fixture();
        var root = await fixture.RenderAsync<CustomDropdown<string, string>>(new()
        {
            ["Data"] = new[] { "Primary", "Sub" },
            ["TextSelector"] = (Func<string, string>)(item => item == "Primary" ? "Primary account" : "Secondary fund"),
            ["ValueSelector"] = (Func<string, string>)(item => item),
            ["Value"] = value,
            ["Placeholder"] = "Select account"
        });

        var html = await fixture.HtmlAsync(root);
        Assert.Equal(label, SelectedLabel(html));
        Assert.DoesNotContain("rz-dropdown-filter-container", html);
        Assert.Equal(new[] { "Primary account", "Secondary fund" }, OptionMarkup(html).Select(PlainText));
    }

    [Fact]
    public async Task DataAndValueUpdates_ReplaceLabelsAndHandleEmptyOrBlankSelections()
    {
        await using var fixture = new Fixture();
        var root = await fixture.RenderAsync<CustomDropdown<Entry, int>>(Parameters(7));
        Assert.Equal("Zulu", SelectedLabel(await fixture.HtmlAsync(root)));

        await fixture.UpdateAsync(new() { ["Data"] = new[] { new Entry(2, "Renamed") }, ["Value"] = 2 });
        var updated = await fixture.HtmlAsync(root);
        Assert.Equal("Renamed", SelectedLabel(updated));
        Assert.Equal(new[] { "Renamed" }, OptionMarkup(updated).Select(PlainText));

        await fixture.UpdateAsync(new() { ["Data"] = new[] { new Entry(2, " ") } });
        Assert.Equal("Select account", SelectedLabel(await fixture.HtmlAsync(root)));

        await fixture.UpdateAsync(new() { ["Data"] = Array.Empty<Entry>() });
        Assert.Empty(OptionMarkup(await fixture.HtmlAsync(root)));
        Assert.Equal("Select account", SelectedLabel(await fixture.HtmlAsync(root)));

        await fixture.UpdateAsync(new() { ["Data"] = null });
        Assert.Equal("Select account", SelectedLabel(await fixture.HtmlAsync(root)));
    }

    [Fact]
    public async Task Filtering_IsCaseInsensitiveContainsAndResetsAfterDismissal()
    {
        await using var fixture = new Fixture();
        var parameters = Parameters(7);
        parameters["Searchable"] = true;
        var root = await fixture.RenderAsync<CustomDropdown<Entry, int>>(parameters);
        var dropdown = fixture.DropDown<int>();
        await fixture.Renderer.Dispatcher.InvokeAsync(dropdown.OpenPopup);
        await fixture.Renderer.Dispatcher.InvokeAsync(() => dropdown.SearchTextChanged.InvokeAsync("LPH"));
        Assert.Equal(new[] { "Alpha" }, OptionMarkup(await fixture.HtmlAsync(root)).Select(PlainText));

        await fixture.Renderer.Dispatcher.InvokeAsync(() => dropdown.SearchTextChanged.InvokeAsync("absent"));
        Assert.Empty(OptionMarkup(await fixture.HtmlAsync(root)));
        await fixture.Renderer.Dispatcher.InvokeAsync(() => dropdown.SearchTextChanged.InvokeAsync("  "));
        Assert.Equal(new[] { "Add New", "Zulu", "Alpha" }, OptionMarkup(await fixture.HtmlAsync(root)).Select(PlainText));
        await fixture.Renderer.Dispatcher.InvokeAsync(() => dropdown.KeyAsync("Escape", true));
        await fixture.Renderer.Dispatcher.InvokeAsync(dropdown.OnClose);
        await fixture.Renderer.Dispatcher.InvokeAsync(dropdown.OpenPopup);
        Assert.Equal(new[] { "Add New", "Zulu", "Alpha" }, OptionMarkup(await fixture.HtmlAsync(root)).Select(PlainText));
    }

    [Fact]
    public async Task FilterInput_UsesValidTimerAndAppliesTypedSearch()
    {
        await using var fixture = new Fixture();
        var parameters = Parameters(7);
        parameters["Searchable"] = true;
        var root = await fixture.RenderAsync<CustomDropdown<Entry, int>>(parameters);
        var dropdown = fixture.DropDown<int>();

        fixture.Js.InputValue = "LPH";
        var search = await fixture.Renderer.Dispatcher.InvokeAsync(() => dropdown.FilterAsync("LPH"));

        Assert.Equal("LPH", search);
        Assert.Equal(new[] { "Alpha" }, OptionMarkup(await fixture.HtmlAsync(root)).Select(PlainText));
    }

    [Fact]
    public async Task MouseSelectionAndReselection_NotifyOnceIncludingAddNewZero()
    {
        await using var fixture = new Fixture();
        var changes = new List<int>();
        var parameters = Parameters(7);
        parameters["ValueChanged"] = EventCallback.Factory.Create<int>(changes, (int value) => changes.Add(value));
        var root = await fixture.RenderAsync<CustomDropdown<Entry, int>>(parameters);
        var dropdown = fixture.DropDown<int>();
        await fixture.Renderer.Dispatcher.InvokeAsync(() => dropdown.ChooseAsync(dropdown.Data!.Cast<object>().First()));
        Assert.Equal(new[] { 0 }, changes);
        Assert.Equal("Add New", SelectedLabel(await fixture.HtmlAsync(root)));

        await fixture.Renderer.Dispatcher.InvokeAsync(() => dropdown.ChooseAsync(dropdown.Data!.Cast<object>().First()));
        Assert.Equal(new[] { 0, 0 }, changes);
        Assert.Contains(fixture.Js.Calls, call => call == "Radzen.closePopup");
    }

    [Theory]
    [InlineData(false, "Escape")]
    [InlineData(true, "Tab")]
    public async Task Keyboard_OpenNavigateCommitAndDismiss_UsesRadzenWithoutChangingSelectionOnDismissal(bool searchable, string dismissKey)
    {
        await using var fixture = new Fixture();
        var changes = new List<int>();
        var parameters = Parameters(0);
        parameters["Searchable"] = searchable;
        parameters["ValueChanged"] = EventCallback.Factory.Create<int>(changes, (int value) => changes.Add(value));
        var root = await fixture.RenderAsync<CustomDropdown<Entry, int>>(parameters);
        var dropdown = fixture.DropDown<int>();

        await fixture.Renderer.Dispatcher.InvokeAsync(() => dropdown.KeyAsync("Enter"));
        Assert.Empty(changes);
        Assert.True(fixture.Js.PopupOpen);
        await fixture.Renderer.Dispatcher.InvokeAsync(() => dropdown.KeyAsync("ArrowDown", searchable));
        Assert.Empty(changes);
        await fixture.Renderer.Dispatcher.InvokeAsync(() => dropdown.KeyAsync("Enter", searchable));
        Assert.Equal(new[] { 7 }, changes);
        Assert.False(fixture.Js.PopupOpen);
        Assert.Equal("Zulu", SelectedLabel(await fixture.HtmlAsync(root)));

        await fixture.Renderer.Dispatcher.InvokeAsync(dropdown.OpenPopup);
        await fixture.Renderer.Dispatcher.InvokeAsync(() => dropdown.KeyAsync("ArrowDown", searchable));
        await fixture.Renderer.Dispatcher.InvokeAsync(() => dropdown.KeyAsync(dismissKey, searchable));
        Assert.False(fixture.Js.PopupOpen);
        Assert.Equal(new[] { 7 }, changes);
        Assert.Equal("Zulu", SelectedLabel(await fixture.HtmlAsync(root)));
    }

    [Fact]
    public async Task DisabledControl_IsNotTabbableAndCannotOpenOrSelect()
    {
        await using var fixture = new Fixture();
        var changes = new List<int>();
        var parameters = Parameters(7);
        parameters["Disabled"] = true;
        parameters["ValueChanged"] = EventCallback.Factory.Create<int>(changes, (int value) => changes.Add(value));
        var root = await fixture.RenderAsync<CustomDropdown<Entry, int>>(parameters);
        var dropdown = fixture.DropDown<int>();
        await fixture.Renderer.Dispatcher.InvokeAsync(() => dropdown.KeyAsync("Enter"));
        await fixture.Renderer.Dispatcher.InvokeAsync(dropdown.OpenPopup);
        await fixture.Renderer.Dispatcher.InvokeAsync(() => dropdown.ChooseAsync(dropdown.Data!.Cast<object>().First()));
        var html = await fixture.HtmlAsync(root);
        Assert.Contains("aria-disabled=\"true\"", html);
        Assert.Matches("role=\"combobox\"[^>]*tabindex=\"-1\"", html);
        Assert.Equal("Zulu", SelectedLabel(html));
        Assert.Empty(changes);
        Assert.False(fixture.Js.PopupOpen);
    }

    private static Dictionary<string, object?> Parameters(int value) => new()
    {
        ["Data"] = new[] { new Entry(0, "Add New"), new Entry(7, "Zulu"), new Entry(2, "Alpha") },
        ["TextSelector"] = (Func<Entry, string>)(item => item.Name),
        ["ValueSelector"] = (Func<Entry, int>)(item => item.Id),
        ["Value"] = value,
        ["Placeholder"] = "Select account"
    };

    private static string[] OptionMarkup(string html) => Regex.Matches(html, "<li\\b[^>]*role=\"option\"[^>]*>.*?</li>", RegexOptions.Singleline)
        .Select(match => match.Value).ToArray();

    private static string PlainText(string html) => WebUtility.HtmlDecode(Regex.Replace(html, "<[^>]*>", string.Empty)).Trim();

    private static string SelectedLabel(string html) => PlainText(Regex.Match(html, "<span class=\"rz-dropdown-label[^\"]*\"[^>]*>(.*?)</span>", RegexOptions.Singleline).Groups[1].Value);

    public sealed class TestDropDown<T> : AdminDropDown<T>
    {
        public Task ChooseAsync(object item) => OnSelectItem(item);
        public async Task<string> FilterAsync(string text)
        {
            var searchApplied = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            var originalCallback = SearchTextChanged;
            SearchTextChanged = EventCallback.Factory.Create<string>(this, async value =>
            {
                await originalCallback.InvokeAsync(value);
                searchApplied.TrySetResult(value);
            });
            await OnFilterInput(new ChangeEventArgs { Value = text });
            return await searchApplied.Task.WaitAsync(TimeSpan.FromSeconds(5));
        }
        public Task KeyAsync(string key, bool filter = false) => filter
            ? OnFilterKeyPress(new KeyboardEventArgs { Key = key, Code = key })
            : OnKeyPress(new KeyboardEventArgs { Key = key, Code = key });
    }

    private sealed class Fixture : IAsyncDisposable, IComponentActivator
    {
        private readonly ServiceProvider services;
        private IComponent? wrapper;
        private IComponent? dropdown;
        public RecordingJs Js { get; } = new();
        public HtmlRenderer Renderer { get; }

        public Fixture()
        {
            var collection = new ServiceCollection();
            collection.AddLogging();
            collection.AddLocalization();
            collection.AddRadzenComponents();
            collection.AddSingleton<IJSRuntime>(Js);
            collection.AddSingleton<IComponentActivator>(this);
            collection.AddSingleton<NavigationManager, TestNavigation>();
            services = collection.BuildServiceProvider();
            Renderer = new HtmlRenderer(services, services.GetRequiredService<ILoggerFactory>());
        }

        public Task<Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent> RenderAsync<T>(Dictionary<string, object?> parameters) where T : IComponent =>
            Renderer.Dispatcher.InvokeAsync(() => Renderer.RenderComponentAsync<T>(ParameterView.FromDictionary(parameters)));

        public Task<string> HtmlAsync(Microsoft.AspNetCore.Components.Web.HtmlRendering.HtmlRootComponent root) => Renderer.Dispatcher.InvokeAsync(root.ToHtmlString);

        public Task UpdateAsync(Dictionary<string, object?> parameters) => Renderer.Dispatcher.InvokeAsync(() => wrapper!.SetParametersAsync(ParameterView.FromDictionary(parameters)));

        public TestDropDown<T> DropDown<T>() => Assert.IsType<TestDropDown<T>>(dropdown);

        public IComponent CreateInstance(Type componentType)
        {
            if (componentType.IsGenericType && componentType.GetGenericTypeDefinition() == typeof(AdminDropDown<>))
            {
                dropdown = (IComponent)Activator.CreateInstance(typeof(TestDropDown<>).MakeGenericType(componentType.GenericTypeArguments))!;
                return dropdown;
            }

            var component = (IComponent)Activator.CreateInstance(componentType)!;
            if (componentType.IsGenericType && componentType.GetGenericTypeDefinition() == typeof(CustomDropdown<,>)) wrapper = component;
            return component;
        }

        public async ValueTask DisposeAsync()
        {
            await Renderer.DisposeAsync();
            await services.DisposeAsync();
        }
    }

    private sealed class TestNavigation : NavigationManager
    {
        public TestNavigation() => Initialize("https://localhost/", "https://localhost/admin");
    }

    private sealed class RecordingJs : IJSRuntime
    {
        public List<string> Calls { get; } = [];
        public bool PopupOpen { get; private set; }
        public string InputValue { get; set; } = string.Empty;

        public ValueTask<T> InvokeAsync<T>(string identifier, object?[]? args)
        {
            Calls.Add(identifier);
            if (identifier is "Radzen.togglePopup" or "Radzen.openPopup") PopupOpen = true;
            if (identifier == "Radzen.closePopup") PopupOpen = false;
            object? result = identifier switch
            {
                "Radzen.popupOpened" => PopupOpen,
                "Radzen.focusListItem" => Math.Max(0, (int)args![3]! + ((bool)args[2]! ? 1 : -1)),
                "Radzen.getInputValue" => InputValue,
                "Radzen.setInputValue" => string.Empty,
                _ => default(T)
            };
            return ValueTask.FromResult(result is null ? default! : (T)result);
        }

        public ValueTask<T> InvokeAsync<T>(string identifier, CancellationToken cancellationToken, object?[]? args) => InvokeAsync<T>(identifier, args);
    }
}