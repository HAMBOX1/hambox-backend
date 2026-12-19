using HAMBOX.Application.Abstractions;
using HAMBOX.Application.BackgroundJobs;
using HAMBOX.Application.PlatformSettings;
using HAMBOX.Modules.Commerce.Application.Abstractions;
using HAMBOX.Modules.Commerce.Domain.Operations;
using HAMBOX.Modules.Commerce.Infrastructure.BackgroundJobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace HAMBOX.Modules.Commerce.Infrastructure.Services;

/// <summary>
/// The default background-job engine: a polling <see cref="BackgroundService"/> that claims queued
/// <see cref="OperationalJob"/> rows and dispatches each to the <see cref="IBackgroundJobHandler"/>
/// registered for its job type. This class — plus <see cref="OperationalJobQueue"/> and the recurring-job
/// registry — is the only place that knows jobs are stored in SQL and polled; every handler and every
/// caller of <see cref="IBackgroundJobScheduler"/>/<see cref="IRecurringJobScheduler"/> is unaware of it.
/// </summary>
internal sealed class OperationalJobWorker(
    IServiceScopeFactory scopeFactory,
    IWorkerRuntimeState workerState,
    IRecurringJobScheduler recurringJobScheduler,
    IJobQueueNotifier jobQueueNotifier,
    ILogger<OperationalJobWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        workerState.MarkStarted();
        RegisterBuiltInRecurringJobs();
        logger.LogInformation("Operational job worker {WorkerId} started", workerState.WorkerId);

        while (!stoppingToken.IsCancellationRequested)
        {
            var delaySeconds = 30;
            try
            {
                workerState.Heartbeat();
                workerState.MarkTick();

                using var scope = scopeFactory.CreateScope();
                var platformSettings = scope.ServiceProvider.GetRequiredService<IPlatformSettingsProvider>();
                var queue = scope.ServiceProvider.GetRequiredService<IOperationalJobQueue>();
                var scheduler = scope.ServiceProvider.GetRequiredService<IBackgroundJobScheduler>();
                var recurringJobs = scope.ServiceProvider.GetRequiredService<IRecurringJobRegistry>();
                var commerceDb = scope.ServiceProvider.GetRequiredService<ICommerceDbContext>();

                var queueSettings = await platformSettings.GetAsync<QueueSettingsPayload>(
                    PlatformSettingsCategoryKeys.Queue,
                    stoppingToken);
                delaySeconds = Math.Clamp(queueSettings.WorkerIntervalSeconds, 5, 300);

                var retrySettings = await platformSettings.GetAsync<RetryPoliciesSettingsPayload>(
                    PlatformSettingsCategoryKeys.RetryPolicies,
                    stoppingToken);

                await EnsureRecurringJobsAsync(scheduler, recurringJobs, commerceDb, stoppingToken);

                var batch = await queue.ClaimNextBatchAsync(
                    workerState.WorkerId,
                    Math.Clamp(queueSettings.BatchSize, 1, 50),
                    stoppingToken);

                foreach (var job in batch)
                {
                    await ProcessJobAsync(scope.ServiceProvider, job, retrySettings, stoppingToken);
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Operational job worker tick failed");
            }

            try
            {
                await DelayOrWakeEarlyAsync(TimeSpan.FromSeconds(delaySeconds), stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }

        workerState.MarkStopped();
        logger.LogInformation("Operational job worker {WorkerId} stopped", workerState.WorkerId);
    }

    /// <summary>
    /// Declares Commerce's own periodic jobs through <see cref="IRecurringJobScheduler"/> — the same
    /// call any other module would make from its own Infrastructure extension. Kept here (rather than
    /// resolved during DI registration) because the scheduler is a runtime singleton that must be the
    /// one instance the app actually built, not one built by a throwaway <c>IServiceCollection</c> provider.
    /// </summary>
    internal void RegisterBuiltInRecurringJobs()
    {
        recurringJobScheduler.Register(new RecurringJobDefinition(
            "commerce.expire-inventory-reservations", OperationalJobTypes.ExpireInventoryReservations, TimeSpan.FromMinutes(5)));
        recurringJobScheduler.Register(new RecurringJobDefinition(
            "commerce.health-probe", OperationalJobTypes.HealthProbe, TimeSpan.FromMinutes(5), Priority: BackgroundJobPriority.Low));
        recurringJobScheduler.Register(new RecurringJobDefinition(
            "commerce.generate-operational-alerts", OperationalJobTypes.GenerateOperationalAlerts, TimeSpan.FromMinutes(5)));
        recurringJobScheduler.Register(new RecurringJobDefinition(
            "commerce.scan-back-in-stock-alerts", OperationalJobTypes.ScanBackInStockAlerts, TimeSpan.FromMinutes(5)));
        recurringJobScheduler.Register(new RecurringJobDefinition(
            "commerce.process-stars-lifecycle", OperationalJobTypes.ProcessStarsLifecycle, TimeSpan.FromHours(1)));
        recurringJobScheduler.Register(new RecurringJobDefinition(
            "commerce.process-membership-lifecycle", OperationalJobTypes.ProcessMembershipLifecycle, TimeSpan.FromHours(1)));
        recurringJobScheduler.Register(new RecurringJobDefinition(
            "commerce.scan-price-drop-alerts", OperationalJobTypes.ScanPriceDropAlerts, TimeSpan.FromMinutes(5)));
        recurringJobScheduler.Register(new RecurringJobDefinition(
            "commerce.reconcile-dot-payments", OperationalJobTypes.ReconcileDotPayments, TimeSpan.FromMinutes(5), Priority: BackgroundJobPriority.High));
        recurringJobScheduler.Register(new RecurringJobDefinition(
            "commerce.reconcile-dot-fawry-payments", OperationalJobTypes.ReconcileDotFawryPayments, TimeSpan.FromMinutes(5), Priority: BackgroundJobPriority.High));
        recurringJobScheduler.Register(new RecurringJobDefinition(
            "commerce.expire-dot-otp-payments", OperationalJobTypes.ExpireDotOtpPayments, TimeSpan.FromMinutes(5), Priority: BackgroundJobPriority.High));
        recurringJobScheduler.Register(new RecurringJobDefinition(
            "commerce.reconcile-cryptomus-payments", OperationalJobTypes.ReconcileCryptomusPayments, TimeSpan.FromMinutes(5), Priority: BackgroundJobPriority.High));
        recurringJobScheduler.Register(new RecurringJobDefinition(
            "commerce.reconcile-oxapay-payments", OperationalJobTypes.ReconcileOxaPayPayments, TimeSpan.FromMinutes(5), Priority: BackgroundJobPriority.High));
        recurringJobScheduler.Register(new RecurringJobDefinition(
            "commerce.recompute-supplier-derived-pricing", OperationalJobTypes.RecomputeSupplierDerivedPricing, TimeSpan.FromMinutes(5)));
    }

    /// <summary>
    /// For each definition a module registered via <see cref="IRecurringJobScheduler"/>, enqueue one
    /// occurrence unless a job of that type was already created within the definition's interval.
    /// </summary>
    private static async Task EnsureRecurringJobsAsync(
        IBackgroundJobScheduler scheduler,
        IRecurringJobRegistry recurringJobs,
        ICommerceDbContext commerceDb,
        CancellationToken cancellationToken)
    {
        var definitions = recurringJobs.GetAll();
        if (definitions.Count == 0)
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        var jobTypes = definitions.Select(d => d.JobType).Distinct().ToArray();
        var earliestWindow = now - definitions.Max(d => d.Interval);

        var recentTypes = (await commerceDb.OperationalJobs.AsNoTracking()
            .Where(j => j.CreatedOnUtc >= earliestWindow && jobTypes.Contains(j.JobType))
            .Select(j => new { j.JobType, j.CreatedOnUtc })
            .ToListAsync(cancellationToken))
            .GroupBy(j => j.JobType)
            .ToDictionary(g => g.Key, g => g.Max(j => j.CreatedOnUtc));

        foreach (var definition in definitions)
        {
            if (recentTypes.TryGetValue(definition.JobType, out var lastCreated) &&
                lastCreated >= now - definition.Interval)
            {
                continue;
            }

            await scheduler.EnqueueAsync(
                definition.JobType,
                new BackgroundJobOptions(definition.Queue, definition.Priority),
                cancellationToken);
        }
    }

    private async Task ProcessJobAsync(
        IServiceProvider sp,
        OperationalJob job,
        RetryPoliciesSettingsPayload retrySettings,
        CancellationToken cancellationToken)
    {
        var commerceDb = sp.GetRequiredService<ICommerceDbContext>();
        var tracked = await commerceDb.OperationalJobs
            .FirstOrDefaultAsync(j => j.Id == job.Id, cancellationToken);

        if (tracked is null)
        {
            return;
        }

        var history = BackgroundJobExecutionHistory.Start(tracked.Id, tracked.Attempts, workerState.WorkerId, tracked.CorrelationId);
        commerceDb.BackgroundJobExecutionHistory.Add(history);

        try
        {
            var registry = sp.GetRequiredService<IBackgroundJobHandlerRegistry>();
            var handler = registry.Resolve(tracked.JobType)
                ?? throw new InvalidOperationException($"No background job handler registered for job type '{tracked.JobType}'.");

            var context = new OperationalJobExecutionContext(tracked, commerceDb);
            await handler.ExecuteRawAsync(tracked.PayloadJson, context, cancellationToken);

            tracked.MarkCompleted();
            history.Complete(OperationalJobStatus.Completed, null);
            workerState.RecordSuccess();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Operational job {JobId} ({JobType}) failed", tracked.Id, tracked.JobType);
            var delay = ComputeRetryDelay(retrySettings, tracked.Attempts);
            if (ex is JobRetryAfterException retryAfter && retryAfter.RetryAfter > delay)
            {
                // The dependency told us exactly how long to stay away — never come back sooner than that.
                delay = retryAfter.RetryAfter;
            }

            tracked.MarkFailed(ex.Message, ex.ToString(), delay, retrySettings.DeadLetterThreshold);
            history.Complete(tracked.Status, ex.ToString());
            workerState.RecordFailure();
        }

        await commerceDb.SaveChangesAsync(cancellationToken);
    }

    /// <summary>
    /// Delay before the next attempt, after <paramref name="attempts"/> attempts have run. A configured
    /// <see cref="RetryPoliciesSettingsPayload.RetryScheduleSeconds"/> ("0,120,300,900" = immediate, then 2 / 5 / 15 min)
    /// wins; otherwise the fixed or exponential delay is used. Up to ±20 % jitter is applied so a batch of failures
    /// caused by one outage does not retry in lock-step against the same supplier.
    /// </summary>
    internal static TimeSpan ComputeRetryDelay(
        RetryPoliciesSettingsPayload retrySettings, int attempts, Func<double>? random = null)
    {
        var seconds = ScheduledDelaySeconds(retrySettings.RetryScheduleSeconds, attempts);

        if (seconds is null)
        {
            var baseDelaySeconds = Math.Max(1, retrySettings.RetryDelaySeconds);
            if (!retrySettings.UseExponentialBackoff)
            {
                seconds = baseDelaySeconds;
            }
            else
            {
                var exponentialSeconds = baseDelaySeconds * Math.Pow(2, Math.Max(0, attempts - 1));
                seconds = Math.Min(exponentialSeconds, Math.Max(baseDelaySeconds, retrySettings.TimeoutSeconds));
            }
        }

        if (retrySettings.UseJitter && seconds.Value > 0)
        {
            var sample = (random ?? Random.Shared.NextDouble)();
            seconds *= 0.8 + (sample * 0.4);
        }

        return TimeSpan.FromSeconds(Math.Max(0, seconds.Value));
    }

    private static double? ScheduledDelaySeconds(string? schedule, int attempts)
    {
        if (string.IsNullOrWhiteSpace(schedule))
        {
            return null;
        }

        var steps = schedule
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries)
            .Select(part => double.TryParse(part, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var value) && value >= 0
                ? value
                : (double?)null)
            .Where(value => value is not null)
            .Select(value => value!.Value)
            .ToList();

        if (steps.Count == 0)
        {
            return null;
        }

        // attempts = how many have run; the delay before attempt (attempts + 1) is steps[attempts].
        return steps[Math.Min(Math.Max(attempts, 0), steps.Count - 1)];
    }

    /// <summary>
    /// Sleeps for <paramref name="delay"/> like before, but wakes up early if
    /// <see cref="IJobQueueNotifier"/> reports a job was enqueued in the meantime — pure latency
    /// optimization (see that interface's remarks). With no Redis configured,
    /// <see cref="NullJobQueueNotifier"/>'s subscription never fires, so this behaves identically to
    /// the plain <c>Task.Delay</c> it replaced. Re-subscribes fresh every tick rather than holding one
    /// subscription for the worker's whole lifetime — simpler to reason about, and the per-tick
    /// subscribe/unsubscribe cost is negligible next to a multi-second poll interval.
    /// </summary>
    private async Task DelayOrWakeEarlyAsync(TimeSpan delay, CancellationToken stoppingToken)
    {
        using var wakeCts = new CancellationTokenSource();
        await using var subscription = jobQueueNotifier.Subscribe(OperationalJobQueues.Default, () =>
        {
            try
            {
                wakeCts.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // The delay already finished naturally (or the worker is shutting down) and this
                // token was disposed before a late notification arrived — nothing to wake up for.
            }

            return Task.CompletedTask;
        });

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, wakeCts.Token);
        try
        {
            await Task.Delay(delay, linked.Token);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            // Woken early by a notification, not by shutdown — fall through and let the caller's own
            // stoppingToken check decide whether to loop again immediately.
        }
    }
}
