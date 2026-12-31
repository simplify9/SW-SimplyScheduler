using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Security.Claims;
using System.Security.Principal;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Quartz;
using SW.PrimitiveTypes; // RequestContext from SimplyWorks.PrimitiveTypes

namespace SW.Scheduler;

internal static class QuartzJobExecutor
{
    private static readonly JsonSerializerOptions JobParamsDeserializeOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public static async Task Execute(
        IJobExecutionContext context,
        IServiceProvider serviceProvider,
        JobsDiscovery jobsDiscovery,
        ILogger logger)
    {
        var jobKey = context.JobDetail.Key;

        // ── Resolve job definition ────────────────────────────────────────────
        string jobTypeName, jobGroup;

        var hasTypeName = context.JobDetail.JobDataMap.TryGetString(Constants.JobTypeNameKey, out var storedName)
                          && !string.IsNullOrWhiteSpace(storedName);
        var hasGroup = context.JobDetail.JobDataMap.TryGetString(Constants.JobGroupKey, out var storedGroup)
                       && !string.IsNullOrWhiteSpace(storedGroup);

        if (hasTypeName && hasGroup)
        {
            jobTypeName = storedName!;
            jobGroup = storedGroup!;
        }
        else
        {
            jobGroup = jobKey.Group;
            var dot = jobGroup.LastIndexOf('.');
            jobTypeName = dot >= 0 ? jobGroup[(dot + 1)..] : jobGroup;
        }

        var jobDefinition = jobsDiscovery.GetJobDefinition(jobTypeName, jobGroup);
        if (jobDefinition == null)
        {
            logger.LogError(
                "Job type '{TypeName}' in group '{Group}' not found in jobs discovery. Removing trigger.",
                jobTypeName, jobGroup);
            await context.Scheduler.UnscheduleJob(context.Trigger.Key);
            return;
        }

        // ── Resolve service from a fresh scope ───────────────────────────────
        using var scope = serviceProvider.CreateScope();
        var schedulerOptions = scope.ServiceProvider.GetRequiredService<SchedulerOptions>();
        var requestContext = scope.ServiceProvider.GetService<RequestContext>();
        var identity = new GenericIdentity(schedulerOptions.SystemUserIdentifier);
        identity.AddClaim(new Claim(ClaimTypes.NameIdentifier, schedulerOptions.SystemUserIdentifier));
        identity.AddClaim(new Claim(ScheduledJobClaimTypes.JobName, jobDefinition.Name));
        var principal = new ClaimsPrincipal(identity);
        requestContext?.Set(principal, null, Guid.NewGuid().ToString("N"));
        
        var svc = scope.ServiceProvider.GetService(jobDefinition.JobType);
        if (svc == null)
        {
            logger.LogError(
                "Service '{ServiceType}' could not be resolved. " +
                "Ensure the job is registered in the DI container via AddScheduler().",
                jobDefinition.JobType.FullName);
            return;
        }

        // ── Read retry config from JobDataMap (written by ApplyConfig) ───────
        var dataMap = context.JobDetail.JobDataMap;
        var retryMax = dataMap.ContainsKey(Constants.RetryMaxKey)
            ? Convert.ToInt32(dataMap[Constants.RetryMaxKey])
            : (int?)null;
        var retryAfterMinutes = dataMap.ContainsKey(Constants.RetryAfterMinutesKey)
            ? Convert.ToDouble(dataMap[Constants.RetryAfterMinutesKey])
            : 5.0;
        var retryEnabled = retryMax.HasValue && retryMax.Value > 0;

        // ── Execute the job ──────────────────────────────────────────────────
        try
        {
            await InvokeExecute(context, jobDefinition, svc, jobTypeName);

            // Successful execution — clear any previous retry state.
            if (retryEnabled)
            {
                context.JobDetail.JobDataMap.Remove(Constants.RetryCountKey);
                context.JobDetail.JobDataMap.Remove(Constants.LastErrorKey);
            }
        }
        catch (Exception ex) when (retryEnabled)
        {
            await HandleRetry(context, jobDefinition, ex, retryMax!.Value, retryAfterMinutes, logger);
            // Throw so Quartz calls JobWasExecuted(jobException != null), recording this
            // attempt as a failure in the monitoring store. RefireImmediately=false because
            // the retry trigger was already scheduled inside HandleRetry.
            throw new JobExecutionException(ex, refireImmediately: false);
        }
        // If retry is not configured, the exception propagates to QuartzBackgroundJob
        // which wraps it in JobExecutionException (normal Quartz error path).
    }

    // ── Self-rescheduling retry logic ────────────────────────────────────────

