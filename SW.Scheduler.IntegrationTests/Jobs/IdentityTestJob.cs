using System.Collections.Concurrent;
using SW.PrimitiveTypes;

namespace SW.Scheduler.IntegrationTests.Jobs;

/// <summary>Records the identity it runs under.</summary>
[ScheduleConfig(MisfireInstructions = MisfireInstructions.Skip)]
public class IdentityTestJob(RequestContext requestContext) : IScheduledJob<JobParam>
{
    public static ConcurrentQueue<(string? User, string? Job)> Seen { get; } = new();

    public Task Execute(JobParam jobParams)
    {
        Seen.Enqueue((requestContext.User?.Identity?.Name,
            requestContext.User?.FindFirst(ScheduledJobClaimTypes.JobName)?.Value));
        return Task.CompletedTask;
    }
}
