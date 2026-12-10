using System.Diagnostics;
using Cya2.Application.Diagnostics;
using Microsoft.AspNetCore.Components;

namespace cya2.Components.Reporting;

public abstract class ReportingPageBase<TData> : ComponentBase, IDisposable where TData : class
{
    [Inject] protected PersistentComponentState PersistentState { get; set; } = default!;
    [Inject] protected ILoggerFactory LoggerFactory { get; set; } = default!;

    protected abstract string PrerenderKey { get; }
    protected abstract Task InitializePageAsync();
    protected bool IsPageInitializing { get; private set; }
    protected bool IsPageDisposed { get; private set; }
    protected ILogger PageLogger => logger ??= LoggerFactory.CreateLogger(GetType().FullName!);

    private readonly string loadId = Guid.NewGuid().ToString("N");
    private ILogger? logger;
    private Task? initialization;
    private ReportingPrerenderState<TData>? pendingState;
    private bool deferInitialRender;
    private LoadTiming? timing;
    private long started;
    private bool readyRenderLogged;

    public override async Task SetParametersAsync(ParameterView parameters)
    {
        if (IsPageDisposed) return;
        if (initialization is null && RendererInfo.IsInteractive
            && PersistentState.TryTakeFromJson<ReportingPrerenderState<TData>>(PrerenderKey, out var saved)
            && saved is not null)
        {
            pendingState = saved;
            deferInitialRender = true;
        }

        if (deferInitialRender && initialization?.IsCompleted != true)
        {
            // Preserve the existing SSR DOM while authorizing; never apply saved data before authorization.
            var snapshot = ParameterView.FromDictionary(new Dictionary<string, object?>(parameters.ToDictionary()));
            snapshot.SetParameterProperties(this);
            await OnInitializedAsync();
            if (IsPageDisposed) return;
            await base.SetParametersAsync(snapshot);
            return;
        }

        await base.SetParametersAsync(parameters);
    }

    protected sealed override Task OnInitializedAsync() => initialization ??= InitializeTrackedAsync();

    private async Task InitializeTrackedAsync()
    {
        started = Stopwatch.GetTimestamp();
        IsPageInitializing = true;
        using var scope = PageLogger.BeginScope("PageLoadId={PageLoadId} RenderMode={RenderMode}",
            loadId, RendererInfo.IsInteractive ? "interactive" : "prerender");
        using var loadTiming = new LoadTiming(PageLogger, GetType().Name + ".Initialize");
        timing = loadTiming;
        try
        {
            await InitializePageAsync();
            loadTiming.Mark("initialization-completed");
        }
        finally
        {
            IsPageInitializing = false;
            timing = null;
        }
    }

    protected ReportingPrerenderState<TData>? TakePendingState()
    {
        var saved = pendingState;
        pendingState = null;
        return saved;
    }

    protected void MarkLoadPhase(string phase) => timing?.Mark(phase);

    public virtual void Dispose() => IsPageDisposed = true;

    protected override Task OnAfterRenderAsync(bool firstRender)
    {
        if (firstRender || (!IsPageInitializing && !readyRenderLogged))
        {
            PageLogger.LogInformation("Reporting render acknowledged: pageLoadId={PageLoadId}, firstRender={FirstRender}, initializing={Initializing}, elapsedMs={ElapsedMs:F1}",
                loadId, firstRender, IsPageInitializing, Stopwatch.GetElapsedTime(started).TotalMilliseconds);
            readyRenderLogged = !IsPageInitializing;
        }
        return Task.CompletedTask;
    }
}