    private static async Task HandleRetry(
        IJobExecutionContext context,
        ScheduledJobDefinition jobDefinition,
        Exception ex,
        int maxRetries,
        double retryAfterMinutes,
        ILogger logger)
    {
        var dataMap = context.JobDetail.JobDataMap;

        // Read and increment persisted retry counter.
        var currentRetry = dataMap.TryGetValue(Constants.RetryCountKey, out var retryValue)
            ? Convert.ToInt32(retryValue)
            : 0;
        currentRetry++;

        // Persist the updated state into the data map (PersistJobDataAfterExecution ensures this is saved).
        dataMap[Constants.RetryCountKey] = currentRetry.ToString();
        dataMap[Constants.LastErrorKey]  = $"[Attempt {currentRetry}] {ex.GetType().Name}: {ex.Message}";

        if (currentRetry <= maxRetries)
        {
            var runAt = DateTimeOffset.UtcNow.AddMinutes(retryAfterMinutes);
            var baseKey = context.JobDetail.Key.Name;
            var retryTriggerKey = new TriggerKey(
                Constants.RetryTriggerKey(baseKey, currentRetry),
                context.JobDetail.Key.Group);

            // Clone the job data map so the retry trigger carries all params + updated retry state.
            var retryTrigger = TriggerBuilder.Create()
                .WithIdentity(retryTriggerKey)
                .ForJob(context.JobDetail.Key)
                .StartAt(runAt)
                .UsingJobData(dataMap)
                .Build();

            await context.Scheduler.ScheduleJob(retryTrigger);

            logger.LogWarning(
                "Job '{TypeName}' failed (attempt {Attempt}/{Max}). " +
                "Retry scheduled at {RunAt:O}. Error: {Error}",
                jobDefinition.Name, currentRetry, maxRetries, runAt, ex.Message);
        }
        else
        {
            logger.LogError(ex,
                "Job '{TypeName}' failed after {Max} attempt(s). No further retries will be scheduled. " +
                "Last error saved to job data map under key '{Key}'.",
                jobDefinition.Name, maxRetries, Constants.LastErrorKey);
        }
        // Return normally — Quartz will not mark this execution as failed.
    }

    // ── Unwrap reflection wrapper so the actual job exception propagates ─────

    private static object? InvokeUnwrapped(MethodInfo method, object instance, object?[]? args)
    {
        try { return method.Invoke(instance, args); }
        catch (TargetInvocationException tie) when (tie.InnerException != null)
        {
            ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
            throw; // unreachable — keeps compiler happy
        }
    }

    // ── Invoke the user's Execute method ────────────────────────────────────

    private static async Task InvokeExecute(
        IJobExecutionContext context,
        ScheduledJobDefinition jobDefinition,
        object svc,
        string jobTypeName)
    {
        var execMethod = jobDefinition.ExecutMethod;

        if (jobDefinition.WithParams)
        {
            context.MergedJobDataMap.TryGetString(Constants.JobParamsKey, out var value);
            if (string.IsNullOrWhiteSpace(value))
                throw new InvalidOperationException(
                    $"Job '{jobTypeName}' requires parameters but none were found in the job data map.");

            var jobParams = JsonSerializer.Deserialize(value, jobDefinition.JobParamsType!, JobParamsDeserializeOptions);
            if (jobParams is null)
                throw new InvalidOperationException(
                    $"Deserialized params for job '{jobTypeName}' resolved to null. Raw value: {value}");

            var paramResult = InvokeUnwrapped(execMethod, svc, [jobParams]);
            if (paramResult is not Task paramTask)
                throw new InvalidOperationException(
                    $"Execute on '{jobDefinition.JobType.FullName}' did not return a Task.");
            await paramTask;
        }
        else
        {
            var result = InvokeUnwrapped(execMethod, svc, null);
            if (result is not Task task)
                throw new InvalidOperationException(
                    $"Execute on '{jobDefinition.JobType.FullName}' did not return a Task.");
            await task;
        }
    }
}

/// <summary>
/// Single Quartz IJob wrapper for all scheduled jobs.
/// Concurrency is controlled per job via <see cref="DisallowConcurrentExecutionAttribute"/>.
/// Retry logic is handled inside the executor via the self-rescheduling pattern;
/// this wrapper only surfaces non-retryable failures as <see cref="JobExecutionException"/>.
/// </summary>
[PersistJobDataAfterExecution]
internal class QuartzBackgroundJob(
    IServiceProvider serviceProvider,
    JobsDiscovery jobsDiscovery,
    ILogger<QuartzBackgroundJob> logger) : IJob
{
    public async Task Execute(IJobExecutionContext context)
    {
        try
        {
            await QuartzJobExecutor.Execute(context, serviceProvider, jobsDiscovery, logger);
        }
        catch (JobExecutionException)
        {
            throw; // already wrapped by executor (retry path or non-retry path)
        }
        catch (Exception e)
        {
            throw new JobExecutionException(e, refireImmediately: false);
        }
    }
}