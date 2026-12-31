namespace SW.Scheduler;

/// <summary>Claims on the identity a scheduled job runs under (<c>RequestContext.User</c>).</summary>
public static class ScheduledJobClaimTypes
{
    /// <summary>
    /// The class name of the running job. Every job shares one
    /// <see cref="SchedulerOptions.SystemUserIdentifier"/>; this claim tells them apart.
    /// </summary>
    public const string JobName = "ScheduledJob";
}
