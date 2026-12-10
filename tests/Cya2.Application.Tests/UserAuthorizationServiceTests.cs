using Cya2.Application.Services;
using Cya2.Core.Entities;
using Cya2.Core.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging;
using Xunit;

namespace Cya2.Application.Tests;

public sealed class UserAuthorizationServiceTests
{
    [Fact]
    public async Task AuthorizationTimings_ReportPhasesWithoutUserOrAccountValues()
    {
        var user = new User { Id = 7, Email = "sensitive-identity@example.test", Name = "Sensitive Profile", AuthLevel = "User" };
        var access = new FakeAccountAccessRepository(new()) { Accounts = [new Account { AccountId = 12, Fund = "Sensitive Fund" }] };
        var logger = new RecordingLogger();
        var service = new UserAuthorizationService(new FakeUserRepository(user), access, logger);

        Assert.True((await service.ValidateAccountAccessAsync(user.Email, "Sensitive Fund")).IsAuthorized);

        Assert.Contains(logger.Messages, message => message.Contains("operation=Authorization.AccountSelection", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message => message.Contains("phase=by-email-query-response", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message => message.Contains("phase=membership-query-response", StringComparison.Ordinal));
        Assert.All(logger.Messages, message =>
        {
            Assert.DoesNotContain(user.Email, message);
            Assert.DoesNotContain(user.Name, message);
            Assert.DoesNotContain("Sensitive Fund", message);
        });
        Assert.NotEmpty(logger.Timings);
        Assert.All(logger.Timings, timing =>
        {
            Assert.True(timing.PhaseMs >= 0);
            Assert.True(timing.ElapsedMs >= timing.PhaseMs);
        });
    }

    [Fact]
    public async Task AuthorizationTimings_RecordFailedQueryDurationAndPreserveTheException()
    {
        var pending = new TaskCompletionSource<User?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var logger = new RecordingLogger();
        var service = new UserAuthorizationService(new FakeUserRepository(null) { Pending = pending }, new FakeAccountAccessRepository(new()), logger);
        var validation = service.ValidateUserAsync("7");
        Assert.DoesNotContain(logger.Messages, message => message.Contains("phase=by-id-query-response", StringComparison.Ordinal));
        var failure = new TimeoutException("Sensitive diagnostic detail");
        pending.SetException(failure);

        Assert.Same(failure, await Assert.ThrowsAsync<TimeoutException>(() => validation));
        Assert.Contains(logger.Messages, message => message.Contains("phase=query-failed", StringComparison.Ordinal));
        Assert.Contains(logger.Messages, message => message.Contains("ExceptionType=TimeoutException", StringComparison.Ordinal));
        Assert.DoesNotContain(logger.Messages, message => message.Contains("Sensitive diagnostic detail", StringComparison.Ordinal));
    }

    [Fact]
    public async Task ValidateUserAsync_RejectsDeletedUser()
    {
        var service = CreateService(null, new Dictionary<int, HashSet<int>>());

        var result = await service.ValidateUserAsync("deleted@example.test");

        Assert.False(result.IsAuthorized);
        Assert.False(result.UserExists);
    }

    [Fact]
    public async Task ValidateUserAsync_UsesCurrentDatabaseRole()
    {
        var user = new User { Id = 7, Email = "admin@example.test", AuthLevel = "User" };
        var service = CreateService(user, new Dictionary<int, HashSet<int>>());

        var result = await service.ValidateUserAsync("7");

        Assert.True(result.IsAuthorized);
        Assert.False(result.IsAdmin);
        Assert.False(result.CanAccessAllAccounts);
    }

    [Fact]
    public async Task ValidateUserAsync_RejectsAdminAfterDatabaseDowngrade()
    {
        var user = new User { Id = 7, Email = "admin@example.test", AuthLevel = "User" };
        var service = CreateService(user, new Dictionary<int, HashSet<int>>());

        var result = await service.ValidateUserAsync("7");

        Assert.True(result.IsAuthorized);
        Assert.False(result.IsAdmin);
        Assert.False(result.CanAccessAllAccounts);
    }

    [Fact]
    public async Task ValidateAccountAccessAsync_RejectsRevokedAccount()
    {
        var user = new User { Id = 7, Email = "user@example.test", AuthLevel = "User" };
        var service = CreateService(user, new Dictionary<int, HashSet<int>> { [7] = [12] });

        var result = await service.ValidateAccountAccessAsync("7", 13);

        Assert.False(result.IsAuthorized);
        Assert.True(result.UserExists);
    }

    [Fact]
    public async Task ValidateAccountAccessAsync_PreservesUnrelatedCurrentMembership()
    {
        var user = new User { Id = 7, Email = "user@example.test", AuthLevel = "User" };
        var service = CreateService(user, new Dictionary<int, HashSet<int>> { [7] = [12, 14] });

        var revoked = await service.ValidateAccountAccessAsync("7", 13);
        var current = await service.ValidateAccountAccessAsync("7", 14);

        Assert.False(revoked.IsAuthorized);
        Assert.True(current.IsAuthorized);
    }

    [Fact]
    public async Task ValidateAccountAccessAsync_AllowsCurrentAccountMembership()
    {
        var user = new User { Id = 7, Email = "user@example.test", AuthLevel = "User" };
        var service = CreateService(user, new Dictionary<int, HashSet<int>> { [7] = [12] });

        var result = await service.ValidateAccountAccessAsync("7", 12);

        Assert.True(result.IsAuthorized);
    }

    [Fact]
    public async Task InternAuthorization_UsesCurrentlyLinkedInternAccount()
    {
        var user = new User { Id = 7, Name = "Different Profile", AuthLevel = "User" };
        var access = new FakeAccountAccessRepository(new Dictionary<int, HashSet<int>>())
        {
            Accounts = [new Account { AccountId = 12, Fund = "Intern: internal-label", AccountKind = "Intern", InternSourceId = "000AbC", DisplayName = "Jane Doe" }]
        };
        var service = new UserAuthorizationService(new FakeUserRepository(user), access, NullLogger<UserAuthorizationService>.Instance);

        Assert.True((await service.ValidateAccountAccessAsync("7", "000AbC")).IsAuthorized);
        Assert.True((await service.ValidateAccountAccessAsync("7", "Intern: internal-label")).IsAuthorized);
        Assert.False((await service.ValidateAccountAccessAsync("7", "000abc")).IsAuthorized);
        Assert.False((await service.ValidateAccountAccessAsync("7", "Jane Doe")).IsAuthorized);
        Assert.False((await service.ValidateAccountAccessAsync("7", "Different Profile")).IsAuthorized);
        access.Accounts.Clear();
        Assert.False((await service.ValidateAccountAccessAsync("7", "000AbC")).IsAuthorized);
    }

    private static UserAuthorizationService CreateService(User? user, Dictionary<int, HashSet<int>> memberships)
    {
        return new UserAuthorizationService(
            new FakeUserRepository(user),
            new FakeAccountAccessRepository(memberships),
            NullLogger<UserAuthorizationService>.Instance);
    }

    private sealed class FakeUserRepository : IUserRepository
    {
        private readonly User? _user;
        public TaskCompletionSource<User?>? Pending { get; set; }
        public FakeUserRepository(User? user) => _user = user;
        public Task<User?> GetByIdAsync(int id) => Pending?.Task ?? Task.FromResult(_user?.Id == id ? _user : null);
        public Task<User?> GetByEmailAsync(string email) => Task.FromResult(_user?.Email.Equals(email, StringComparison.OrdinalIgnoreCase) == true ? _user : null);
        public Task<User?> GetByExternalIdAsync(string externalId) => Task.FromResult(_user?.GoogleId == externalId ? _user : null);
        public Task<List<User>> GetActiveUsersAsync() => Task.FromResult(_user is null ? new List<User>() : new List<User> { _user });
        public Task<List<User>> GetAllAsync() => GetActiveUsersAsync();
        public Task<User> AddAsync(User entity) => Task.FromResult(entity);
        public Task<User> UpdateAsync(User entity) => Task.FromResult(entity);
        public Task DeleteAsync(int id) => Task.CompletedTask;
        public Task<bool> ExistsAsync(int id) => Task.FromResult(_user?.Id == id);
        public Task<bool> ExistsAsync(string email) => Task.FromResult(_user?.Email.Equals(email, StringComparison.OrdinalIgnoreCase) == true);
    }

    private sealed class FakeAccountAccessRepository : IUserAccountAccessRepository
    {
        private readonly Dictionary<int, HashSet<int>> _memberships;
        public List<Account> Accounts { get; set; } = [];
        public FakeAccountAccessRepository(Dictionary<int, HashSet<int>> memberships) => _memberships = memberships;
        public Task<bool> HasAccessAsync(int userId, int accountId) => Task.FromResult(_memberships.TryGetValue(userId, out var accounts) && accounts.Contains(accountId));
        public Task<List<Account>> GetUserAccountsAsync(int userId) => Task.FromResult(Accounts.ToList());
        public Task<List<User>> GetAccountUsersAsync(int accountId) => Task.FromResult(new List<User>());
        public Task<Dictionary<int, List<int>>> GetAccountUserIdsAsync() => Task.FromResult(new Dictionary<int, List<int>>());
        public Task<Account?> GetAccountByIdAsync(int accountId) => Task.FromResult<Account?>(null);
        public Task<bool> GrantAccessAsync(int userId, int accountId) => Task.FromResult(true);
        public Task<bool> RevokeAccessAsync(int userId, int accountId) => Task.FromResult(true);
        public Task<bool> RevokeAllAccessAsync(int userId) => Task.FromResult(true);
        public Task<int> GetUserAccountCountAsync(int userId) => Task.FromResult(0);
        public Task<bool> SetUserDefaultAccountAsync(int userId, int? accountId) => Task.FromResult(true);
    }

    private sealed class RecordingLogger : ILogger<UserAuthorizationService>
    {
        public List<string> Messages { get; } = [];
        public List<(double PhaseMs, double ElapsedMs)> Timings { get; } = [];
        public bool IsEnabled(LogLevel logLevel) => true;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            Messages.Add(formatter(state, exception));
            if (state is IEnumerable<KeyValuePair<string, object?>> values)
            {
                var fields = values.ToDictionary(value => value.Key, value => value.Value);
                if (fields.TryGetValue("PhaseMs", out var phase) && phase is double phaseMs
                    && fields.TryGetValue("ElapsedMs", out var elapsed) && elapsed is double elapsedMs)
                    Timings.Add((phaseMs, elapsedMs));
            }
        }
    }
}
