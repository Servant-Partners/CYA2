using Cya2.Application.DTOs;
using Cya2.Core.Entities;
using Cya2.Core.Utilities;

namespace Cya2.Application.Services;

internal static class DonorSelectionScope
{
    public static List<string> ResolveFunds(AccountOptionDto account, IEnumerable<SubAccount> subAccounts, string selection)
    {
        if (!string.IsNullOrWhiteSpace(account.InternName))
            return Is(selection, "All") || Is(selection, "Primary")
                ? [InternAccountUtility.BuildInternFund(account.InternName)] : [];

        var subs = subAccounts.ToList();
        var primary = new[] { account.Fund }.Concat(subs.Where(sub => sub.IsMerged()).Select(sub => sub.SubFund));
        if (Is(selection, "Primary")) return NormalizeFunds(primary);
        if (Is(selection, "All")) return NormalizeFunds(primary.Concat(subs.Where(sub => sub.IsSeparate()).Select(sub => sub.SubFund)));
        if (selection.StartsWith("Sub_", StringComparison.OrdinalIgnoreCase) && int.TryParse(selection[4..], out var id))
            return NormalizeFunds(subs.Where(sub => sub.IsSeparate() && sub.Id == id).Select(sub => sub.SubFund));
        return [];
    }

    public static List<string> NormalizeFunds(IEnumerable<string> funds)
        => funds.Where(fund => !string.IsNullOrWhiteSpace(fund)).Select(fund => fund.Trim())
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    public static string BuildFundsSignature(IEnumerable<string> funds)
        => "funds|" + string.Join("||", funds.OrderBy(fund => fund, StringComparer.OrdinalIgnoreCase));

    public static string AccountSignature(AccountOptionDto account, IEnumerable<string> funds)
        => $"account:{account.AccountId}|intern:{account.InternName?.Length ?? 0}:{account.InternName}|{BuildFundsSignature(funds)}";

    private static bool Is(string value, string expected) => string.Equals(value, expected, StringComparison.OrdinalIgnoreCase);
}