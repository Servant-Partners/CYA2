using System.Diagnostics;
using Cya2.Application.Interfaces;
using Microsoft.Extensions.Logging;

namespace Cya2.Application.Services;

public readonly record struct CacheSizeSnapshot(string Cache, int Entries, long? Rows = null, long? EstimatedBytes = null);

public interface ICacheDiagnosticsSource
{
    CacheSizeSnapshot GetSizeSnapshot();
}

public enum CacheDiagnosticsEvent
{
    Periodic,
    RebuildCompleted,
    ImportCompleted,
    RollbackCompleted,
    Invalidated
}

public interface ICacheDiagnostics
{
    void LogSnapshot(CacheDiagnosticsEvent reason);
}

public static class CacheDiagnosticsExtensions
{
    public static void LogSnapshotSafely(this ICacheDiagnostics? diagnostics, CacheDiagnosticsEvent reason, ILogger logger)
    {
        if (diagnostics is null) return;
        try { diagnostics.LogSnapshot(reason); }
        catch (Exception ex)
        {
            logger.LogWarning("Cache diagnostics failed: event={Event} exceptionType={ExceptionType}", reason, ex.GetType().Name);
        }
    }
}

public sealed class CacheDiagnostics(IEnumerable<ICacheDiagnosticsSource> sources, ICacheInvalidationVersion versions, ILogger<CacheDiagnostics> logger) : ICacheDiagnostics
{
    public void LogSnapshot(CacheDiagnosticsEvent reason)
    {
        if (!logger.IsEnabled(LogLevel.Information)) return;

        logger.LogInformation("Cache diagnostics generations: event={Event} current={Generation} donations={DonationsGeneration} accounting={AccountingGeneration} metadata={MetadataGeneration} contacts={ContactsGeneration} authorization={AuthorizationGeneration}",
            reason, versions.Current, versions.Donations, versions.Accounting, versions.AccountMetadata, versions.DonorContacts, versions.Authorization);

        foreach (var source in sources)
        {
            try
            {
                var snapshot = source.GetSizeSnapshot();
                logger.LogInformation("Cache diagnostics: event={Event} cache={Cache} entries={Entries} rows={Rows} estimatedBytes={EstimatedBytes}",
                    reason, snapshot.Cache, snapshot.Entries, snapshot.Rows, snapshot.EstimatedBytes);
            }
            catch (Exception ex)
            {
                logger.LogWarning("Cache diagnostics source failed: event={Event} source={Source} exceptionType={ExceptionType}",
                    reason, source.GetType().Name, ex.GetType().Name);
            }
        }

        try
        {
            using var process = Process.GetCurrentProcess();
            logger.LogInformation("Cache diagnostics memory: event={Event} processWorkingSetBytes={ProcessWorkingSetBytes} managedMemoryBytes={ManagedMemoryBytes}",
                reason, process.WorkingSet64, GC.GetTotalMemory(false));
        }
        catch (Exception ex)
        {
            logger.LogWarning("Cache diagnostics memory sampling failed: event={Event} exceptionType={ExceptionType}", reason, ex.GetType().Name);
        }
    }
}