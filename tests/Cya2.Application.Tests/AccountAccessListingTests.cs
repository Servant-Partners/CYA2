using System.Reflection;
using Cya2.Application.Interfaces;
using Cya2.Application.Services;
using Cya2.Core.Entities;
using Cya2.Core.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cya2.Application.Tests;

public sealed class AccountAccessListingTests
{
    [Theory]
    [InlineData("Admin")]
    [InlineData("Viewer")]
    [InlineData(" admin ")]
    [InlineData(" VIEWER ")]
    public async Task AssignedGlobalUsersAreExcludedWhileOrdinaryUsersRemain(string globalLevel)
    {
        var fixture = new Fixture();
        fixture.Repository.Users =
        [
            User(1, "Global user", globalLevel),
            User(2, "Zulu", "User"),
            User(3, "Alpha", "User"),
            User(3, "Alpha", "User")
        ];

        var users = await fixture.Service.GetUsersWithAccessAsync(42);

        Assert.Equal([3, 2], users.Select(user => user.Id));
        Assert.Equal(["Alpha", "Zulu"], users.Select(user => user.Name));
        Assert.All(users, user => Assert.Equal("User", user.AuthLevel));
        Assert.Equal("user3@example.test", users[0].Email);
        Assert.Equal([42], fixture.Repository.RequestedAccounts);
    }

    [Fact]
    public async Task OnlyGlobalAssignmentsProduceAnEmptyList()
    {
        var fixture = new Fixture();
        fixture.Repository.Users = [User(1, "Admin", "Admin"), User(2, "Viewer", "Viewer")];

        Assert.Empty(await fixture.Service.GetUsersWithAccessAsync(42));
    }

    [Fact]
    public async Task InvalidDisplayRecordsAreExcludedWithoutLosingValidAssignments()
    {
        var fixture = new Fixture();
        fixture.Repository.Users =
        [
            User(0, "Invalid ID", "User"),
            User(1, " ", "User"),
            new() { Id = 2, Name = "Missing email", Email = " ", AuthLevel = "User" },
            User(3, "Assigned user", "User")
        ];

        Assert.Equal(3, Assert.Single(await fixture.Service.GetUsersWithAccessAsync(42)).Id);
    }

    [Theory]
    [InlineData(0, true, true)]
    [InlineData(-1, true, true)]
    [InlineData(42, false, true)]
    [InlineData(42, true, false)]
    public async Task InvalidOrUnauthorizedAccountDoesNotReadAssignments(int accountId, bool admin, bool accountExists)
    {
        var fixture = new Fixture();
        fixture.Admin.Allowed = admin;
        fixture.Repository.AccountExists = accountExists;

        Assert.Empty(await fixture.Service.GetUsersWithAccessAsync(accountId));
        Assert.Empty(fixture.Repository.RequestedAccounts);
    }

    [Fact]
    public async Task CancellationPropagatesWithoutReadingAssignments()
    {
        var fixture = new Fixture();
        using var cancellation = new CancellationTokenSource();
        cancellation.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            fixture.Service.GetUsersWithAccessAsync(42, cancellation.Token));
        Assert.Empty(fixture.Repository.RequestedAccounts);
    }

    private static User User(int id, string name, string level)
        => new() { Id = id, Name = name, Email = $"user{id}@example.test", AuthLevel = level };

    private sealed class Fixture
    {
        public RepositoryProxy Repository { get; }
        public AdminContext Admin { get; } = new();
        public AccountAccessListingService Service { get; }

        public Fixture()
        {
            var assignments = DispatchProxy.Create<IUserAccountAccessRepository, RepositoryProxy>();
            Repository = (RepositoryProxy)assignments;
            var accounts = DispatchProxy.Create<IAccountRepository, RepositoryProxy>();
            ((RepositoryProxy)accounts).Owner = Repository;
            Service = new(assignments, accounts, Admin, NullLogger<AccountAccessListingService>.Instance);
        }
    }

    public class RepositoryProxy : DispatchProxy
    {
        public RepositoryProxy? Owner { get; set; }
        public bool AccountExists { get; set; } = true;
        public List<User> Users { get; set; } = [];
        public List<int> RequestedAccounts { get; } = [];

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (Owner is not null) return Owner.Invoke(method, args);
            if (method!.Name == nameof(IAccountRepository.GetByIdAsync))
                return Task.FromResult<Account?>(AccountExists ? new() { AccountId = (int)args![0]! } : null);
            if (method.Name == nameof(IUserAccountAccessRepository.GetAccountUsersAsync))
            {
                RequestedAccounts.Add((int)args![0]!);
                return Task.FromResult(Users);
            }
            throw new InvalidOperationException("Unexpected repository call: " + method.Name);
        }
    }

    private sealed class AdminContext : IAdminAuthorizationContext
    {
        public bool Allowed { get; set; } = true;
        public Task<bool> IsCurrentUserAdminAsync() => Task.FromResult(Allowed);
        public Task<int?> GetCurrentAdminUserIdAsync() => throw new NotSupportedException();
    }
}
