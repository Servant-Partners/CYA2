using Cya2.Application.Interfaces;
using Cya2.Application.Services;
using Cya2.Core.Entities;
using Cya2.Core.Interfaces;
using cya2.Services.Imports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Cya2.Web.Tests;

public sealed class ImportWorkQueueAdmissionTests
{
    [Fact]
    public async Task RejectsThirdAdmissionWithoutWaiting()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var queue = new ImportWorkQueue(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ImportWorkQueue>.Instance);
        await queue.EnqueueAsync(Item("one"));
        await queue.EnqueueAsync(Item("two"));
        await Assert.ThrowsAsync<ImportUploadCapacityException>(() => queue.EnqueueAsync(Item("three")).AsTask());
    }

    [Fact]
    public async Task CancellationRequiresMatchingOwnerAndAdmittedProgressId()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var queue = new ImportWorkQueue(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ImportWorkQueue>.Instance);
        await queue.EnqueueAsync(Item("one"));
        Assert.False(queue.RequestCancellation("one", 2));
        Assert.False(queue.RequestCancellation("missing", 1));
        Assert.True(queue.RequestCancellation("one", 1));
    }

    [Fact]
    public async Task CancelledQueuedImportDoesNotInvokeProcessorAndReportsCancellation()
    {
        var progressId = Guid.NewGuid().ToString("N");
        var processor = new BlockingProcessor();
        var progress = new TerminalProgress();
        var audit = new RecordingAudit();
        using var services = Services(processor, progress, audit);
        using var queue = new ImportWorkQueue(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ImportWorkQueue>.Instance);
        await queue.EnqueueAsync(Item(progressId));
        Assert.False(queue.RequestCancellation(progressId, 2));
        Assert.True(queue.RequestCancellation(progressId, 1));

        try
        {
            await queue.StartAsync(CancellationToken.None);
            await progress.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.False(processor.Entered.Task.IsCompleted);
            Assert.Equal(progressId, progress.ProgressId);
            Assert.Equal("Import cancelled before publication completed.", progress.Status);
            Assert.Equal(new[] { progress.Status }, progress.Errors);
            Assert.Equal((1, AuditEventTypes.DonationImportFailed, AuditOutcomes.Cancelled), Assert.Single(audit.Events));
        }
        finally
        {
            await queue.StopAsync(CancellationToken.None);
        }
        Assert.False(queue.RequestCancellation(progressId, 1));
    }

    [Fact]
    public async Task CancellingRunningImportSignalsProcessorAndReportsCancellation()
    {
        var progressId = Guid.NewGuid().ToString("N");
        var processor = new BlockingProcessor();
        var progress = new TerminalProgress();
        var audit = new RecordingAudit();
        using var services = Services(processor, progress, audit);
        using var queue = new ImportWorkQueue(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ImportWorkQueue>.Instance);
        await queue.EnqueueAsync(Item(progressId));
        try
        {
            await queue.StartAsync(CancellationToken.None);
            var token = await processor.Entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.True(token.CanBeCanceled);
            Assert.False(queue.RequestCancellation(progressId, 2));
            Assert.False(queue.RequestCancellation("missing", 1));
            Assert.False(token.IsCancellationRequested);
            Assert.True(queue.RequestCancellation(progressId, 1));
            await progress.Completed.Task.WaitAsync(TimeSpan.FromSeconds(5));

            Assert.True(token.IsCancellationRequested);
            Assert.False(processor.Published);
            Assert.Equal(progressId, progress.ProgressId);
            Assert.Equal("Import cancelled before publication completed.", progress.Status);
            Assert.Equal(new[] { progress.Status }, progress.Errors);
            Assert.Equal((1, AuditEventTypes.DonationImportFailed, AuditOutcomes.Cancelled), Assert.Single(audit.Events));
        }
        finally
        {
            await queue.StopAsync(CancellationToken.None);
        }
        Assert.False(queue.RequestCancellation(progressId, 1));
    }

    [Fact]
    public async Task OversizedAdmissionDoesNotConsumeCapacity()
    {
        using var services = new ServiceCollection().BuildServiceProvider();
        using var queue = new ImportWorkQueue(services.GetRequiredService<IServiceScopeFactory>(), NullLogger<ImportWorkQueue>.Instance);
        await Assert.ThrowsAsync<ImportUploadCapacityException>(() => queue.EnqueueAsync(Item("large") with { Data = new byte[2 * ImportUploadOptions.DefaultMaximumUploadBytes + 1] }).AsTask());
        await queue.EnqueueAsync(Item("one"));
        await queue.EnqueueAsync(Item("two"));
    }

    private static ImportWorkItem Item(string progressId) => new("donations", "preview", progressId, 1, new byte[10]);

    private static ServiceProvider Services(BlockingProcessor processor, TerminalProgress progress, RecordingAudit audit)
        => new ServiceCollection()
            .AddSingleton<IUserRepository, AdminUserRepository>()
            .AddSingleton<IImportProcessor>(processor)
            .AddSingleton<IImportProgressService>(progress)
            .AddSingleton<IAuditEventService>(audit)
            .BuildServiceProvider();

    private sealed class BlockingProcessor : IImportProcessor
    {
        public string ImportType => "donations";
        public TaskCompletionSource<CancellationToken> Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool Published { get; private set; }
        public async Task<ImportResult> ProcessAsync(Stream file, string progressId, CancellationToken cancellationToken)
        {
            Entered.TrySetResult(cancellationToken);
            await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
            Published = true;
            return new ImportResult { PublicationCommitted = true };
        }
    }

    private sealed class TerminalProgress : IImportProgressService
    {
        public TaskCompletionSource Completed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string? ProgressId { get; private set; }
        public string? Status { get; private set; }
        public List<string> Errors { get; } = [];
        public void Start(string id, string importType, string ownerUserId) { }
        public void AddStep(string id, string stepName, string status = "Starting...") { }
        public void UpdateStep(string id, string stepName, string status, string? details = null) { }
        public void CompleteStep(string id, string stepName, string completionStatus, string? details = null) { }
        public void Report(string id, int totalRows, int insertedRows, int failedRows, string? status = null) { }
        public void SetExpected(string id, int expectedRows) { }
        public void SetStatus(string id, string status) { ProgressId = id; Status = status; }
        public void AddErrors(string id, IEnumerable<string> errors) => Errors.AddRange(errors);
        public void Complete(string id) => Completed.TrySetResult();
    }

    private sealed class RecordingAudit : IAuditEventService
    {
        public List<(int? Actor, string Event, string Outcome)> Events { get; } = [];
        public Task RecordAsync(int? actorUserId, string eventType, string outcome, string? traceId = null, int? itemCount = null, CancellationToken cancellationToken = default)
        {
            Events.Add((actorUserId, eventType, outcome));
            return Task.CompletedTask;
        }
    }

    private sealed class AdminUserRepository : IUserRepository
    {
        public Task<User?> GetByIdAsync(int id) => Task.FromResult<User?>(new User { Id = id, AuthLevel = "Admin" });
        public Task<User?> GetByEmailAsync(string email) => throw new NotImplementedException();
        public Task<User?> GetByExternalIdAsync(string externalId) => throw new NotImplementedException();
        public Task<List<User>> GetActiveUsersAsync() => throw new NotImplementedException();
        public Task<bool> ExistsAsync(string email) => throw new NotImplementedException();
        public Task<List<User>> GetAllAsync() => throw new NotImplementedException();
        public Task<User> AddAsync(User entity) => throw new NotImplementedException();
        public Task<User> UpdateAsync(User entity) => throw new NotImplementedException();
        public Task DeleteAsync(int id) => throw new NotImplementedException();
        public Task<bool> ExistsAsync(int id) => throw new NotImplementedException();
    }
}
