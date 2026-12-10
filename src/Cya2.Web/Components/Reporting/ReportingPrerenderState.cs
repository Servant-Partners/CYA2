using Cya2.Application.DTOs;
using Cya2.Application.Interfaces;
using Microsoft.AspNetCore.Components;
using Cya2.Application.Diagnostics;

namespace cya2.Components.Reporting;

public sealed class ReportingPrerenderState<TData> where TData : class
{
    public string UserId { get; set; } = string.Empty;
    public int AccountId { get; set; }
    public UserAccountContextAccount? WarmupAccount { get; set; }
    public string RequestedAccount { get; set; } = string.Empty;
    public string SelectedAccount { get; set; } = string.Empty;
    public string SubAccount { get; set; } = string.Empty;
    public DateTime StartDate { get; set; }
    public DateTime EndDate { get; set; }
    public DateRangePreset Preset { get; set; }
    public long DataVersion { get; set; }
    public bool CanSearchAccounts { get; set; }
    public TData? Data { get; set; }

    public static ReportingPrerenderState<TData> Capture(TData data, string userId, AccountOptionDto account,
        string requestedAccount, string subAccount, DateRangeStateDto range, long version, bool canSearchAccounts)
        => new()
        {
            UserId = userId,
            AccountId = account.AccountId,
            WarmupAccount = new()
            {
                AccountId = account.AccountId,
                Fund = account.Fund,
                AccountingClass = account.AccountingClass,
                AccountNumber = account.AccountNumber,
                InternName = account.InternName,
                Overhead = account.Overhead
            },
            RequestedAccount = requestedAccount,
            SelectedAccount = account.SelectionKey,
            SubAccount = subAccount,
            StartDate = range.StartDate,
            EndDate = range.EndDate,
            Preset = range.SelectedPreset,
            DataVersion = version,
            CanSearchAccounts = canSearchAccounts,
            Data = data
        };

    public static async Task<TData?> TryRestoreAsync(PersistentComponentState persistence, string key,
        IUserAuthorizationService authorization, ICacheInvalidationVersion versions, IUserOverflowWarmupService overflowWarmup, ILogger logger, string userId,
        string requestedAccount, string subAccount, DateRangeStateDto range, ReportingPrerenderState<TData>? pendingState = null,
        bool warmOverflow = true)
    {
        using var timing = new LoadTiming(logger, "Reporting.Handoff");
        var saved = pendingState;
        if (saved is null && !persistence.TryTakeFromJson(key, out saved))
        {
            timing.Mark("state-missing");
            return null;
        }
        if (saved is null || saved.Data is null || saved.WarmupAccount is not { } warmupAccount
            || warmupAccount.AccountId != saved.AccountId
            || !string.Equals(saved.UserId, userId, StringComparison.Ordinal)
            || !(string.Equals(saved.RequestedAccount, requestedAccount, StringComparison.Ordinal)
                || string.Equals(saved.SelectedAccount, requestedAccount, StringComparison.Ordinal))
            || !string.Equals(saved.SubAccount, subAccount, StringComparison.Ordinal)
            || saved.StartDate.Date != range.StartDate.Date || saved.EndDate.Date != range.EndDate.Date
            || saved.Preset != range.SelectedPreset || saved.DataVersion != versions.Current)
        {
            timing.Mark("state-mismatch");
            return null;
        }

        var current = await authorization.ValidateAccountAccessAsync(userId, saved.AccountId);
        timing.Mark("authorization-response");
        if (!current.IsAuthorized || current.CanAccessAllAccounts != saved.CanSearchAccounts
            || saved.DataVersion != versions.Current)
        {
            timing.Mark("authorization-or-generation-rejected");
            return null;
        }

        if (warmOverflow)
            await overflowWarmup.WarmAsync(warmupAccount, userId, new(saved.StartDate, saved.EndDate));
        timing.Mark(warmOverflow
            ? saved.DataVersion == versions.Current ? "prefetch-completed-state-reused" : "prefetch-completed-state-stale"
            : saved.DataVersion == versions.Current ? "state-reused" : "state-stale");
        return saved.DataVersion == versions.Current ? saved.Data : null;
    }
}