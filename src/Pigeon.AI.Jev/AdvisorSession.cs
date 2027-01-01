namespace Pigeon.AI.Jev;

/// <summary>Работает вне тика. Хост передаёт результат в Advice.Evaluate непосредственно перед выбором.</summary>
public static class AdvisorSession
{
    public static async Task<AdvisorResult> AskAsync(IDecisionAdvisor? advisor, DecisionRequest request,
        bool consent = false, bool hasKey = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (advisor is null || (advisor.Locality != AdvisorLocality.Local && (!consent || !hasKey)))
        {
            return new AdvisorResult(request.ContextVersion, AdvisorReason.Abstain);
        }

        cancellationToken.ThrowIfCancellationRequested();
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(2));
        Task<AdvisorResult>? pending = null;
        try
        {
            var frozen = request with { Options = Array.AsReadOnly(request.Options.ToArray()) };
            pending = advisor.AdviseAsync(frozen, timeout.Token);
            if (pending is null)
            {
                return new AdvisorResult(request.ContextVersion, AdvisorReason.Invalid);
            }

            var result = await pending.WaitAsync(timeout.Token).ConfigureAwait(false);
            return result ?? new AdvisorResult(request.ContextVersion, AdvisorReason.Invalid);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _ = pending?.ContinueWith(static t => _ = t.Exception, CancellationToken.None,
                TaskContinuationOptions.OnlyOnFaulted | TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            return new AdvisorResult(request.ContextVersion, AdvisorReason.Timeout);
        }
        catch (Exception error) when (error is not (OperationCanceledException or OutOfMemoryException))
        {
            return new AdvisorResult(request.ContextVersion, AdvisorReason.Unavailable);
        }
    }
}
